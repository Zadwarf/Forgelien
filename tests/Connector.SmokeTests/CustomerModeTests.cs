using Connector.Core;
using Connector.Core.Configuration;
using Connector.Engine;

// Clients : client générique ou un client Sage par compte boutique, invités, professionnels (SIRET, TVA), mise en attente
// des clients inconnus et décisions de l'administration (rattacher, créer, ignorer).
static class CustomerModeTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var ct = CancellationToken.None;

        var cfg = new OrderFlowConfig
        {
            ClientMode = "ParAcheteur", WebCustomerNumber = "WEB", GuestsOnWebCustomer = true, ShippingArticleRef = "PORT",
            B2B = { Enabled = true, Detection = "SiretOuTva" }
        };
        var sage = new CustomerSage();
        sage.EmailToNumber["connu@exemple.fr"] = "CLI0007";
        sage.VatToNumber["FR40303265045"] = "CLI0100";

        var shop = new B2BShop(
            Make("1", account: null, email: "invite@exemple.fr"),                 // invité inconnu -> WEB
            Make("2", account: "42", email: "connu@exemple.fr"),                 // compte, e-mail connu -> CLI0007
            Make("3", account: "43", email: "nouveau@exemple.fr"),               // compte inconnu -> en attente
            Make("4", account: "44", email: "pro@exemple.fr", vat: "FR 40 303 265 045"), // pro par TVA -> CLI0100
            Make("5", account: "45", email: "pro2@exemple.fr", vat: "DE123456789"),     // pro inconnu -> en attente
            Make("6", account: null, email: "ignore@exemple.fr", vat: "BE0123456789"),  // pro inconnu, ignoré par décision
            Make("7", account: "47", email: "relie@exemple.fr"));                // rattaché à la main à CLI0200

        var map = new MemoryMap();
        await map.SaveAsync(new MapEntry("t", OrderImportFlow.CustomerDecisionEntity, "6", "6", OrderImportFlow.IgnoreDecision, DateTime.UtcNow), ct);
        await map.SaveAsync(new MapEntry("t", OrderImportFlow.CustomerDecisionEntity, "7", "7", "CLI0200", DateTime.UtcNow), ct);
        var journal = new ListJournal();
        var report = await new OrderImportFlow(shop, sage, sage, map, journal, cfg, "t").RunAsync(false, ct);

        string? Customer(string n) => sage.Created.SingleOrDefault(r => r.Order.Number == n)?.CustomerNumber;
        check(Customer("1") == "WEB", "clients : invité sans fiche Sage -> client générique");
        check(Customer("2") == "CLI0007", "clients : compte boutique retrouvé par e-mail");
        check(Customer("3") is null && journal.Entries.Any(e => e.Key == "3" && e.Message.Contains("en attente de contrôle")),
            "clients : particulier inconnu mis en attente de contrôle (pas de création par défaut)");
        check(Customer("4") == "CLI0100", "clients : professionnel reconnu par son n° de TVA (espaces ignorés)");
        check(Customer("5") is null && journal.Entries.Any(e => e.Key == "5" && e.Message.Contains("DE123456789")),
            "clients : professionnel inconnu mis en attente, avec son n° de TVA");
        check(Customer("6") is null && !journal.Entries.Any(e => e.Key == "6"), "clients : commande ignorée par l'administration");
        check(Customer("7") == "CLI0200", "clients : rattachement manuel à un client existant");
        check(await map.GetByExternalIdAsync("t", "customer", "47", ct) is { SageId: "CLI0200" }, "clients : compte boutique relié pour les commandes suivantes");
        check(sage.Created.All(r => r.CustomerToCreate is null) && report.Errors == 2, $"clients : aucun client créé sans autorisation ({report})");

        // Décision « créer » : professionnel créé avec SIRET/TVA et marqué professionnel.
        await map.SaveAsync(new MapEntry("t", OrderImportFlow.CustomerDecisionEntity, "5", "5", OrderImportFlow.CreateCustomerDecision, DateTime.UtcNow), ct);
        var again = new B2BShop(Make("5", account: "45", email: "pro2@exemple.fr", vat: "DE123456789"));
        await new OrderImportFlow(again, sage, sage, map, journal, cfg, "t").RunAsync(false, ct);
        var created = sage.Created.SingleOrDefault(r => r.Order.Number == "5");
        check(created?.CustomerToCreate is { Kind: BuyerKind.Business, VatNumber: "DE123456789", SageNumber: "P45" },
            "clients : création décidée -> fiche professionnelle P + n° de compte, avec n° de TVA");

        // Création autorisée pour les particuliers : préfixe W + compte.
        cfg.CreateCustomerIfMissing = true;
        var third = new B2BShop(Make("3", account: "43", email: "nouveau@exemple.fr"));
        await new OrderImportFlow(third, sage, sage, map, journal, cfg, "t").RunAsync(false, ct);
        check(sage.Created.SingleOrDefault(r => r.Order.Number == "3")?.CustomerToCreate is { Kind: BuyerKind.Consumer, SageNumber: "W43" },
            "clients : création autorisée -> particulier W + n° de compte");

        // Détection par défaut (SIRET seul) : un n° de TVA sans SIRET reste un particulier.
        cfg.B2B.Detection = "Siret";
        var config = new ConnectorConfig { Companies = { new CompanyConfig { Name = "X", Referential = { Type = "sage100c" }, Shop = { Type = "woocommerce" }, Orders = cfg } } };
        check(config.Validate().Count == 0, "clients : configuration ParAcheteur + invités valide");
        cfg.B2B.Detection = "Autre";
        check(config.Validate().Any(e => e.Contains("Detection")), "clients : règle de détection B2B inconnue refusée");
    }

    private static Order Make(string number, string? account, string email, string? vat = null)
    {
        var a = new Address("Jean", "Dupont", vat is null ? null : "ACME", "1 rue A", null, "75001", "Paris", "FR", null, email);
        var lines = new List<OrderLine> { new("A1", "Café", 1, 10m, OrderLineKind.Product) };
        return new Order(number, number, new DateTime(2026, 11, 20), "EUR", account, email, a, a, lines, 0, 12m, "Carte", null,
            Buyer.From(null, vat), "stripe", true);
    }
}

sealed class CustomerSage : IOrderSink, IReferentialLookup
{
    public List<OrderSinkRequest> Created { get; } = new();
    public Dictionary<string, string> EmailToNumber { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> VatToNumber { get; } = new();
    private int _seq = 1;

    public Task<OrderSinkResult> CreateOrderAsync(OrderSinkRequest request, CancellationToken ct)
    {
        Created.Add(request);
        return Task.FromResult(new OrderSinkResult($"BC{_seq++:000}", request.Order.TotalInclTax));
    }

    public Task<string?> FindDocumentNumberByReferenceAsync(string reference, CancellationToken ct) => Task.FromResult<string?>(null);
    public Task<string?> FindDocumentNumberByWebNumberAsync(string webNumber, CancellationToken ct) => Task.FromResult<string?>(null);
    public Task<string?> FindCustomerNumberByEmailAsync(string email, CancellationToken ct) =>
        Task.FromResult(EmailToNumber.TryGetValue(email, out var n) ? n : null);
    public Task<string?> FindCustomerNumberBySiretAsync(string siret, CancellationToken ct) => Task.FromResult<string?>(null);
    public Task<string?> FindCustomerNumberByVatAsync(string vatNumber, CancellationToken ct) =>
        Task.FromResult(VatToNumber.TryGetValue(new string(vatNumber.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant(), out var n) ? n : null);
    public Task<decimal?> GetDocumentTotalInclTaxAsync(string documentNumber, CancellationToken ct) => Task.FromResult<decimal?>(null);
}
