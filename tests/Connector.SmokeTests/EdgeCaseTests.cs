using Connector.Core;
using Connector.Core.Configuration;
using Connector.Engine;
using Connectors.WooCommerce;
using Sage.Mapping;
using Sage.Models;

/// <summary>Cas particuliers des articles Sage : gammes, conditionnements, composés, TVA, catégories tarifaires, retraits.</summary>
static class EdgeCaseTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var cfg = new ArticleFlowConfig();
        var ct = CancellationToken.None;

        // ---- Références de variantes
        check(VariantSku.TryParse("CHAAR/VAR-G4x7", out var g) && g is { ArticleRef: "CHAAR/VAR", Kind: VariantSku.Kind.Gamme, No1: 4, No2: 7 },
              "variante : référence de gamme double relue (la référence article peut contenir « / »)");
        check(VariantSku.TryParse("EM-040-C2", out var c) && c is { ArticleRef: "EM-040", Kind: VariantSku.Kind.Condition, No1: 2 },
              "variante : référence de conditionnement relue (tiret dans la référence article)");
        check(VariantSku.TryParse("EM040-U", out var u) && u.Kind == VariantSku.Kind.Unit && !VariantSku.TryParse("EM040", out _),
              "variante : « à l'unité » reconnue, référence simple ignorée");

        // ---- Conversion HT / TTC
        check(ProductPricing.ForShop(120m, true, 20m, false) == 100m && ProductPricing.ForShop(100m, false, 5.5m, true) == 105.5m,
              "prix : TTC → HT et HT → TTC avec le taux de l'article");
        var refused = false;
        try { ProductPricing.ForShop(120m, true, null, false); } catch (RejectedException) { refused = true; }
        check(refused, "prix : TTC sans taux de TVA connu refusé plutôt que publié faux");

        // ---- Gammes
        var baor = new F_ARTICLE { AR_Ref = "BAOR01", AR_Design = "Bague or", AR_PrixVen = 588m, AR_SuiviStock = 2, AR_Gamme1 = 1 };
        var gammes = new List<GammeVariant>
        {
            new(1, 0, "BAOR01EM", "21731003", false, "Pierres", "Emeraude", null, null, null, 48, 5),
            new(2, 0, "BAOR01RU", null, false, "Pierres", "Rubis", null, null, 585m, 26, 2),
            new(3, 0, null, null, true, "Pierres", "Saphir", null, null, null, 17, 11)
        };
        var pg = ArticleMapper.ToProduct(baor, null, cfg, new ArticleExtras(VatRate: 20m, Gammes: gammes));
        check(pg.Variants is { Count: 2 } && pg.Variants[0] is { Sku: "BAOR01EM", Price: 588m, StockQuantity: 43 }
              && pg.Variants[1] is { Sku: "BAOR01RU", Price: 585m, StockQuantity: 24 } && pg.Variants[0].Options[0].Key == "Pierres",
              "gamme : une variante par énuméré actif, prix de grille ou de l'article, stock par énuméré, sommeil écarté");
        var chaar = new F_ARTICLE { AR_Ref = "CHAAR/VAR", AR_PrixVen = 230m, AR_SuiviStock = 2, AR_Gamme1 = 5, AR_Gamme2 = 6 };
        var pd = ArticleMapper.ToProduct(chaar, null, cfg, new ArticleExtras(Gammes: [new(4, 7, null, null, false, "Longueur", "34 cm", "Mailles", "Classique", null, 23, 0)]));
        check(pd.Variants is [{ Sku: "CHAAR/VAR-G4x7" } v2] && v2.Options.Count == 2 && v2.Options[1].Value == "Classique",
              "gamme double : deux options, référence construite si Sage n'en donne pas");

        // ---- Conditionnements
        var em = new F_ARTICLE { AR_Ref = "EM040", AR_PrixVen = 147m, AR_SuiviStock = 2, AR_Condition = 1 };
        var pc = ArticleMapper.ToProduct(em, new ArticleStock { QteSto = 100, QteRes = 3 }, cfg, new ArticleExtras(Conditions:
        [
            new(1, "Ecrin de 4", 4, "EM040/4", null, null),
            new(2, "Ecrin de 12", 12, "EM040/12", null, 1700m)
        ]));
        check(pc.Variants is { Count: 3 } && pc.Variants[0] is { Sku: "EM040-U", Price: 147m, StockQuantity: 97 }
              && pc.Variants[1] is { Sku: "EM040/4", Price: 588m, StockQuantity: 24 } && pc.Variants[2] is { Price: 1700m, StockQuantity: 8 },
              "conditionnement : à l'unité + un écrin par conditionnement, prix × quantité ou prix de grille, stock en écrins entiers");
        var noVar = ArticleMapper.ToProduct(em, null, new ArticleFlowConfig { PublishVariants = false },
            new ArticleExtras(Conditions: [new(1, "Ecrin de 4", 4, null, null, null)]));
        check(noVar.Variants is null, "variantes désactivées : produit simple");

        // ---- Composé, TVA, catégorie tarifaire
        var kit = ArticleMapper.ToProduct(new F_ARTICLE { AR_Ref = "ENSHF", AR_PrixVen = 1000m, AR_SuiviStock = 0, AR_Nomencl = 2 }, null, cfg,
            new ArticleExtras(ComposedStock: 6.7m));
        check(kit is { ManageStock: true, StockQuantity: 6 }, "composé : stock calculé depuis les composants alors que l'article n'est pas suivi");
        var cat = ArticleMapper.ToProduct(new F_ARTICLE { AR_Ref = "EM050", AR_PrixVen = 117.6m }, null, cfg,
            new ArticleExtras(VatRate: 20m, CategoryPrice: (152.88m, true)));
        check(cat is { Price: 152.88m, PriceIncludesTax: true, VatRate: 20m }, "catégorie tarifaire : prix TTC de la catégorie retenu, avec son taux");

        // ---- Publication WooCommerce d'un produit variable
        var woo = new FakeWoo();
        using var client = new WooClient(new WooConfig { BaseUrl = "https://shop.test", ConsumerKey = "ck", ConsumerSecret = "cs" }, woo);
        var publisher = new WooProductPublisher(client, cfg);
        var r = await publisher.UpsertAsync(pc with { VatRate = 20m }, null, ct);
        var create = woo.Requests.First(q => q.Method == "POST" && q.Path.EndsWith("/products"));
        var batch = woo.Requests.FirstOrDefault(q => q.Method == "POST" && q.Path.Contains("/variations/batch"));
        check(r.Created && create.Body.Contains("\"type\":\"variable\"") && create.Body.Contains("\"Conditionnement\"") && create.Body.Contains("\"tax_class\":\"\"")
              && !create.Body.Contains("regular_price"),
              "woo : produit variable créé avec l'attribut Conditionnement, sans prix au niveau parent");
        check(batch is not null && batch.Body.Contains("\"sku\":\"EM040/4\"") && batch.Body.Contains("\"regular_price\":\"588.00\"") && batch.Body.Contains("\"stock_quantity\":24"),
              "woo : variantes créées en lot (référence, prix, stock)");

        woo.Reset();
        woo.VariationsJson = "[{\"id\":7,\"sku\":\"EM040/4\"},{\"id\":8,\"sku\":\"ANCIEN\"}]";
        await publisher.UpsertAsync(pc, "101", ct);
        var batch2 = woo.Requests.First(q => q.Method == "POST" && q.Path.Contains("/variations/batch"));
        check(batch2.Body.Contains("\"update\":[{\"id\":7") && batch2.Body.Contains("\"delete\":[8]"),
              "woo : variante existante mise à jour par son id, variante disparue de Sage supprimée");

        // ---- Retrait des articles qui ne sont plus à publier
        var map = new MemoryMap();
        var journal = new ListJournal();
        var src = new FixedProducts(Enumerable.Range(1, 8).Select(i => new Product($"P{i}", $"P{i}", 1m, false, null, false, 0, null)).ToArray());
        var flow = new ProductSyncFlow(src, publisher, map, journal, "woo", unpublishRemoved: true);
        await flow.RunAsync(false, false, ct);
        src.Products = src.Products.Where(p => p.Sku != "P3").ToArray();
        woo.Reset();
        var rr = await flow.RunAsync(false, false, ct);
        check(woo.Requests.Any(q => q.Method == "PUT" && q.Body.Contains("\"status\":\"draft\"")) && (await map.GetBySageIdAsync("woo", "product", "P3", ct))?.Hash == ProductSyncFlow.RemovedHash,
              "retrait : article plus publié repassé en brouillon, marqué retiré");
        woo.Reset();
        src.Products = src.Products.Take(1).ToArray();
        await flow.RunAsync(false, false, ct);
        check(!woo.Requests.Any(q => q.Body.Contains("draft")) && journal.Entries.Any(e => e.Level == JournalLevel.Warning && e.Message.Contains("trop")),
              "retrait : garde-fou, rien retiré si une grande partie du catalogue disparaît d'un coup");
    }
}

static class LevyTests
{
    public static void Run(Action<bool, string> check)
    {
        var cfg = new ArticleFlowConfig();
        // SVMATETAN : 7040 HT + éco-contribution 0,4181 €/unité (taxe 2 à la quantité).
        var p = ArticleMapper.ToProduct(new F_ARTICLE { AR_Ref = "SVMATETAN", AR_PrixVen = 7040m }, null, cfg,
            new ArticleExtras(VatRate: 20m, Levy: new ArticleLevy(0m, 0.4181m)));
        check(p.Price == 7040.42m, "taxe annexe : éco-contribution comprise dans le prix publié (7040 + 0,4181)");
        var levy = new ArticleLevy(0.7m, 0m);
        check(Math.Round(levy.Remove(100.70m), 2) == 100m && levy.On(100m) == 0.7m, "taxe annexe au taux : retirée du prix web à l'import (100,70 → 100)");
        var cond = ArticleMapper.ToProduct(new F_ARTICLE { AR_Ref = "E", AR_PrixVen = 10m, AR_SuiviStock = 2, AR_Condition = 1 }, null, cfg,
            new ArticleExtras(Levy: new ArticleLevy(0m, 0.5m), Conditions: [new(1, "Lot de 4", 4, null, null, null)]));
        check(cond.Variants![1].Price == 42m, "taxe annexe à l'unité : comptée pour chaque pièce d'un conditionnement (4 × 10 + 4 × 0,5)");
    }
}
