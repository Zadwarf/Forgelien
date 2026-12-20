using System.Net;
using System.Text;
using Connector.Core;
using Connector.Core.Configuration;
using Connector.Engine;
using Connectors.WooCommerce;
using Sage.Mapping;
using Sage.Models;

// Tests sans dépendance NuGet : faux serveurs WooCommerce et Shopify, faux Sage, correspondances en mémoire.
// Exécution : dotnet run --project tests/Connector.SmokeTests

var failures = 0;
void Check(bool ok, string label)
{
    Console.WriteLine($"{(ok ? "OK  " : "FAIL")} {label}");
    if (!ok) failures++;
}

var cts = CancellationToken.None;

// ---------------------------------------------------------------- mappers
Check(CustomerMapper.FirstValidEmail("pas-un-mail; jean@exemple.fr, autre@x.fr") == "jean@exemple.fr", "e-mail : premier valide d'une liste");
Check(CustomerMapper.FirstValidEmail("") is null && CustomerMapper.FirstValidEmail("abc") is null, "e-mail : vide / invalide rejeté");
Check(CustomerMapper.SplitContact("Jean DUPONT") is ("Jean", "DUPONT"), "contact : prénom + nom");
Check(CustomerMapper.SplitContact("Dupont") is (null, "Dupont"), "contact : un seul mot = nom");
Check(CountryCodes.TryGetIso2("Allemagne", "FR", out var de) && de == "DE", "pays : Allemagne -> DE");
Check(CountryCodes.TryGetIso2("  États-Unis ", "FR", out var us) && us == "US", "pays : accents et tirets");
Check(CountryCodes.TryGetIso2("", "FR", out var fr) && fr == "FR", "pays : vide -> défaut");
Check(!CountryCodes.TryGetIso2("Atlantide", "FR", out _), "pays : inconnu rejeté");
Check(CountryCodes.NameOf("DE") == "Allemagne" && CountryCodes.NameOf("fr") == "France" && CountryCodes.NameOf("ZZ") == "ZZ" && CountryCodes.NameOf(null) == "",
      "pays : code ISO -> nom français pour Sage");

var custCfg = new CustomerFlowConfig();
var rej = CustomerMapper.ToCustomer(new F_COMPTET { CT_Num = "C1", CT_Intitule = "A & B", CT_EMail = null }, custCfg);
Check(rej.Customer is null && rej.RejectReason!.Contains("e-mail"), "client sans e-mail rejeté avec motif");
var okc = CustomerMapper.ToCustomer(new F_COMPTET { CT_Num = "C2", CT_Intitule = "DUPONT & FILS", CT_Contact = "Jean DUPONT", CT_EMail = "j@d.fr", CT_Pays = "France", CT_CodePostal = "75011" }, custCfg);
Check(okc.Customer is { Company: "DUPONT & FILS", FirstName: "Jean" } && okc.Customer.Billing.CountryIso2 == "FR", "client valide : raison sociale en company, contact en nom");

var artCfg = new ArticleFlowConfig();
var p1 = ArticleMapper.ToProduct(new F_ARTICLE { AR_Ref = " A1 ", AR_Design = "Café", AR_PrixVen = 10m, AR_SuiviStock = 2, AR_PoidsNet = 0.25m }, new ArticleStock { QteSto = 12.7m, QteRes = 2m }, artCfg);
Check(p1.Sku == "A1" && p1.StockQuantity == 10 && p1.ManageStock && p1.WeightKg == 0.25m, "article : SKU trimé, stock disponible = 10, poids");
var p2 = ArticleMapper.ToProduct(new F_ARTICLE { AR_Ref = "S1", AR_SuiviStock = 0 }, new ArticleStock { QteSto = 5 }, artCfg);
Check(!p2.ManageStock && p2.StockQuantity == 0 && p2.Name == "S1", "article non suivi : pas de stock, désignation = ref");
var p3 = ArticleMapper.ToProduct(new F_ARTICLE { AR_Ref = "N1", AR_SuiviStock = 1 }, new ArticleStock { QteSto = 1, QteRes = 4 }, artCfg);
Check(p3.StockQuantity == 0, "stock disponible négatif ramené à 0");
var pw = ArticleMapper.ToProduct(new F_ARTICLE { AR_Ref = "CHSR10", AR_PrixVen = 25.20m, AR_PoidsNet = 1.8m, AR_FactPoids = 1, AR_SuiviStock = 2 }, new ArticleStock { QteSto = 3 }, artCfg);
Check(pw.Price == 45.36m, "article facturé au poids : prix par pièce = prix × poids net (25,20 × 1,8 = 45,36)");

// ---------------------------------------------------------------- faux serveur Woo
var woo = new FakeWoo();
var wooConfig = new WooConfig { BaseUrl = "https://shop.test", ConsumerKey = "ck", ConsumerSecret = "cs" };
using var client = new WooClient(wooConfig, woo);
var map = new MemoryMap();
var journal = new ListJournal();

// ---------------------------------------------------------------- flux articles
woo.Reset();
var source = new FixedProducts(new Product("A1", "Café", 10m, false, 0.25m, true, 10m, null));
var publisher = new WooProductPublisher(client, artCfg);
var flow = new ProductSyncFlow(source, publisher, map, journal, "woo");

var r1 = await flow.RunAsync(dryRun: false, force: false, cts);
Check(r1.Created == 1 && r1.Errors == 0, "articles : 1er passage crée le produit");
var post = woo.Requests.First(r => r.Method == "POST" && r.Path.StartsWith("/wp-json/wc/v3/products"));
Check(post.Body.Contains("\"sku\":\"A1\"") && post.Body.Contains("\"regular_price\":\"10.00\"") && post.Body.Contains("\"manage_stock\":true")
      && post.Body.Contains("\"stock_quantity\":10") && post.Body.Contains("\"status\":\"draft\"") && post.Body.Contains("\"weight\":\"0.25\""),
      "articles : corps du POST (sku, prix texte, stock, draft, poids)");
Check(post.Auth is not null && post.Auth.StartsWith("Basic "), "articles : authentification Basic");

woo.Reset();
var r2 = await flow.RunAsync(false, false, cts);
Check(r2.Unchanged == 1 && woo.Requests.Count == 0, "articles : 2e passage inchangé, aucun appel API");

source.Products = new[] { new Product("A1", "Café", 12.5m, false, 0.25m, true, 10m, null) };
woo.Reset();
var r3 = await flow.RunAsync(false, false, cts);
var put = woo.Requests.FirstOrDefault(r => r.Method == "PUT");
Check(r3.Updated == 1 && put is not null && put.Path.EndsWith("/products/101") && put.Body.Contains("\"regular_price\":\"12.50\"") && !put.Body.Contains("\"sku\"") && !put.Body.Contains("status"),
      "articles : changement de prix = PUT partiel sur l'id connu (pas de sku ni statut)");

source.Products = new[] { new Product("T1", "TTC", 12m, true, null, false, 0m, null) };
var r4 = await flow.RunAsync(false, false, cts);
Check(r4.Errors == 1 && journal.Entries.Any(e => e.Key == "T1" && e.Message.Contains("TTC")), "articles : prix TTC refusé si boutique en HT");

var dry = new MemoryMap();
woo.Reset();
var rDry = await new ProductSyncFlow(source, publisher, dry, journal, "woo").RunAsync(true, false, cts);
Check(woo.Requests.Count == 0 && rDry.Skipped == 1, "articles : simulation = aucun appel API");

source.Products = new[] { new Product("A1", "Café", 12.5m, false, 0.25m, true, 7m, null), new Product("B2", "Thé", 5m, false, null, true, 3m, null) };
woo.Reset();
var rOnly = await flow.RunAsync(false, false, cts, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "a1" });
Check(rOnly.Updated == 1 && rOnly.Created == 0 && woo.Requests.Count(r => r.Method != "GET") == 1 && woo.Requests.Any(r => r.Method == "PUT" && r.Body.Contains("\"stock_quantity\":7")),
      "articles après import de commandes : seul l'article commandé est relu et son stock renvoyé");

// ---------------------------------------------------------------- flux clients
woo.Reset();
var cMap = new MemoryMap();
var custFlow = new CustomerSyncFlow(
    new FixedCustomers(
        new Customer("C1", "a@x.fr", "Jean", "Dupont", "DUPONT SA", null, new Address("Jean", "Dupont", "DUPONT SA", "1 rue A", null, "75001", "Paris", "FR", "0102", "a@x.fr"), null),
        new Customer("C2", "A@X.fr", null, null, "AUTRE", null, new Address(null, null, "AUTRE", null, null, null, null, "FR", null, "A@X.fr"), null)),
    new WooCustomerPublisher(client), cMap, journal, "woo");
var rc = await custFlow.RunAsync(false, false, cts);
Check(rc.Created == 1 && rc.Skipped == 1, "clients : doublon d'e-mail écarté");
var cpost = woo.Requests.First(r => r.Method == "POST" && r.Path.Contains("/customers"));
Check(cpost.Body.Contains("\"username\":\"a@x.fr\"") && cpost.Body.Contains("sage_ct_num") && cpost.Body.Contains("\"postcode\":\"75001\""), "clients : corps du POST (username, meta Sage, adresse)");

// ---------------------------------------------------------------- flux commandes
var ordCfg = new OrderFlowConfig { ClientMode = "Unique", WebCustomerNumber = "WEB", ShippingArticleRef = "PORT", FeeArticleRef = "FRAIS" };
var oMap = new MemoryMap();
var sage = new FakeSage();
var oSource = new WooOrderSource(client, wooConfig);
var oFlow = new OrderImportFlow(oSource, sage, sage, oMap, journal, ordCfg, "woo");

woo.Reset();
woo.OrdersJson = OrderJson(55, "55", sku: "A1", total: "20.00", shipping: "5.00", orderTotal: "30.00");
var o1 = await oFlow.RunAsync(false, cts);
Check(o1.Created == 1 && sage.Created.Count == 1, "commandes : 1ère commande créée dans Sage");
var req = sage.Created[0];
Check(req.DocumentReference == "WC55" && req.CustomerNumber == "WEB" && req.Order.ShippingExclTax == 5m, "commandes : DO_Ref = WC55, client unique, port 5");
Check(req.Order.Lines.Single().UnitPriceExclTax == 10m && req.Order.Lines.Single().Quantity == 2m, "commandes : prix unitaire net = total / quantité");
var mark = woo.Requests.FirstOrDefault(r => r.Method == "PUT" && r.Path.EndsWith("/orders/55"));
Check(mark is not null && mark.Body.Contains("_sage_document") && mark.Body.Contains("BC001") && !mark.Body.Contains("\"status\""), "commandes : méta _sage_document posée, statut inchangé");
Check(woo.Requests.Any(r => r.Method == "POST" && r.Path.EndsWith("/orders/55/notes")), "commandes : note ajoutée");

var o2 = await oFlow.RunAsync(false, cts);
Check(sage.Created.Count == 1 && o2.Skipped == 1, "commandes : 2e passage = idempotent, pas de doublon dans Sage");

// plantage entre création Sage et correspondance : le document existe dans Sage (DO_Ref) mais pas dans la table
var oMap2 = new MemoryMap();
sage.ExistingRefs["WC55"] = "BC999";
var o3 = await new OrderImportFlow(oSource, sage, sage, oMap2, journal, ordCfg, "woo").RunAsync(false, cts);
Check(sage.Created.Count == 1 && o3.Skipped == 1 && (await oMap2.GetByExternalIdAsync("woo", "order", "55", cts))?.SageId == "BC999",
      "commandes : reprise après plantage, rattachement à la pièce BC999 sans recréer");
sage.ExistingRefs.Clear();

// rejets métier
woo.OrdersJson = OrderJson(60, "60", sku: "", total: "20.00", shipping: "0.00", orderTotal: "24.00");
var before = sage.Created.Count;
var o4 = await oFlow.RunAsync(false, cts);
Check(o4.Errors == 1 && sage.Created.Count == before && journal.Entries.Any(e => e.Key == "60" && e.Message.Contains("SKU")), "commandes : ligne sans SKU rejetée, rien écrit");

var noPort = new OrderFlowConfig { ClientMode = "Unique", WebCustomerNumber = "WEB" };
woo.OrdersJson = OrderJson(61, "61", sku: "A1", total: "20.00", shipping: "5.00", orderTotal: "30.00");
var o5 = await new OrderImportFlow(new WooOrderSource(client, wooConfig), sage, sage, new MemoryMap(), journal, noPort, "woo").RunAsync(false, cts);
Check(o5.Errors == 1 && journal.Entries.Any(e => e.Key == "61" && e.Message.Contains("ShippingArticleRef")), "commandes : port sans article de port rejeté");

// erreur Sage sur une commande n'arrête pas les suivantes
sage.FailFor = "62";
woo.OrdersJson = "[" + OrderJson(62, "62", "A1", "10.00", "0.00", "12.00").Trim('[', ']') + "," + OrderJson(63, "63", "A1", "10.00", "0.00", "12.00").Trim('[', ']') + "]";
var o6 = await oFlow.RunAsync(false, cts);
Check(o6.Errors == 1 && o6.Created == 1 && sage.Created.Any(c => c.Order.Number == "63"), "commandes : l'échec de la 62 n'empêche pas la 63");
sage.FailFor = null;

// écart de total : avertissement + note, document créé
sage.TotalOverride = 31.00m;
woo.OrdersJson = OrderJson(70, "70", "A1", "20.00", "5.00", "30.00");
woo.Reset();
var o7 = await oFlow.RunAsync(false, cts);
var note = woo.Requests.FirstOrDefault(r => r.Path.EndsWith("/orders/70/notes"));
Check(o7.Created == 1 && journal.Entries.Any(e => e.Key == "70" && e.Level == JournalLevel.Warning) && note is not null && note.Body.Contains("Attention"),
      "commandes : écart de total signalé (journal + note Woo)");
sage.TotalOverride = null;

// mode ParAcheteur : création du client Sage
var buyerCfg = new OrderFlowConfig { ClientMode = "ParAcheteur", CustomerNumberPrefix = "W", ShippingArticleRef = "PORT", CreateCustomerIfMissing = true };

// Par défaut (Sage = référentiel clients) : acheteur inconnu de Sage = commande rejetée, aucun client créé.
var strictCfg = new OrderFlowConfig { ClientMode = "ParAcheteur", ShippingArticleRef = "PORT" };
woo.OrdersJson = OrderJson(79, "79", "A1", "10.00", "0.00", "12.00", customerId: 5);
var beforeStrict = sage.Created.Count;
var strict = await new OrderImportFlow(new WooOrderSource(client, wooConfig), sage, sage, new MemoryMap(), journal, strictCfg, "woo").RunAsync(false, cts);
Check(strict.Errors == 1 && sage.Created.Count == beforeStrict && journal.Entries.Any(e => e.Key == "79" && e.Message.Contains("introuvable")),
      "ParAcheteur par défaut : acheteur inconnu de Sage = commande rejetée, aucun client créé");
var buyerMap = new MemoryMap();
woo.OrdersJson = OrderJson(80, "80", "A1", "10.00", "0.00", "12.00", customerId: 7);
var beforeBuyer = sage.Created.Count;
await new OrderImportFlow(new WooOrderSource(client, wooConfig), sage, sage, buyerMap, journal, buyerCfg, "woo").RunAsync(false, cts);
var created = sage.Created.Skip(beforeBuyer).Single();
Check(created.CustomerToCreate is { SageNumber: "W7" } && created.CustomerNumber == "W7", "ParAcheteur : client W7 à créer");
Check((await buyerMap.GetByExternalIdAsync("woo", "customer", "7", cts))?.SageId == "W7", "ParAcheteur : correspondance client enregistrée");

sage.EmailToNumber["jean@exemple.fr"] = "CLI042";
woo.OrdersJson = OrderJson(81, "81", "A1", "10.00", "0.00", "12.00", customerId: 0);
var beforeKnown = sage.Created.Count;
await new OrderImportFlow(new WooOrderSource(client, wooConfig), sage, sage, new MemoryMap(), journal, buyerCfg, "woo").RunAsync(false, cts);
var known = sage.Created.Skip(beforeKnown).Single();
Check(known.CustomerNumber == "CLI042" && known.CustomerToCreate is null, "ParAcheteur : client retrouvé par e-mail dans Sage");

// commandes déjà marquées filtrées par la source
woo.OrdersJson = OrderJson(90, "90", "A1", "10.00", "0.00", "12.00", marked: true);
var pending = await oSource.GetPendingOrdersAsync(10, cts);
Check(pending.Count == 0, "source : commande déjà marquée _sage_document ignorée");

// Régression : 120 commandes anciennes déjà importées (statut inchangé) puis 2 nouvelles.
// Avec une fenêtre fixe de 'max' commandes, les nouvelles ne seraient jamais atteintes.
var many = new List<string>();
for (var i = 1; i <= 120; i++) many.Add(OrderJson(1000 + i, (1000 + i).ToString(), "A1", "10.00", "0.00", "12.00", marked: true).Trim('[', ']'));
many.Add(OrderJson(2001, "2001", "A1", "10.00", "0.00", "12.00").Trim('[', ']'));
many.Add(OrderJson(2002, "2002", "A1", "10.00", "0.00", "12.00").Trim('[', ']'));
woo.OrdersJson = "[" + string.Join(",", many) + "]";
var fresh = await oSource.GetPendingOrdersAsync(5, cts);
Check(fresh.Select(o => o.Number).SequenceEqual(new[] { "2001", "2002" }), "source : nouvelles commandes atteintes derrière 120 commandes déjà importées");
var limited = await oSource.GetPendingOrdersAsync(1, cts);
Check(limited.Count == 1 && limited[0].Number == "2001", "source : respecte la limite max de commandes à traiter");

// erreurs API
woo.FailWith = HttpStatusCode.Unauthorized;
var threw = false;
try { await client.FindProductBySkuAsync("X", cts); } catch (WooApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && ex.Code == "woocommerce_rest_cannot_view") { threw = true; }
Check(threw, "client : erreur Woo remontée avec code et statut");
woo.FailWith = null;

// Woo : moyen de paiement, SIRET en méta, commande non payée lue seulement si son statut est déclaré
var b2bWooCfg = new WooConfig { BaseUrl = "https://shop.test", ConsumerKey = "ck", ConsumerSecret = "cs", UnpaidImportStatuses = new() { "on-hold" } };
using var b2bClient = new WooClient(b2bWooCfg, woo);
woo.Reset();
woo.OrdersJson = OrderJson(70, "70", "A1", "10.00", "0.00", "12.00")
    .Replace("\"status\": \"processing\"", "\"status\": \"on-hold\"")
    .Replace("\"payment_method_title\": \"Carte\"", "\"payment_method\": \"bacs\", \"payment_method_title\": \"Virement\", \"transaction_id\": \"TX1\"")
    .Replace("\"meta_data\": [  ]", "\"meta_data\": [ { \"key\": \"_billing_siret\", \"value\": \"552 081 317 00038\" } ]");
var wooB2b = (await new WooOrderSource(b2bClient, b2bWooCfg).GetPendingOrdersAsync(5, cts)).Single();
Check(woo.Requests.Any(r => r.Path.Contains("status=processing%2Con-hold")), "woo b2b : statuts non payés ajoutés à la requête");
Check(!wooB2b.IsPaid && wooB2b.PaymentMethodId == "bacs" && wooB2b.TransactionReference == "TX1", "woo b2b : commande on-hold non payée, identifiant du moyen de paiement");
Check(wooB2b.BuyerOrConsumer is { Kind: BuyerKind.Business, Siret: "55208131700038" }, "woo b2b : SIRET lu dans la méta de la commande");

// ---------------------------------------------------------------- plugin Shopify et configuration par plugins
await ShopifyTests.RunAsync(Check, journal);
await B2BTests.RunAsync(Check);
await CustomerModeTests.RunAsync(Check);
OrderCheckTests.Run(Check);
DiagnosticHintTests.Run(Check);
ConfigEditorBoolTests.Run(Check);
SecretTests.Run(Check);
await EdgeCaseTests.RunAsync(Check);
LevyTests.Run(Check);
SqlUnreachableHintTests.Run(Check);
await RetryTests.RunAsync(Check);
await SqliteRetryTests.RunAsync(Check);
BackOfficeTests.Run(Check);
await LicensingTests.RunAsync(Check);

Console.WriteLine();
Console.WriteLine(failures == 0 ? "TOUS LES TESTS PASSENT" : $"{failures} ECHEC(S)");
return failures == 0 ? 0 : 1;

static string OrderJson(long id, string number, string sku, string total, string shipping, string orderTotal, long customerId = 0, bool marked = false) => $$"""
[{
  "id": {{id}}, "number": "{{number}}", "status": "processing", "currency": "EUR",
  "date_created": "2026-11-20T09:12:00", "total": "{{orderTotal}}", "shipping_total": "{{shipping}}",
  "customer_id": {{customerId}}, "customer_note": "",
  "payment_method_title": "Carte",
  "billing": { "first_name": "Jean", "last_name": "Dupont", "company": "", "address_1": "1 rue A", "address_2": "", "city": "Paris", "postcode": "75001", "country": "FR", "email": "jean@exemple.fr", "phone": "0102030405" },
  "shipping": { "first_name": "Jean", "last_name": "Dupont", "company": "", "address_1": "1 rue A", "address_2": "", "city": "Paris", "postcode": "75001", "country": "FR" },
  "line_items": [ { "name": "Café", "sku": "{{sku}}", "quantity": 2, "subtotal": "{{total}}", "total": "{{total}}" } ],
  "shipping_lines": [ { "method_title": "Colissimo", "total": "{{shipping}}" } ],
  "fee_lines": [],
  "meta_data": [ {{(marked ? "{ \"key\": \"_sage_document\", \"value\": \"BC1\" }" : "")}} ]
}]
""";

// ====================================================================== doubles de test

sealed record Recorded(string Method, string Path, string Body, string? Auth);

sealed class FakeWoo : HttpMessageHandler
{
    public List<Recorded> Requests { get; } = new();
    public string OrdersJson { get; set; } = "[]";
    public string VariationsJson { get; set; } = "[]";
    public HttpStatusCode? FailWith { get; set; }
    private long _nextProductId = 101;

    public void Reset() => Requests.Clear();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        var path = request.RequestUri!.PathAndQuery;
        var method = request.Method.Method;
        Requests.Add(new Recorded(method, path, body, request.Headers.Authorization?.ToString()));

        if (FailWith is { } status)
            return Json(status, "{\"code\":\"woocommerce_rest_cannot_view\",\"message\":\"Non autorisé\"}");

        if (method == "GET" && path.Contains("/variations?")) return Json(HttpStatusCode.OK, VariationsJson);
        if (method == "POST" && path.EndsWith("/variations/batch")) return Json(HttpStatusCode.OK, "{\"create\":[],\"update\":[]}");
        if (method == "GET" && path.Contains("/products?sku=")) return Json(HttpStatusCode.OK, "[]");
        if (method == "POST" && path.EndsWith("/products")) return Json(HttpStatusCode.Created, $"{{\"id\":{_nextProductId++},\"sku\":\"x\"}}");
        if (method == "PUT" && path.Contains("/products/")) return Json(HttpStatusCode.OK, "{\"id\":101}");
        if (method == "GET" && path.Contains("/customers?email=")) return Json(HttpStatusCode.OK, "[]");
        if (method == "POST" && path.EndsWith("/customers")) return Json(HttpStatusCode.Created, "{\"id\":900,\"email\":\"a@x.fr\"}");
        if (method == "GET" && path.Contains("/orders?")) return Json(HttpStatusCode.OK, OrdersPage(path));
        if (method == "PUT" && path.Contains("/orders/")) return Json(HttpStatusCode.OK, "{\"id\":1}");
        if (method == "POST" && path.EndsWith("/notes")) return Json(HttpStatusCode.Created, "{\"id\":1}");

        return Json(HttpStatusCode.NotFound, "{\"code\":\"rest_no_route\",\"message\":\"Route inconnue\"}");
    }

    // Pagination comme WooCommerce : per_page et page lus dans l'URL, tranche du tableau JSON de OrdersJson.
    private string OrdersPage(string path)
    {
        var query = System.Web.HttpUtility.ParseQueryString(path[(path.IndexOf('?') + 1)..]);
        var perPage = int.Parse(query["per_page"] ?? "10");
        var page = int.Parse(query["page"] ?? "1");

        using var doc = System.Text.Json.JsonDocument.Parse(OrdersJson);
        var items = doc.RootElement.EnumerateArray().Select(e => e.GetRawText()).Skip((page - 1) * perPage).Take(perPage);
        return "[" + string.Join(",", items) + "]";
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

sealed class FakeSage : IOrderSink, IReferentialLookup
{
    public List<OrderSinkRequest> Created { get; } = new();
    public Dictionary<string, string> ExistingRefs { get; } = new();
    public Dictionary<string, string> EmailToNumber { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? FailFor { get; set; }
    public decimal? TotalOverride { get; set; }
    private int _seq = 1;

    public Task<OrderSinkResult> CreateOrderAsync(OrderSinkRequest request, CancellationToken ct)
    {
        if (request.Order.Number == FailFor) throw new InvalidOperationException("Sage indisponible");
        Created.Add(request);
        return Task.FromResult(new OrderSinkResult($"BC{_seq++:000}", TotalOverride ?? request.Order.TotalInclTax));
    }

    public Task<string?> FindDocumentNumberByReferenceAsync(string reference, CancellationToken ct) =>
        Task.FromResult(ExistingRefs.TryGetValue(reference, out var n) ? n : null);

    public Dictionary<string, string> ExistingWebNumbers { get; } = new();
    public Task<string?> FindDocumentNumberByWebNumberAsync(string webNumber, CancellationToken ct) =>
        Task.FromResult(ExistingWebNumbers.TryGetValue(webNumber, out var n) ? n : null);

    public Task<string?> FindCustomerNumberByEmailAsync(string email, CancellationToken ct) =>
        Task.FromResult(EmailToNumber.TryGetValue(email, out var n) ? n : null);

    public Dictionary<string, string> SiretToNumber { get; } = new();
    public Task<string?> FindCustomerNumberBySiretAsync(string siret, CancellationToken ct) =>
        Task.FromResult(SiretToNumber.TryGetValue(siret, out var n) ? n : null);

    // Le faux Sage renvoie le total dans le résultat du writer : ce chemin n'est utilisé que si TotalOverride est absent.
    public Task<decimal?> GetDocumentTotalInclTaxAsync(string documentNumber, CancellationToken ct) =>
        Task.FromResult<decimal?>(null);
}

sealed class MemoryMap : IIdMap
{
    private readonly Dictionary<(string, string, string), MapEntry> _bySage = new();

    public Task<MapEntry?> GetBySageIdAsync(string platform, string entity, string sageId, CancellationToken ct) =>
        Task.FromResult(_bySage.TryGetValue((platform, entity, sageId), out var e) ? e : null);

    public Task<MapEntry?> GetByExternalIdAsync(string platform, string entity, string externalId, CancellationToken ct) =>
        Task.FromResult(_bySage.Values.FirstOrDefault(e => e.Platform == platform && e.Entity == entity && e.ExternalId == externalId));

    public Task<IReadOnlyList<MapEntry>> ListAsync(string platform, string entity, string? hash, int max, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<MapEntry>>(_bySage.Values
            .Where(e => e.Platform == platform && e.Entity == entity && (hash is null || e.Hash == hash))
            .Take(max).ToList());

    public Task SaveAsync(MapEntry entry, CancellationToken ct)
    {
        _bySage[(entry.Platform, entry.Entity, entry.SageId)] = entry;
        return Task.CompletedTask;
    }
}

sealed class ListJournal : IJournal
{
    public List<(JournalLevel Level, string Flow, string Key, string Message)> Entries { get; } = new();
    public void Write(JournalLevel level, string flow, string key, string message) => Entries.Add((level, flow, key, message));
}

sealed class FixedProducts(params Product[] products) : IProductSource
{
    public Product[] Products { get; set; } = products;
    public Task<IReadOnlyList<Product>> GetProductsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Product>>(Products);
}

sealed class FixedCustomers(params Customer[] customers) : ICustomerSource
{
    public Task<CustomerBatch> GetCustomersAsync(CancellationToken ct) =>
        Task.FromResult(new CustomerBatch(customers, Array.Empty<Rejection>()));
}
