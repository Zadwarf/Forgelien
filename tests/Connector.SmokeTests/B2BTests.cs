using Connector.Core;
using Connector.Core.Configuration;
using Connector.Engine;

// Tests B2C/B2B, modes de règlement, suivi des règlements et factures : faux boutique, faux Sage, aucun réseau.
static class B2BTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var ct = CancellationToken.None;

        // ---- typologie
        check(Buyer.NormalizeSiret("552 081 317 00038") == "55208131700038" && Buyer.NormalizeSiret("123") is null, "b2b : SIRET normalisé (14 chiffres), sinon null");
        check(Buyer.From("55208131700038", null).Kind == BuyerKind.Business && Buyer.From("abc", null).Kind == BuyerKind.Consumer, "b2b : professionnel si SIRET valide");

        // ---- correspondance des modes de règlement
        var modes = new List<PaymentMode> { new("1", "Carte bancaire"), new("2", "Virement") };
        var pay = new PaymentFlowConfig { Enabled = true, Mappings = { new PaymentMapping { Shop = "stripe", SageMode = "carte bancaire" } } };
        var mapped = PaymentMapper.Resolve(Order("A", paymentId: "stripe"), pay, modes);
        check(mapped.Label == "Carte bancaire", "paiement : identifiant boutique -> mode Sage (insensible à la casse)");
        var threw = false;
        try { PaymentMapper.Resolve(Order("A", paymentId: "paypal"), pay, modes); } catch (RejectedException) { threw = true; }
        check(threw, "paiement : moyen sans correspondance rejeté (jamais deviné)");
        pay.DefaultSageMode = "Virement";
        check(PaymentMapper.Resolve(Order("A", paymentId: "paypal"), pay, modes).Label == "Virement", "paiement : mode par défaut");
        pay.Mappings.Add(new PaymentMapping { Shop = "x", SageMode = "Inconnu" });
        threw = false;
        try { PaymentMapper.Resolve(Order("A", paymentId: "x"), pay, modes); } catch (RejectedException ex) { threw = ex.Message.Contains("introuvable"); }
        check(threw, "paiement : mode Sage absent rejeté avec la liste des modes");

        // ---- flux commandes : B2C payé, B2C non payé, B2B payé, B2B non payé, B2B SIRET inconnu
        var cfg = new OrderFlowConfig
        {
            ClientMode = "Unique", WebCustomerNumber = "WEB", ShippingArticleRef = "PORT",
            B2B = { Enabled = true, DocumentType = "Facture" },
            Payments = { Enabled = true, DefaultSageMode = "Carte bancaire" }
        };
        var sage = new B2BSage();
        sage.SiretToNumber["55208131700038"] = "CLI0042";
        var shop = new B2BShop(
            Order("1", paymentId: "x"),
            Order("2", paid: false),
            Order("3", siret: "55208131700038", total: 120m),
            Order("4", siret: "55208131700038", paid: false),
            Order("5", siret: "99999999999999"));
        var map = new MemoryMap();
        var journal = new ListJournal();
        var report = await new OrderImportFlow(shop, sage, sage, map, journal, cfg, "t", sage, trackInvoices: true).RunAsync(false, ct);

        check(report.Created == 3 && report.Errors == 1 && report.Skipped == 1, $"b2b : 3 créées, 1 rejetée (SIRET inconnu), 1 particulier non payé ignoré ({report})");
        check(sage.Created.All(r => r.Order.Number != "2"), "b2b : commande de particulier non payée jamais importée");
        var b2c = sage.Created.Single(r => r.Order.Number == "1");
        check(b2c.CustomerNumber == "WEB" && b2c.Payment is { Amount: 10m } && b2c.DocumentType is null, "b2c : client web, règlement du total, type de pièce par défaut");
        var b2bPaid = sage.Created.Single(r => r.Order.Number == "3");
        check(b2bPaid.CustomerNumber == "CLI0042" && b2bPaid.DocumentType == "Facture" && b2bPaid.Payment is { Amount: 120m }, "b2b payé : client trouvé par SIRET, type Facture, règlement enregistré");
        var b2bOpen = sage.Created.Single(r => r.Order.Number == "4");
        check(b2bOpen.CustomerNumber == "CLI0042" && b2bOpen.Payment is null, "b2b non payé : importé sans règlement");
        check(sage.Created.All(r => r.CustomerToCreate is null || r.Order.BuyerOrConsumer.Kind == BuyerKind.Consumer), "b2b : un client professionnel n'est jamais créé");
        check(journal.Entries.Any(e => e.Key == "5" && e.Message.Contains("99999999999999")), "b2b : SIRET inconnu consigné avec le SIRET");
        var open = await map.ListAsync("t", OrderImportFlow.OpenSettlementEntity, "open", 10, ct);
        check(open.Count == 1 && open[0].SageId == "WC4" && open[0].ExternalId == "4", "règlements : seule la commande B2B non payée est suivie");
        check((await map.ListAsync("t", OrderImportFlow.InvoiceEntity, "pending", 10, ct)).Count == 3, "factures : les 3 commandes importées sont à facturer");

        // Reprise : rien n'est recréé.
        var again = await new OrderImportFlow(shop, sage, sage, map, journal, cfg, "t", sage, trackInvoices: true).RunAsync(false, ct);
        check(again.Created == 0 && sage.Created.Count == 3, "reprise : aucune commande recréée");

        // Échec du règlement : document conservé, avertissement.
        sage.PaymentWarning = "règlement non enregistré (test)";
        var warnShop = new B2BShop(Order("6"));
        await new OrderImportFlow(warnShop, sage, sage, new MemoryMap(), journal, cfg, "t", sage).RunAsync(false, ct);
        check(warnShop.Marked.Any(m => m.Warning!.Contains("règlement non enregistré")), "règlement en échec : commande importée avec avertissement");

        // ---- flux règlements
        var status = new B2BStatus();
        sage.Settlements["WC4"] = new Settlement(SettlementState.Open, "FA001");
        var sflow = new SettlementFlow(sage, status, map, journal, "t");
        var r1 = await sflow.RunAsync(false, ct);
        check(r1.Unchanged == 1 && status.Paid.Count == 0, "règlements : facture non soldée, rien à reporter");
        sage.Settlements["WC4"] = new Settlement(SettlementState.Settled, "FA001");
        var r2 = await sflow.RunAsync(true, ct);
        check(r2.Skipped == 1 && status.Paid.Count == 0, "règlements : simulation sans écriture");
        var r3 = await sflow.RunAsync(false, ct);
        check(r3.Updated == 1 && status.Paid.SequenceEqual(new[] { "4" }), "règlements : facture soldée, commande marquée payée");
        var r4 = await sflow.RunAsync(false, ct);
        check(r4.Updated == 0 && status.Paid.Count == 1, "règlements : pas de second report");

        // ---- flux factures
        var sender = new B2BSender();
        var iflow = new InvoiceFlow(sage, sender, map, journal, "t");
        var i1 = await iflow.RunAsync(false, ct);
        check(i1.Created == 1 && sender.Sent.Single().Invoice.Number == "FA001", "factures : facture émise envoyée par e-mail");
        check(i1.Unchanged == 1 && i1.Errors == 1, "factures : non émise ou sans e-mail = reprise ou erreur motivée");
        var i2 = await iflow.RunAsync(false, ct);
        check(sender.Sent.Count == 1 && i2.Created == 0, "factures : jamais envoyée deux fois");
    }

    private static Order Order(string number, string? paymentId = "stripe", bool paid = true, string? siret = null, decimal total = 10m)
    {
        var a = new Address("Jean", "Dupont", null, "1 rue A", null, "75001", "Paris", "FR", null, "jean@exemple.fr");
        var lines = new List<OrderLine> { new("A1", "Café", 1, total, OrderLineKind.Product) };
        return new Order(number, number, new DateTime(2026, 11, 20), "EUR", null, "jean@exemple.fr", a, a, lines, 0, total, "Carte", null,
            Buyer.From(siret, null), paymentId, paid);
    }
}

sealed class B2BShop(params Order[] orders) : IOrderSource
{
    public List<(Order Order, string? Warning)> Marked { get; } = new();
    public Task<IReadOnlyList<Order>> GetPendingOrdersAsync(int max, CancellationToken ct) => Task.FromResult<IReadOnlyList<Order>>(orders);
    public Task MarkImportedAsync(Order order, string sageDocumentNumber, string? warning, CancellationToken ct)
    {
        Marked.Add((order, warning));
        return Task.CompletedTask;
    }
}

sealed class B2BStatus : IPaymentStatusSink
{
    public List<string> Paid { get; } = new();
    public Task MarkPaidAsync(string externalOrderId, string invoiceNumber, CancellationToken ct) { Paid.Add(externalOrderId); return Task.CompletedTask; }
}

sealed class B2BSender : IInvoiceSender
{
    public List<(InvoiceInfo Invoice, InvoiceFile File)> Sent { get; } = new();
    public Task SendAsync(InvoiceInfo invoice, InvoiceFile file, CancellationToken ct) { Sent.Add((invoice, file)); return Task.CompletedTask; }
}

sealed class B2BSage : IOrderSink, IReferentialLookup, IPaymentModeSource, ISettlementLookup, IInvoiceSource
{
    public List<OrderSinkRequest> Created { get; } = new();
    public Dictionary<string, string> SiretToNumber { get; } = new();
    public Dictionary<string, Settlement> Settlements { get; } = new();
    public string? PaymentWarning { get; set; }
    private int _seq = 1;

    public Task<OrderSinkResult> CreateOrderAsync(OrderSinkRequest request, CancellationToken ct)
    {
        Created.Add(request);
        var recorded = request.Payment is not null && PaymentWarning is null;
        return Task.FromResult(new OrderSinkResult($"BC{_seq++:000}", request.Order.TotalInclTax, recorded, request.Payment is not null ? PaymentWarning : null));
    }

    public Task<string?> FindDocumentNumberByReferenceAsync(string reference, CancellationToken ct) =>
        Task.FromResult(Created.Any(c => c.DocumentReference == reference) ? "EXISTE" : (string?)null);
    public Task<string?> FindDocumentNumberByWebNumberAsync(string webNumber, CancellationToken ct) =>
        Task.FromResult(Created.Any(c => c.WebNumber == webNumber) ? "EXISTE" : (string?)null);
    public Task<string?> FindCustomerNumberByEmailAsync(string email, CancellationToken ct) => Task.FromResult<string?>(null);
    public Task<string?> FindCustomerNumberBySiretAsync(string siret, CancellationToken ct) =>
        Task.FromResult(SiretToNumber.TryGetValue(siret, out var n) ? n : null);
    public Task<decimal?> GetDocumentTotalInclTaxAsync(string documentNumber, CancellationToken ct) => Task.FromResult<decimal?>(null);

    public Task<IReadOnlyList<PaymentMode>> GetPaymentModesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PaymentMode>>(new[] { new PaymentMode("1", "Carte bancaire"), new PaymentMode("2", "Virement") });

    public Task<Settlement> GetSettlementAsync(string reference, CancellationToken ct) =>
        Task.FromResult(Settlements.TryGetValue(reference, out var s) ? s : new Settlement(SettlementState.NotInvoiced, null));

    // Factures : seule WC4 est émise (FA001, avec e-mail) ; WC3 est émise sans e-mail ; WC1 n'est pas facturée.
    public Task<InvoiceInfo?> FindInvoiceAsync(string reference, CancellationToken ct) => Task.FromResult<InvoiceInfo?>(reference switch
    {
        "WC4" => new InvoiceInfo("FA001", new DateTime(2026, 11, 25), "CLI0042", "ACME", "compta@acme.fr", 10m),
        "WC3" => new InvoiceInfo("FA002", new DateTime(2026, 11, 25), "CLI0042", "ACME", null, 120m),
        _ => null
    });
    public Task<InvoiceFile?> GetInvoiceFileAsync(InvoiceInfo invoice, CancellationToken ct) =>
        Task.FromResult<InvoiceFile?>(new InvoiceFile(invoice.Number + ".pdf", new byte[] { 1, 2, 3 }));
}
