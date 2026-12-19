using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Connector.Core;
using Connector.Core.Configuration;
using Connector.Engine;
using Connectors.PrestaShop;

// Tests du plugin PrestaShop : faux Webservice XML, aucun accès réseau.
static class PrestaShopTests
{
    public static async Task RunAsync(Action<bool, string> check, IJournal journal)
    {
        var ct = CancellationToken.None;
        var cfg = new PrestaShopConfig { BaseUrl = "https://ps.test", ApiKey = "KEY", ImportStateIds = new() { 2, 3 }, StateAfterImport = 9, TaxRulesGroupId = 1 };
        var art = new ArticleFlowConfig();
        var delays = 0;
        Task NoDelay(TimeSpan _, CancellationToken __) { delays++; return Task.CompletedTask; }

        var fake = new FakePresta();
        using var client = new PrestaShopClient(cfg, fake, NoDelay);
        var products = new PrestaShopProductPublisher(client, cfg, art);
        var product = new Product("A1", "Café Éthiopie", 10m, false, 0.25m, true, 10.9m, "3760000000001");

        // ------------------------------------------------------------ produits : création
        var created = await products.UpsertAsync(product, null, ct);
        check(created.Created && created.ExternalId == "321", "prestashop produit : création, identifiant renvoyé");
        check(fake.Auth.All(a => a == "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("KEY:"))), "prestashop : clé du Webservice en Basic auth, mot de passe vide");
        var post = XDocument.Parse(fake.Last("POST", "products").Body).Root!.Element("product")!;
        check(Val(post, "reference") == "A1" && Val(post, "price") == "10.000000" && Val(post, "active") == "0"
              && Val(post, "id_tax_rules_group") == "1" && Val(post, "id_category_default") == "2" && Val(post, "ean13") == "3760000000001"
              && Val(post, "weight") == "0.250", "prestashop produit : référence, prix HT, brouillon (active 0), taxe, catégorie, EAN, poids");
        check(post.Element("name")!.Elements("language").All(l => l.Value == "Café Éthiopie") && post.Element("name")!.Elements("language").Count() == 2
              && post.Element("link_rewrite")!.Elements("language").All(l => l.Value == "cafe-ethiopie"), "prestashop produit : nom et adresse de page dans toutes les langues");
        check(post.Element("manufacturer_name") is null && post.Element("quantity") is null
              && post.Element("associations")!.Elements().Count() == 1 && post.Element("associations")!.Element("categories")!.Elements("category").Single().Element("id")!.Value == "2",
              "prestashop produit : champs en lecture seule retirés, seule l'association catégorie envoyée");
        var stockPut = XDocument.Parse(fake.Last("PUT", "stock_availables/55").Body).Root!.Element("stock_available")!;
        check(Val(stockPut, "quantity") == "10" && Val(stockPut, "depends_on_stock") == "0", "prestashop stock : quantité entière 10, depends_on_stock 0");

        // ------------------------------------------------------------ produits : mise à jour
        fake.Reset();
        fake.ExistingReference = "A1";
        var upd = await products.UpsertAsync(product, "9", ct);
        var put = XDocument.Parse(fake.Last("PUT", "products/9").Body).Root!.Element("product")!;
        check(!upd.Created && upd.ExternalId == "9" && !fake.Has("POST", "products")
              && Val(put, "price") == "10.000000" && put.Element("associations") is null && put.Element("manufacturer_name") is null
              && put.Element("link_rewrite") is not null && fake.Has("PUT", "stock_availables/55"),
              "prestashop produit : référence existante = relecture, PUT sans lecture seule ni associations, stock mis à jour");

        fake.Reset();
        fake.ExistingReference = "A1";
        await new PrestaShopProductPublisher(client, cfg, new ArticleFlowConfig { SyncFields = new() { "stock" } }).UpsertAsync(product, null, ct);
        check(!fake.Has("PUT", "products/9") && fake.Has("PUT", "stock_availables/55"), "prestashop produit : SyncFields respecté (stock seul)");

        var rejected = false;
        try { await products.UpsertAsync(product with { PriceIncludesTax = true }, null, ct); } catch (RejectedException) { rejected = true; }
        check(rejected, "prestashop produit : prix TTC Sage refusé (PrestaShop = HT)");

        fake.Reset();
        fake.ExistingReference = "A1";
        fake.Duplicate = true;
        rejected = false;
        try { await products.UpsertAsync(product, null, ct); } catch (RejectedException ex) when (ex.Message.Contains("plusieurs")) { rejected = true; }
        check(rejected, "prestashop produit : référence en double refusée");
        fake.Duplicate = false;

        rejected = false;
        try { await products.UpsertAsync(product with { Sku = "A|B" }, null, ct); } catch (RejectedException) { rejected = true; }
        check(rejected, "prestashop produit : référence avec caractère de filtre (|) refusée plutôt que mal interprétée");

        // produit supprimé côté boutique : identifiant connu introuvable = recréation
        fake.Reset();
        var recreated = await products.UpsertAsync(product with { Sku = "Z9" }, "777", ct);
        check(recreated.Created && fake.Has("POST", "products"), "prestashop produit : identifiant connu disparu = recréé");

        // ------------------------------------------------------------ erreurs et reprises
        fake.Reset();
        fake.FailPost = (HttpStatusCode.BadRequest, "<prestashop><errors><error><code>84</code><message><![CDATA[Le champ price est invalide]]></message></error></errors></prestashop>");
        var msg = "";
        try { await products.UpsertAsync(product with { Sku = "E1" }, null, ct); } catch (PrestaShopApiException ex) { msg = ex.Message; }
        check(msg.Contains("400") && msg.Contains("price est invalide"), "prestashop erreurs : message du Webservice remonté");
        fake.FailPost = null;

        fake.Reset();
        delays = 0;
        fake.GetFailures = 2;
        await products.UpsertAsync(product with { Sku = "R1" }, null, ct);
        check(delays == 2 && fake.Has("POST", "products"), "prestashop reprise : GET en erreur 500 rejoué avec attente");

        fake.Reset();
        fake.FailPost = (HttpStatusCode.InternalServerError, "oops");
        var posts = 0;
        try { await products.UpsertAsync(product with { Sku = "R2" }, null, ct); } catch (PrestaShopApiException) { posts = fake.Count("POST", "products"); }
        check(posts == 1, "prestashop reprise : POST en erreur 500 jamais rejoué (la création a pu aboutir)");
        fake.FailPost = null;

        // ------------------------------------------------------------ clients
        fake.Reset();
        var customers = new PrestaShopCustomerPublisher(client, cfg);
        var bill = new Address("Jean2", "Dupont", "ACME", "1 rue A", null, "75001", "Paris", "FR", "0102030405", "jean@x.fr");
        var cust = new Customer("C1", "jean@x.fr", "Jean2", "Dupont", "ACME", null, bill, bill with { Line1 = "2 rue B" });
        var cr = await customers.UpsertAsync(cust, null, ct);
        var c = XDocument.Parse(fake.Last("POST", "customers").Body).Root!.Element("customer")!;
        check(cr.Created && cr.ExternalId == "5" && Val(c, "email") == "jean@x.fr" && Val(c, "firstname") == "Jean" && Val(c, "note") == "Sage : C1"
              && Val(c, "id_default_group") == "3" && Val(c, "passwd")!.Length >= 16 && c.Element("associations") is null,
              "prestashop client : création (nom nettoyé, note Sage, groupe, mot de passe aléatoire)");
        var addrPosts = fake.All("POST", "addresses").Select(x => XDocument.Parse(x.Body).Root!.Element("address")!).ToList();
        check(addrPosts.Count == 2 && addrPosts[0].Element("alias")!.Value == "Sage" && addrPosts[1].Element("alias")!.Value == "Sage-livraison"
              && Val(addrPosts[0], "id_country") == "8" && Val(addrPosts[0], "id_customer") == "5" && Val(addrPosts[1], "address1") == "2 rue B",
              "prestashop client : adresses facturation et livraison, pays résolu par code ISO");

        fake.Reset();
        fake.ExistingEmail = "jean@x.fr";
        var cu = await customers.UpsertAsync(cust, "5", ct);
        var cput = XDocument.Parse(fake.Last("PUT", "customers/5").Body).Root!.Element("customer")!;
        check(!cu.Created && !fake.Has("POST", "customers") && cput.Element("passwd") is null && Val(cput, "note") == "Sage : C1",
              "prestashop client : mise à jour sans renvoyer le mot de passe haché");

        fake.Reset();
        rejected = false;
        try { await customers.UpsertAsync(cust with { Billing = bill with { CountryIso2 = "ZZ" } }, null, ct); } catch (RejectedException ex) when (ex.Message.Contains("ZZ")) { rejected = true; }
        check(rejected, "prestashop client : pays inconnu refusé avec motif");

        // ------------------------------------------------------------ commandes
        fake.Reset();
        var source = new PrestaShopOrderSource(client, cfg);
        var pending = await source.GetPendingOrdersAsync(10, ct);
        check(fake.Last("GET", "orders").Query.Contains("filter[current_state]=[2|3]") && fake.Last("GET", "orders").Query.Contains("display=full") && fake.Last("GET", "orders").Query.Contains("sort=[id_ASC]"),
              "prestashop commandes : filtre sur les états à importer, tri par id, display=full");
        check(pending.Count == 1, "prestashop commandes : une commande lue");
        var o = pending[0];
        check(o.ExternalId == "55" && o.Number == "55" && o.Currency == "EUR" && o.CustomerEmail == "jean@x.fr" && o.ExternalCustomerId == "5"
              && o.Billing.CountryIso2 == "FR" && o.Billing.City == "Paris" && o.Billing.Email == "jean@x.fr"
              && o.ShippingExclTax == 5m && o.TotalInclTax == 30m && o.PaymentMethod == "Virement",
              "prestashop commandes : numéro = id, client, adresses, devise ISO, port HT, total TTC");
        // Remise de 2 € HT sur 20 € d'articles + 5 € de port : répartie au prorata (1,60 sur la ligne, 0,40 sur le port),
        // plus de ligne de remise à un seul taux de TVA.
        check(o.Lines.Count == 1 && o.Lines[0].Sku == "A1" && o.Lines[0].Quantity == 2 && o.Lines[0].UnitPriceExclTax == 10m
              && o.Lines[0].DiscountExclTax == 1.60m && o.ShippingDiscountExclTax == 0.40m && o.Lines.All(l => l.Kind == OrderLineKind.Product),
              "prestashop commandes : lignes HT au prix d'origine, remise de la commande répartie sur les lignes et le port");

        // Répartition de la remise : chaque part suit le taux de TVA de sa ligne.
        var multi = DiscountAllocation.Allocate(new[] { 80m, 20m }, 10m);
        check(multi[0] == 8m && multi[1] == 2m, "remise : 10 € sur 80 € (20 %) + 20 € (5,5 %) = 8 € + 2 €, au prorata");
        var thirds = DiscountAllocation.Allocate(new[] { 10m, 10m, 10m }, 1m);
        check(thirds.Sum() == 1m && thirds.All(s => s is 0.33m or 0.34m), "remise : arrondis au centime, somme exacte");
        var uneven = DiscountAllocation.Allocate(new[] { 33.33m, 0m, 66.67m, 12.5m }, 7.77m);
        check(uneven.Sum() == 7.77m && uneven[1] == 0m && uneven[2] > uneven[0], "remise : base nulle exclue, reste d'arrondi sur la plus grosse ligne");
        check(DiscountAllocation.Allocate(new[] { 10m }, 0m).All(s => s == 0m), "remise : aucune remise = rien à répartir");
        var tooBig = false;
        try { DiscountAllocation.Allocate(new[] { 10m, 5m }, 20m); } catch (RejectedException) { tooBig = true; }
        check(tooBig, "remise : supérieure au montant de la commande = commande refusée avec motif");

        // Commande à deux taux, port offert par une règle panier : la remise couvre aussi le port.
        fake.Reset();
        fake.OrderXmlOverride = """
            <order>
              <id>56</id><id_customer>5</id_customer><id_address_invoice>7</id_address_invoice><id_address_delivery>7</id_address_delivery>
              <id_currency>1</id_currency><current_state>2</current_state><date_add>2026-11-21 10:00:00</date_add><payment>Carte</payment>
              <total_paid_tax_incl>105.10</total_paid_tax_incl><total_shipping_tax_excl>6.00</total_shipping_tax_excl>
              <total_discounts_tax_excl>16.00</total_discounts_tax_excl><total_wrapping_tax_excl>0.00</total_wrapping_tax_excl>
              <associations><order_rows>
                <order_row><id>1</id><product_id>9</product_id><product_name>Bague</product_name><product_reference>BAG</product_reference><product_quantity>1</product_quantity><unit_price_tax_excl>80.000000</unit_price_tax_excl></order_row>
                <order_row><id>2</id><product_id>10</product_id><product_name>Livre</product_name><product_reference>LIV</product_reference><product_quantity>2</product_quantity><unit_price_tax_excl>10.000000</unit_price_tax_excl></order_row>
              </order_rows></associations>
            </order>
            """;
        var o2 = (await source.GetPendingOrdersAsync(10, ct))[0];
        check(o2.Lines.Count == 2 && o2.Lines.Sum(l => l.DiscountExclTax) + o2.ShippingDiscountExclTax == 16m
              // 16 × 80/106 = 12,08 ; 16 × 20/106 = 3,02 ; 16 × 6/106 = 0,91 ; somme 16,01 : le centime en trop est repris sur la bague.
              && o2.Lines[0].DiscountExclTax == 12.07m && o2.Lines[1].DiscountExclTax == 3.02m && o2.ShippingDiscountExclTax == 0.91m
              && o2.Lines[0].NetExclTax == 67.93m && o2.Lines[1].NetExclTax == 16.98m,
              "prestashop commandes : deux taux de TVA, remise répartie au prorata (articles et port), somme exacte");
        fake.OrderXmlOverride = null;

        // pagination : une page pleine appelle la suivante
        fake.Reset();
        fake.OrderCount = 120;
        var many = await source.GetPendingOrdersAsync(200, ct);
        check(many.Count == 120 && fake.All("GET", "orders").Count == 3 && fake.All("GET", "orders").Any(x => x.Query.Contains("limit=50,50")),
              "prestashop commandes : pagination limit=offset,50 jusqu'à la dernière page");
        fake.Reset();
        check((await source.GetPendingOrdersAsync(5, ct)).Count == 5, "prestashop commandes : respecte le maximum demandé");
        fake.OrderCount = 1;

        // marquage
        fake.Reset();
        await source.MarkImportedAsync(o, "BC042", null, ct);
        var hist = XDocument.Parse(fake.Last("POST", "order_histories").Body).Root!.Element("order_history")!;
        check(Val(hist, "id_order") == "55" && Val(hist, "id_order_state") == "9", "prestashop commandes : passage à l'état « importée » via order_histories");
        fake.Reset();
        fake.OrderState = "9";
        await source.MarkImportedAsync(o, "BC042", null, ct);
        check(!fake.Has("POST", "order_histories"), "prestashop commandes : déjà dans l'état final = rien à écrire (idempotent)");
        fake.OrderState = "2";

        // flux complet
        fake.Reset();
        var sage = new FakeSage();
        var oCfg = new OrderFlowConfig { ClientMode = "Unique", WebCustomerNumber = "WEB", ShippingArticleRef = "PORT", FeeArticleRef = "REMISE", DocumentRefPrefix = "PS" };
        var report = await new OrderImportFlow(new PrestaShopOrderSource(client, cfg), sage, sage, new MemoryMap(), journal, oCfg, "prestashop").RunAsync(false, ct);
        check(report.Created == 1 && sage.Created[0].DocumentReference == "PS55" && fake.Has("POST", "order_histories"),
              "prestashop flux : commande importée, DO_Ref = préfixe + id, commande passée à l'état final");

        // ------------------------------------------------------------ utilitaires, fabrique
        check(PrestaShopProductPublisher.Slug("Café Éthiopie 250 g!", "A1") == "cafe-ethiopie-250-g" && PrestaShopProductPublisher.Slug("***", "REF 1") == "ref-1",
              "prestashop : adresse de page sans accents ni symboles, repli sur la référence");
        check(PrestaShopCustomerPublisher.Name("Jean-Pierre 3 (bis)", "-") == "Jean-Pierre bis" && PrestaShopCustomerPublisher.Name("123", "-") == "-",
              "prestashop : nom nettoyé des caractères refusés par PrestaShop");

        AdapterContext Ctx(string json, bool orders = true, bool ttc = false) =>
            new("SOC", JsonDocument.Parse(json).RootElement, new ArticleFlowConfig { ShopPricesIncludeTax = ttc }, new CustomerFlowConfig(), new OrderFlowConfig { Enabled = orders }, false);
        bool Throws(string json, bool orders = true, bool ttc = false)
        {
            try { new PrestaShopChannelFactory().Create(Ctx(json, orders, ttc)).Dispose(); return false; } catch (InvalidDataException) { return true; }
        }

        const string Good = """{ "BaseUrl": "https://b.fr", "ApiKey": "K", "StateAfterImport": 9 }""";
        using (var ok = new PrestaShopChannelFactory().Create(Ctx(Good)))
            check(ok.Products is not null && ok.Customers is not null && ok.Orders is not null, "prestashop fabrique : les trois ports sont fournis");
        check(Throws("""{ "BaseUrl": "http://b.fr", "ApiKey": "K", "StateAfterImport": 9 }"""), "prestashop fabrique : HTTP refusé");
        check(!Throws("""{ "BaseUrl": "http://localhost:8081", "ApiKey": "K", "StateAfterImport": 9 }"""), "prestashop fabrique : HTTP accepté pour localhost (PoC)");
        check(Throws("""{ "BaseUrl": "http://localhost.evil.fr", "ApiKey": "K", "StateAfterImport": 9 }"""), "prestashop fabrique : HTTP refusé pour un domaine ressemblant à localhost");
        check(Throws("""{ "BaseUrl": "https://b.fr/api", "ApiKey": "K", "StateAfterImport": 9 }"""), "prestashop fabrique : URL terminée par /api refusée");
        check(Throws("""{ "BaseUrl": "https://b.fr", "StateAfterImport": 9 }"""), "prestashop fabrique : clé absente refusée");
        check(Throws("""{ "BaseUrl": "https://b.fr", "ApiKey": "K" }"""), "prestashop fabrique : StateAfterImport obligatoire pour les commandes");
        check(!Throws("""{ "BaseUrl": "https://b.fr", "ApiKey": "K" }""", orders: false), "prestashop fabrique : StateAfterImport inutile si les commandes sont désactivées");
        check(Throws("""{ "BaseUrl": "https://b.fr", "ApiKey": "K", "ImportStateIds": [2, 9], "StateAfterImport": 9 }"""), "prestashop fabrique : état final dans les états importés refusé (boucle)");
        check(Throws(Good, ttc: true), "prestashop fabrique : ShopPricesIncludeTax true refusé");

        static string? Val(XElement parent, string name) => parent.Element(name)?.Value;
    }
}

sealed record PCall(string Method, string Path, string Query, string Body);

/// <summary>Faux Webservice PrestaShop (XML) : répond selon la méthode et la ressource.</summary>
sealed class FakePresta : HttpMessageHandler
{
    private readonly List<PCall> _calls = new();
    public List<string> Auth { get; } = new();
    public string? ExistingReference { get; set; }
    public string? ExistingEmail { get; set; }
    public bool Duplicate { get; set; }
    public int OrderCount { get; set; } = 1;
    /// <summary>XML de commande à renvoyer à la place de la commande type (scénarios particuliers).</summary>
    public string? OrderXmlOverride { get; set; }
    public string OrderState { get; set; } = "2";
    public int GetFailures { get; set; }
    public (HttpStatusCode Code, string Body)? FailPost { get; set; }

    public void Reset()
    {
        _calls.Clear(); Auth.Clear();
        ExistingReference = ExistingEmail = null; Duplicate = false; GetFailures = 0; FailPost = null;
    }

    public PCall Last(string method, string path) => _calls.Last(c => c.Method == method && c.Path == path);
    public List<PCall> All(string method, string path) => _calls.Where(c => c.Method == method && c.Path == path).ToList();
    public bool Has(string method, string path) => _calls.Any(c => c.Method == method && c.Path == path);
    public int Count(string method, string path) => All(method, path).Count;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        var path = request.RequestUri!.AbsolutePath.Replace("/api/", "").Trim('/');
        var query = Uri.UnescapeDataString(request.RequestUri.Query.TrimStart('?'));
        var method = request.Method.Method;
        Auth.Add(request.Headers.Authorization!.ToString());
        _calls.Add(new PCall(method, path, query, body));

        if (method == "GET" && GetFailures > 0) { GetFailures--; return Reply(HttpStatusCode.InternalServerError, "oops"); }
        if (method == "POST" && FailPost is { } f) return Reply(f.Code, f.Body);

        // Listes (display=[id]) : l'identifiant est un sous-élément, comme dans les vraies réponses.
        if (method == "GET" && path == "products" && query.Contains("filter[reference]"))
        {
            var ids = ExistingReference is not null && query.Contains($"[{ExistingReference}]") ? (Duplicate ? new[] { 9, 10 } : new[] { 9 }) : Array.Empty<int>();
            return Reply(HttpStatusCode.OK, List("products", "product", ids));
        }
        if (method == "GET" && path == "customers" && query.Contains("filter[email]"))
            return Reply(HttpStatusCode.OK, List("customers", "customer", ExistingEmail is not null && query.Contains($"[{ExistingEmail}]") ? new[] { 5 } : Array.Empty<int>()));
        if (method == "GET" && path == "stock_availables") return Reply(HttpStatusCode.OK, List("stock_availables", "stock_available", new[] { 55 }));
        if (method == "GET" && path == "addresses" && query.Contains("filter[")) return Reply(HttpStatusCode.OK, List("addresses", "address", Array.Empty<int>()));
        if (method == "GET" && path == "countries" && query.Contains("filter[iso_code]"))
            return Reply(HttpStatusCode.OK, List("countries", "country", query.Contains("[FR]") ? new[] { 8 } : Array.Empty<int>()));

        // Schémas vierges
        if (method == "GET" && query.Contains("schema=blank")) return Reply(HttpStatusCode.OK, Blank(path));

        // Ressources unitaires
        if (method == "GET" && path == "products/9") return Reply(HttpStatusCode.OK, Product9());
        if (method == "GET" && path.StartsWith("products/")) return Reply(HttpStatusCode.NotFound, "<prestashop><errors><error><code>5</code><message><![CDATA[Product not found]]></message></error></errors></prestashop>");
        if (method == "GET" && path == "stock_availables/55") return Reply(HttpStatusCode.OK, "<prestashop><stock_available><id>55</id><id_product>9</id_product><quantity>3</quantity><depends_on_stock>1</depends_on_stock><out_of_stock>2</out_of_stock></stock_available></prestashop>");
        if (method == "GET" && path == "customers/5") return Reply(HttpStatusCode.OK, "<prestashop><customer><id>5</id><email>jean@x.fr</email><firstname>Jean</firstname><lastname>Dupont</lastname><passwd>$2y$hash</passwd><note></note><associations><groups><group><id>3</id></group></groups></associations></customer></prestashop>");
        if (method == "GET" && path.StartsWith("addresses/")) return Reply(HttpStatusCode.OK, "<prestashop><address><id>7</id><id_country>8</id_country><firstname>Jean</firstname><lastname>Dupont</lastname><company></company><address1>1 rue A</address1><address2></address2><postcode>75001</postcode><city>Paris</city><phone>0102030405</phone></address></prestashop>");
        if (method == "GET" && path == "countries/8") return Reply(HttpStatusCode.OK, "<prestashop><country><id>8</id><iso_code>FR</iso_code></country></prestashop>");
        if (method == "GET" && path == "currencies/1") return Reply(HttpStatusCode.OK, "<prestashop><currency><id>1</id><iso_code>EUR</iso_code></currency></prestashop>");
        if (method == "GET" && path == "orders" ) return Reply(HttpStatusCode.OK, Orders(query));
        if (method == "GET" && path.StartsWith("orders/")) return Reply(HttpStatusCode.OK, $"<prestashop><order><id>55</id><current_state>{OrderState}</current_state></order></prestashop>");

        // Écritures
        if (method == "POST" && path == "products") return Reply(HttpStatusCode.Created, "<prestashop><product><id>321</id></product></prestashop>");
        if (method == "POST" && path == "customers") return Reply(HttpStatusCode.Created, "<prestashop><customer><id>5</id></customer></prestashop>");
        if (method == "POST" && path == "addresses") return Reply(HttpStatusCode.Created, "<prestashop><address><id>7</id></address></prestashop>");
        if (method == "POST" && path == "order_histories") return Reply(HttpStatusCode.Created, "<prestashop><order_history><id>1</id></order_history></prestashop>");
        if (method == "PUT") return Reply(HttpStatusCode.OK, "<prestashop/>");

        return Reply(HttpStatusCode.NotFound, "<prestashop><errors><error><code>1</code><message>Route inconnue</message></error></errors></prestashop>");
    }

    private static string List(string plural, string singular, int[] ids) =>
        $"<prestashop><{plural}>{string.Concat(ids.Select(i => $"<{singular}><id><![CDATA[{i}]]></id></{singular}>"))}</{plural}></prestashop>";

    private static string Blank(string path) => path switch
    {
        "products" => """
            <prestashop xmlns:xlink="http://www.w3.org/1999/xlink"><product>
              <id></id><manufacturer_name></manufacturer_name><quantity></quantity><position_in_category></position_in_category>
              <id_category_default></id_category_default><id_tax_rules_group></id_tax_rules_group><reference></reference><price></price><weight></weight><ean13></ean13>
              <active></active><state></state><minimal_quantity></minimal_quantity><available_for_order></available_for_order><show_price></show_price><indexed></indexed><visibility></visibility>
              <name><language id="1"></language><language id="2"></language></name>
              <link_rewrite><language id="1"></language><language id="2"></language></link_rewrite>
              <associations>
                <categories><category><id></id></category></categories>
                <combinations><combination><id></id></combination></combinations>
                <product_features><product_feature><id></id></product_feature></product_features>
              </associations>
            </product></prestashop>
            """,
        "customers" => "<prestashop><customer><id></id><id_default_group></id_default_group><id_lang></id_lang><passwd></passwd><lastname></lastname><firstname></firstname><email></email><note></note><company></company><active></active><newsletter></newsletter><optin></optin><associations><groups><group><id></id></group></groups></associations></customer></prestashop>",
        "addresses" => "<prestashop><address><id></id><id_customer></id_customer><id_country></id_country><alias></alias><company></company><lastname></lastname><firstname></firstname><address1></address1><address2></address2><postcode></postcode><city></city><phone></phone><deleted></deleted></address></prestashop>",
        "order_histories" => "<prestashop><order_history><id></id><id_employee></id_employee><id_order_state></id_order_state><id_order></id_order></order_history></prestashop>",
        _ => "<prestashop/>"
    };

    private static string Product9() => """
        <prestashop xmlns:xlink="http://www.w3.org/1999/xlink"><product>
          <id>9</id><manufacturer_name>Marque</manufacturer_name><quantity>3</quantity><position_in_category>1</position_in_category>
          <reference>A1</reference><price>8.000000</price><weight>0.100</weight>
          <name><language id="1">Ancien nom</language></name>
          <link_rewrite><language id="1">ancien-nom</language></link_rewrite>
          <associations><categories><category><id>2</id></category></categories></associations>
        </product></prestashop>
        """;

    private string Orders(string query)
    {
        var offset = 0;
        var m = System.Text.RegularExpressions.Regex.Match(query, @"limit=(\d+),(\d+)");
        if (m.Success) offset = int.Parse(m.Groups[1].Value);
        var take = Math.Min(50, Math.Max(0, OrderCount - offset));
        var items = Enumerable.Range(offset, take).Select(i => OrderXmlOverride ?? Order(55 + i));
        return "<prestashop><orders>" + string.Concat(items) + "</orders></prestashop>";
    }

    private static string Order(int id) => $$"""
        <order>
          <id>{{id}}</id><id_customer>5</id_customer><id_address_invoice>7</id_address_invoice><id_address_delivery>7</id_address_delivery>
          <id_currency>1</id_currency><current_state>2</current_state><date_add>2026-11-20 09:12:00</date_add><payment>Virement</payment>
          <total_paid_tax_incl>30.00</total_paid_tax_incl><total_shipping_tax_excl>5.00</total_shipping_tax_excl>
          <total_discounts_tax_excl>2.00</total_discounts_tax_excl><total_wrapping_tax_excl>0.00</total_wrapping_tax_excl>
          <associations><order_rows>
            <order_row><id>1</id><product_id>9</product_id><product_name>Café</product_name><product_reference>A1</product_reference><product_quantity>2</product_quantity><unit_price_tax_excl>10.000000</unit_price_tax_excl></order_row>
          </order_rows></associations>
        </order>
        """;

    private static HttpResponseMessage Reply(HttpStatusCode code, string xml) =>
        new(code) { Content = new StringContent(xml, Encoding.UTF8, "application/xml") };
}
