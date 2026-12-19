using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Connector.Core;
using Connector.Core.Configuration;
using Connector.Engine;
using Connectors.Shopify;

// Tests du plugin Shopify et de la configuration par plugins : faux serveur GraphQL, aucun accès réseau.
static class ShopifyTests
{
    public static async Task RunAsync(Action<bool, string> check, IJournal journal)
    {
        var ct = CancellationToken.None;
        var cfg = new ShopifyConfig { ShopDomain = "demo.myshopify.com", AccessToken = "shpat_test" };
        var artCfg = new ArticleFlowConfig();
        var delays = new List<TimeSpan>();
        Task NoDelay(TimeSpan t, CancellationToken _) { delays.Add(t); return Task.CompletedTask; }

        // ------------------------------------------------------------ produits : création
        var fake = new FakeShopify();
        using var client = new ShopifyClient(cfg, fake, NoDelay);
        var products = new ShopifyProductPublisher(client, artCfg, "");
        var product = new Product("A1", "Café", 10m, false, 0.25m, true, 10.9m, "3760000000001");

        var created = await products.UpsertAsync(product, null, ct);
        var ops = fake.Operations;
        check(created.Created && created.ExternalId == "gid://shopify/Product/1", "shopify produit : création, identifiant = gid du produit");
        check(ops.SequenceEqual(new[] { "productVariants", "productCreate", "productVariantsBulkUpdate", "locations", "inventoryActivate", "inventorySetQuantities" }),
              "shopify produit : séquence recherche SKU, création, variante, emplacement, activation, stock (obtenu : " + string.Join(",", ops) + ")");
        var create = fake.Last("productCreate");
        check(create.Variables["product"]!["title"]!.GetValue<string>() == "Café" && create.Variables["product"]!["status"]!.GetValue<string>() == "DRAFT",
              "shopify produit : créé en DRAFT par défaut");
        var bulk = fake.Last("productVariantsBulkUpdate").Variables["variants"]![0]!;
        check(bulk["price"]!.GetValue<string>() == "10.00" && bulk["inventoryItem"]!["sku"]!.GetValue<string>() == "A1"
              && bulk["inventoryItem"]!["tracked"]!.GetValue<bool>() && bulk["barcode"]!.GetValue<string>() == "3760000000001"
              && bulk["inventoryItem"]!["measurement"]!["weight"]!["unit"]!.GetValue<string>() == "KILOGRAMS",
              "shopify produit : prix, SKU, suivi du stock, code-barres, poids en kg");
        var set = fake.Last("inventorySetQuantities");
        var q = set.Variables["input"]!["quantities"]![0]!.AsObject();
        check(set.Query.Contains("@idempotent(key: $key)") && !string.IsNullOrEmpty(set.Variables["key"]?.GetValue<string>())
              && q.ContainsKey("changeFromQuantity") && q["changeFromQuantity"] is null && q["quantity"]!.GetValue<int>() == 10
              && q["locationId"]!.GetValue<string>() == "gid://shopify/Location/77",
              "shopify stock : @idempotent, changeFromQuantity null, quantité entière 10, emplacement unique détecté");
        check(fake.Headers.All(h => h == "shpat_test"), "shopify : jeton envoyé dans X-Shopify-Access-Token");

        // ------------------------------------------------------------ produits : mise à jour d'un SKU existant
        fake.Reset();
        fake.ExistingSku = "A1";
        var updated = await products.UpsertAsync(product, "gid://shopify/Product/9", ct);
        check(!updated.Created && updated.ExternalId == "gid://shopify/Product/9"
              && !fake.Operations.Contains("productCreate")
              && fake.Operations.Contains("productUpdate") && fake.Operations.Contains("inventorySetQuantities"),
              "shopify produit : SKU existant = mise à jour (nom, variante, stock), pas de doublon");

        // Seuls les champs synchronisés sont écrits
        fake.Reset();
        fake.ExistingSku = "A1";
        var onlyStock = new ShopifyProductPublisher(client, new ArticleFlowConfig { SyncFields = new() { "stock" } }, "");
        await onlyStock.UpsertAsync(product, null, ct);
        check(!fake.Operations.Contains("productUpdate") && fake.Last("productVariantsBulkUpdate").Variables["variants"]![0]!["price"] is null,
              "shopify produit : SyncFields respecté (ni nom ni prix)");

        // Prix TTC/HT incohérent : refusé
        var rejected = false;
        try { await products.UpsertAsync(product with { PriceIncludesTax = true }, null, ct); }
        catch (RejectedException) { rejected = true; }
        check(rejected, "shopify produit : prix TTC Sage vs boutique HT refusé");

        // Plusieurs variantes avec le même SKU : refusé
        fake.Reset();
        fake.ExistingSku = "A1";
        fake.DuplicateSku = true;
        rejected = false;
        try { await products.UpsertAsync(product, null, ct); }
        catch (RejectedException ex) when (ex.Message.Contains("plusieurs")) { rejected = true; }
        check(rejected, "shopify produit : SKU en double dans la boutique refusé");
        fake.DuplicateSku = false;

        // Échec après création : le produit à moitié créé est supprimé
        fake.Reset();
        fake.UserErrorFor["productVariantsBulkUpdate"] = "Price must be positive";
        var failed = false;
        try { await products.UpsertAsync(product, null, ct); }
        catch (ShopifyUserErrorException ex) when (ex.Message.Contains("Price must be positive")) { failed = true; }
        check(failed && fake.Operations.Contains("productDelete"), "shopify produit : échec après création = produit à moitié créé supprimé");
        fake.UserErrorFor.Clear();

        // Article rattaché pas encore à l'emplacement (mise à jour) : activation puis nouvel essai
        fake.Reset();
        fake.ExistingSku = "A1";
        fake.UserErrorOnce["inventorySetQuantities"] = "The inventory item is not stocked at the location";
        await products.UpsertAsync(product, null, ct);
        check(fake.Operations.Count(o => o == "inventorySetQuantities") == 2 && fake.Operations.Contains("inventoryActivate"),
              "shopify stock : article non rattaché à l'emplacement = activation puis nouvel essai");

        // Plusieurs emplacements sans LocationId : erreur explicite ; avec LocationId : utilisé tel quel
        fake.Reset();
        fake.Locations = 2;
        var noLoc = new ShopifyProductPublisher(client, artCfg, "");
        var msg = "";
        try { await noLoc.UpsertAsync(product with { Sku = "B2" }, null, ct); } catch (InvalidOperationException ex) { msg = ex.Message; }
        check(msg.Contains("LocationId"), "shopify stock : plusieurs emplacements sans LocationId = erreur explicite");
        fake.Reset();
        await new ShopifyProductPublisher(client, artCfg, "5").UpsertAsync(product with { Sku = "B3" }, null, ct);
        check(fake.Last("inventorySetQuantities").Variables["input"]!["quantities"]![0]!["locationId"]!.GetValue<string>() == "gid://shopify/Location/5",
              "shopify stock : LocationId numérique converti en gid");
        fake.Locations = 1;

        // ------------------------------------------------------------ limitation de débit
        fake.Reset();
        delays.Clear();
        fake.Throttle429 = 2;
        await new ShopifyProductPublisher(client, artCfg, "5").UpsertAsync(product with { Sku = "T1" }, null, ct);
        check(delays.Count >= 2 && fake.Operations.Contains("productCreate"), "shopify débit : 429 rejoué avec attente, la création aboutit");

        fake.Reset();
        delays.Clear();
        fake.ThrottledGraphQl = 1;
        await new ShopifyProductPublisher(client, artCfg, "5").UpsertAsync(product with { Sku = "T2" }, null, ct);
        check(delays.Count >= 1 && fake.Operations.Contains("productCreate"), "shopify débit : erreur THROTTLED rejouée");

        // Une mutation non idempotente n'est PAS rejouée après une erreur 500 (elle a pu être appliquée)
        fake.Reset();
        fake.ServerErrorFor = "productCreate";
        var serverErr = false;
        try { await products.UpsertAsync(product with { Sku = "T3" }, null, ct); } catch (ShopifyApiException ex) when (ex.StatusCode == HttpStatusCode.InternalServerError) { serverErr = true; }
        check(serverErr && fake.Operations.Count(o => o == "productCreate") == 1, "shopify débit : mutation non idempotente non rejouée après 500");
        fake.ServerErrorFor = null;

        // ... alors que l'écriture de stock (@idempotent) l'est, avec la MÊME clé
        fake.Reset();
        fake.ExistingSku = "A1";
        fake.ServerErrorOnce["inventorySetQuantities"] = true;
        await products.UpsertAsync(product, null, ct);
        var sets = fake.All("inventorySetQuantities");
        check(sets.Count == 2 && sets[0].Variables["key"]!.GetValue<string>() == sets[1].Variables["key"]!.GetValue<string>(),
              "shopify stock : échec 500 rejoué avec la même clé d'idempotence");

        // ------------------------------------------------------------ jeton « client credentials »
        var fake2 = new FakeShopify();
        var ccCfg = new ShopifyConfig { ShopDomain = "demo.myshopify.com", ClientId = "id", ClientSecret = "secret" };
        using (var ccClient = new ShopifyClient(ccCfg, fake2, NoDelay))
        {
            await ccClient.QueryAsync("{ locations(first: 10) { nodes { id name isActive } } }", null, ct);
            await ccClient.QueryAsync("{ locations(first: 10) { nodes { id name isActive } } }", null, ct);
            check(fake2.TokenRequests == 1 && fake2.Headers.All(h => h == "tok-1") && fake2.LastTokenBody.Contains("grant_type=client_credentials"),
                  "shopify auth : jeton client credentials obtenu une fois et réutilisé");

            fake2.Reject401Once = true;
            await ccClient.QueryAsync("{ locations(first: 10) { nodes { id name isActive } } }", null, ct);
            check(fake2.TokenRequests == 2 && fake2.Headers.Last() == "tok-2", "shopify auth : 401 = jeton renouvelé puis requête rejouée");
        }

        // ------------------------------------------------------------ clients
        fake.Reset();
        var customers = new ShopifyCustomerPublisher(client, "sage");
        var addr = new Address("Jean", "Dupont", "ACME", "1 rue A", null, "75001", "Paris", "FR", "0102030405", "jean@x.fr");
        var cust = new Customer("C1", "jean@x.fr", "Jean", "Dupont", "ACME", null, addr, addr with { Line1 = "2 rue B" });
        var cr = await customers.UpsertAsync(cust, null, ct);
        var cs = fake.Last("customerSet").Variables;
        check(cr.Created && cr.ExternalId == "gid://shopify/Customer/5"
              && cs["identifier"]!["email"]!.GetValue<string>() == "jean@x.fr"
              && cs["input"]!["addresses"]!.AsArray().Count == 2
              && cs["input"]!["addresses"]![0]!["countryCode"]!.GetValue<string>() == "FR"
              && cs["input"]!["metafields"]![0]!["value"]!.GetValue<string>() == "C1",
              "shopify client : customerSet par e-mail, adresses, numéro Sage en métachamp");

        fake.Reset();
        fake.UserErrorOnce["customerSet"] = "Customer does not exist";
        var cr2 = await customers.UpsertAsync(cust, "gid://shopify/Customer/404", ct);
        var csAll = fake.All("customerSet");
        check(csAll.Count == 2 && csAll[0].Variables["identifier"]!["id"] is not null && csAll[1].Variables["identifier"]!["email"] is not null && !cr2.Created,
              "shopify client : identifiant disparu = repli sur l'e-mail");

        // ------------------------------------------------------------ commandes : lecture et conversion
        fake.Reset();
        fake.OrderPages.Add(("page1", true, new[]
        {
            FakeShopify.OrderNode("gid://shopify/Order/1", "#1001", taxesIncluded: true, lineGross: "24.00", lineTax: "4.00", qty: 2, shipGross: "6.00", shipTax: "1.00", total: "30.00"),
            FakeShopify.OrderNode("gid://shopify/Order/2", "#1002", tags: new[] { "sage-imported" }),
            FakeShopify.OrderNode("gid://shopify/Order/3", "#1003", cancelled: true),
        }));
        fake.OrderPages.Add(("page2", false, new[]
        {
            FakeShopify.OrderNode("gid://shopify/Order/4", "#1004", taxesIncluded: false, lineGross: "20.00", lineTax: "3.60", discount: "2.00", qty: 2, shipGross: "5.00", shipTax: "1.00", total: "27.20"),
        }));
        var orderSource = new ShopifyOrderSource(client, cfg);
        var pending = await orderSource.GetPendingOrdersAsync(10, ct);
        var ordersQuery = fake.All("orders").First().Variables["q"]!.GetValue<string>();
        check(ordersQuery == "financial_status:paid tag_not:sage-imported", "shopify commandes : filtre = ImportQuery + exclusion de l'étiquette d'import");
        check(fake.All("orders").Count == 2, "shopify commandes : pagination par curseur");
        check(pending.Select(o => o.Number).SequenceEqual(new[] { "1001", "1004" }), "shopify commandes : numéro sans « # », étiquetée et annulée écartées");
        var o1 = pending[0];
        check(o1.Lines[0].Sku == "A1" && o1.Lines[0].Quantity == 2 && o1.Lines[0].UnitPriceExclTax == 10m
              && o1.ShippingExclTax == 5m && o1.TotalInclTax == 30m && o1.CustomerEmail == "jean@x.fr"
              && o1.Billing.CountryIso2 == "FR" && o1.ExternalId == "gid://shopify/Order/1",
              "shopify commandes : prix TTC converti en HT (24 - 4 de TVA = 20 / 2 = 10), port HT 5");
        var o4 = pending[1];
        check(o4.Lines[0].UnitPriceExclTax == 9m && o4.ShippingExclTax == 5m,
              "shopify commandes : prix HT avec remise répartie (20 - 2 = 18 / 2 = 9)");

        var limited = await orderSource.GetPendingOrdersAsync(1, ct);
        check(limited.Count == 1, "shopify commandes : respecte le maximum demandé");

        // ------------------------------------------------------------ commandes : marquage
        fake.Reset();
        await orderSource.MarkImportedAsync(o1, "BC042", null, ct);
        var tagVars = fake.Last("tagsAdd").Variables;
        var metaVars = fake.Last("orderUpdate").Variables["input"]!;
        check(tagVars["id"]!.GetValue<string>() == "gid://shopify/Order/1" && tagVars["tags"]!.AsArray().Count == 1 && tagVars["tags"]![0]!.GetValue<string>() == "sage-imported"
              && metaVars["metafields"]![0]!["value"]!.GetValue<string>() == "BC042",
              "shopify commandes : étiquette d'import + numéro de pièce en métachamp");
        fake.Reset();
        await orderSource.MarkImportedAsync(o1, "BC042", "total Sage différent", ct);
        check(fake.Last("tagsAdd").Variables["tags"]!.AsArray().Count == 2, "shopify commandes : écart de total = étiquette supplémentaire");

        // Accès refusé aux données clients : message explicite
        fake.Reset();
        fake.GraphQlErrorFor["orders"] = "This app is not approved to access the Order object with protected customer data";
        var denied = "";
        try { await orderSource.GetPendingOrdersAsync(5, ct); } catch (ShopifyApiException ex) { denied = ex.Message; }
        check(denied.Contains("protected customer data") && denied.Contains("Dev Dashboard"), "shopify commandes : refus « protected customer data » expliqué");
        fake.GraphQlErrorFor.Clear();

        // ------------------------------------------------------------ flux complet commandes Shopify -> référentiel
        fake.Reset();
        fake.OrderPages.Add(("p", false, new[]
        {
            FakeShopify.OrderNode("gid://shopify/Order/1", "#1001", taxesIncluded: true, lineGross: "24.00", lineTax: "4.00", qty: 2, shipGross: "6.00", shipTax: "1.00", total: "30.00"),
        }));
        var sage = new FakeSage();
        var oCfg = new OrderFlowConfig { ClientMode = "Unique", WebCustomerNumber = "WEB", ShippingArticleRef = "PORT", DocumentRefPrefix = "SH" };
        var flow = new OrderImportFlow(orderSource, sage, sage, new MemoryMap(), journal, oCfg, "shopify");
        var report = await flow.RunAsync(false, ct);
        check(report.Created == 1 && sage.Created[0].DocumentReference == "SH1001" && fake.Operations.Contains("tagsAdd"),
              "shopify flux : commande importée, DO_Ref = préfixe + numéro, commande étiquetée");

        // ------------------------------------------------------------ fabrique et configuration par plugins
        var settings = JsonDocument.Parse("""{ "ShopDomain": "demo.myshopify.com", "AccessToken": "env:SHOPIFY_TEST_TOKEN", "LocationId": "5" }""").RootElement;
        Environment.SetEnvironmentVariable("SHOPIFY_TEST_TOKEN", "from-env");
        var ctx = new AdapterContext("SOC", settings, artCfg, new CustomerFlowConfig(), new OrderFlowConfig(), false);
        check(ctx.Bind<ShopifyConfig>() is { AccessToken: "from-env", ApiVersion: "2026-10", ImportedTag: "sage-imported" }, "config : Settings liés au type du plugin, env: résolu, valeurs par défaut");

        using (var adapter = new ShopifyChannelFactory().Create(ctx))
            check(adapter.Products is not null && adapter.Customers is not null && adapter.Orders is not null, "shopify fabrique : les trois ports sont fournis");

        check(Throws(() => new ShopifyChannelFactory().Create(Ctx("""{ "ShopDomain": "boutique.fr", "AccessToken": "x" }"""))), "shopify fabrique : domaine non myshopify refusé");
        check(Throws(() => new ShopifyChannelFactory().Create(Ctx("""{ "ShopDomain": "d.myshopify.com" }"""))), "shopify fabrique : aucune authentification refusé");
        check(Throws(() => new ShopifyChannelFactory().Create(Ctx("""{ "ShopDomain": "d.myshopify.com", "AccessToken": "x", "ClientId": "i", "ClientSecret": "s" }"""))), "shopify fabrique : deux modes d'authentification refusé");
        check(Throws(() => new ShopifyChannelFactory().Create(Ctx("""{ "ShopDomain": "d.myshopify.com", "AccessToken": "x", "ApiVersion": "latest" }"""))), "shopify fabrique : version d'API invalide refusée");

        var good = new ConnectorConfig { Companies = { new CompanyConfig { Name = "S", Referential = new PluginConfig { Type = "sage100c" }, Shop = new PluginConfig { Type = "shopify" }, Orders = { WebCustomerNumber = "WEB" } } } };
        check(good.Validate().Count == 0, "config : société avec Referential.Type et Shop.Type valide");
        good.Companies[0].Shop = new PluginConfig();
        check(good.Validate().Any(e => e.Contains("Shop.Type")), "config : Shop.Type manquant signalé");

        // L'exemple livré doit rester chargeable (commentaires compris) et décrire les deux boutiques.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "Connector.Host", "Config.example.json"))) dir = dir.Parent;
        if (dir is null) check(false, "config : Config.example.json introuvable");
        else
        {
            var example = ConnectorConfig.Load(Path.Combine(dir.FullName, "src", "Connector.Host", "Config.example.json"));
            check(example.Companies.Count == 3 && example.Companies[0].Shop.Type == "woocommerce" && example.Companies[1].Shop.Type == "shopify" && example.Companies[2].Shop.Type == "prestashop"
                  && example.Companies[1].Shop.Settings.GetProperty("ApiVersion").GetString() == "2026-10",
                  "config : Config.example.json chargeable (Woo + Shopify + PrestaShop)");
        }

        static AdapterContext Ctx(string json) =>
            new("SOC", JsonDocument.Parse(json).RootElement, new ArticleFlowConfig(), new CustomerFlowConfig(), new OrderFlowConfig(), false);

        static bool Throws(Action a)
        {
            try { a(); return false; } catch (InvalidDataException) { return true; }
        }
    }
}

sealed record Call(string Operation, string Query, JsonObject Variables);

/// <summary>Faux serveur Shopify : reconnaît l'opération GraphQL dans le texte de la requête et répond avec des données plausibles.</summary>
sealed class FakeShopify : HttpMessageHandler
{
    private static readonly string[] KnownOperations =
    {
        "productVariantsBulkUpdate", "productVariants", "productCreate", "productUpdate", "productDelete",
        "inventorySetQuantities", "inventoryActivate", "locations", "customerSet", "orders", "tagsAdd", "orderUpdate"
    };

    private readonly List<Call> _calls = new();
    private int _productSeq = 1;

    public List<string> Headers { get; } = new();
    public int TokenRequests { get; private set; }
    public string LastTokenBody { get; private set; } = "";
    public bool Reject401Once { get; set; }

    public string? ExistingSku { get; set; }
    public bool DuplicateSku { get; set; }
    public int Locations { get; set; } = 1;
    public int Throttle429 { get; set; }
    public int ThrottledGraphQl { get; set; }
    public string? ServerErrorFor { get; set; }
    public Dictionary<string, bool> ServerErrorOnce { get; } = new();
    public Dictionary<string, string> UserErrorFor { get; } = new();
    public Dictionary<string, string> UserErrorOnce { get; } = new();
    public Dictionary<string, string> GraphQlErrorFor { get; } = new();
    public List<(string Cursor, bool HasNext, string[] Nodes)> OrderPages { get; } = new();

    public IReadOnlyList<string> Operations => _calls.Select(c => c.Operation).ToList();
    public Call Last(string op) => _calls.Last(c => c.Operation == op);
    public List<Call> All(string op) => _calls.Where(c => c.Operation == op).ToList();

    public void Reset()
    {
        _calls.Clear();
        Headers.Clear();
        ExistingSku = null;
        DuplicateSku = false;
        Throttle429 = ThrottledGraphQl = 0;
        ServerErrorFor = null;
        ServerErrorOnce.Clear();
        UserErrorFor.Clear();
        UserErrorOnce.Clear();
        GraphQlErrorFor.Clear();
        OrderPages.Clear();
        _productSeq = 1;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        var path = request.RequestUri!.AbsolutePath;

        if (path.EndsWith("/admin/oauth/access_token"))
        {
            TokenRequests++;
            LastTokenBody = body;
            return Reply(HttpStatusCode.OK, $"{{\"access_token\":\"tok-{TokenRequests}\",\"scope\":\"read_products\",\"expires_in\":86399}}");
        }

        if (!path.EndsWith("/graphql.json")) return Reply(HttpStatusCode.NotFound, "{}");

        Headers.Add(request.Headers.GetValues("X-Shopify-Access-Token").Single());
        if (Reject401Once) { Reject401Once = false; return Reply(HttpStatusCode.Unauthorized, "{\"errors\":\"Invalid API key or access token\"}"); }

        var payload = JsonNode.Parse(body)!;
        var query = payload["query"]!.GetValue<string>();
        var variables = payload["variables"]?.AsObject() ?? new JsonObject();
        var op = KnownOperations.First(o => query.Contains(o + "(") || query.Contains(o + " ("));

        if (Throttle429 > 0) { Throttle429--; return Reply(HttpStatusCode.TooManyRequests, "{}"); }
        _calls.Add(new Call(op, query, variables));

        if (ThrottledGraphQl > 0) { ThrottledGraphQl--; return Reply(HttpStatusCode.OK, "{\"errors\":[{\"message\":\"Throttled\",\"extensions\":{\"code\":\"THROTTLED\"}}]}"); }
        if (ServerErrorFor == op) return Reply(HttpStatusCode.InternalServerError, "{\"errors\":\"boom\"}");
        if (ServerErrorOnce.Remove(op)) return Reply(HttpStatusCode.BadGateway, "{}");
        if (GraphQlErrorFor.TryGetValue(op, out var gqlError)) return Reply(HttpStatusCode.OK, new JsonObject { ["errors"] = new JsonArray(new JsonObject { ["message"] = gqlError }) }.ToJsonString());

        string? userError = UserErrorFor.GetValueOrDefault(op);
        if (userError is null && UserErrorOnce.Remove(op, out var once)) userError = once;
        if (userError is not null)
            return Reply(HttpStatusCode.OK, new JsonObject { ["data"] = new JsonObject { [op] = new JsonObject {
                ["userErrors"] = new JsonArray(new JsonObject { ["field"] = new JsonArray("input"), ["message"] = userError }) } } }.ToJsonString());

        return Reply(HttpStatusCode.OK, Data(op, variables));
    }

    private string Data(string op, JsonObject variables)
    {
        switch (op)
        {
            case "productVariants":
                var sku = variables["q"]!.GetValue<string>();
                var nodes = new JsonArray();
                if (ExistingSku is not null && sku.Contains(ExistingSku))
                {
                    nodes.Add(VariantNode(ExistingSku, "gid://shopify/Product/9"));
                    if (DuplicateSku) nodes.Add(VariantNode(ExistingSku, "gid://shopify/Product/10"));
                }
                return Wrap("{\"productVariants\":{\"nodes\":" + nodes.ToJsonString() + "}}");
            case "productCreate":
                var id = _productSeq++;
                return Wrap($"{{\"productCreate\":{{\"product\":{{\"id\":\"gid://shopify/Product/{id}\",\"variants\":{{\"nodes\":[{{\"id\":\"gid://shopify/ProductVariant/{id}\",\"inventoryItem\":{{\"id\":\"gid://shopify/InventoryItem/{id}\"}}}}]}}}},\"userErrors\":[]}}}}");
            case "locations":
                var locs = string.Join(",", Enumerable.Range(0, Locations).Select(i => $"{{\"id\":\"gid://shopify/Location/{77 + i}\",\"name\":\"Dépôt {i}\",\"isActive\":true}}"));
                return Wrap("{\"locations\":{\"nodes\":[" + locs + "]}}");
            case "customerSet":
                return Wrap("{\"customerSet\":{\"customer\":{\"id\":\"gid://shopify/Customer/5\"},\"userErrors\":[]}}");
            case "orders":
                var after = variables["after"]?.GetValue<string>();
                var index = after is null ? 0 : OrderPages.FindIndex(p => p.Cursor == after) + 1;
                if (index >= OrderPages.Count) index = OrderPages.Count - 1;
                var page = OrderPages[index];
                var next = index + 1 < OrderPages.Count ? OrderPages[index + 1].Cursor : "end";
                return Wrap("{\"orders\":{\"pageInfo\":{\"hasNextPage\":" + (page.HasNext ? "true" : "false") + ",\"endCursor\":\"" + (page.HasNext ? OrderPages[index].Cursor : next) + "\"},\"nodes\":[" + string.Join(",", page.Nodes) + "]}}");
            default:
                return Wrap($"{{\"{op}\":{{\"userErrors\":[]}}}}");
        }
    }

    private static JsonNode VariantNode(string sku, string productId) =>
        new JsonObject
        {
            ["id"] = "gid://shopify/ProductVariant/9",
            ["sku"] = sku,
            ["product"] = new JsonObject { ["id"] = productId },
            ["inventoryItem"] = new JsonObject { ["id"] = "gid://shopify/InventoryItem/9" }
        };

    private static string Wrap(string data) => "{\"data\":" + data + "}";

    private static HttpResponseMessage Reply(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static string OrderNode(string id, string name, bool taxesIncluded = false, string lineGross = "20.00", string lineTax = "0.00",
        string discount = "0.00", int qty = 1, string shipGross = "0.00", string shipTax = "0.00", string total = "20.00",
        string[]? tags = null, bool cancelled = false) => $$"""
        {
          "id": "{{id}}", "name": "{{name}}", "createdAt": "2026-11-20T09:12:00Z",
          "cancelledAt": {{(cancelled ? "\"2026-11-20T10:00:00Z\"" : "null")}},
          "currencyCode": "EUR", "email": "jean@x.fr", "note": null, "taxesIncluded": {{(taxesIncluded ? "true" : "false")}},
          "tags": [{{string.Join(",", (tags ?? Array.Empty<string>()).Select(t => "\"" + t + "\""))}}],
          "paymentGatewayNames": ["bogus"],
          "customer": { "id": "gid://shopify/Customer/5", "email": "jean@x.fr" },
          "totalPriceSet": { "shopMoney": { "amount": "{{total}}" } },
          "billingAddress": { "firstName": "Jean", "lastName": "Dupont", "company": null, "address1": "1 rue A", "address2": null, "zip": "75001", "city": "Paris", "countryCodeV2": "FR", "phone": null },
          "shippingAddress": null,
          "lineItems": { "nodes": [ {
            "sku": "A1", "name": "Café", "quantity": {{qty}},
            "originalTotalSet": { "shopMoney": { "amount": "{{lineGross}}" } },
            "discountAllocations": [ { "allocatedAmountSet": { "shopMoney": { "amount": "{{discount}}" } } } ],
            "taxLines": [ { "priceSet": { "shopMoney": { "amount": "{{lineTax}}" } } } ]
          } ] },
          "shippingLines": { "nodes": [ {
            "discountedPriceSet": { "shopMoney": { "amount": "{{shipGross}}" } },
            "taxLines": [ { "priceSet": { "shopMoney": { "amount": "{{shipTax}}" } } } ]
          } ] }
        }
        """;
}
