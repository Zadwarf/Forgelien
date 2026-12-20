using Connector.Core;
using Connector.Core.Configuration;
using Sage.Models;

namespace Sage.Mapping;

/// <summary>F_ARTICLE (+ stock agrégé et données associées) vers Product canonique. C'est ici que la richesse de Sage est aplatie.</summary>
public static class ArticleMapper
{
    /// <summary>Nom de l'attribut des variantes de conditionnement dans la boutique.</summary>
    public const string ConditionAxis = "Conditionnement";

    /// <summary>Libellé de la variante « à l'unité » d'un article vendu aussi par conditionnement.</summary>
    public const string UnitLabel = "À l'unité";

    public static Product ToProduct(F_ARTICLE a, ArticleStock? stock, ArticleFlowConfig cfg) =>
        ToProduct(a, stock, cfg, ArticleExtras.None);

    public static Product ToProduct(F_ARTICLE a, ArticleStock? stock, ArticleFlowConfig cfg, ArticleExtras extras)
    {
        var sku = a.AR_Ref.Trim();
        var name = string.IsNullOrWhiteSpace(a.AR_Design) ? sku : a.AR_Design.Trim();
        var real = string.Equals(cfg.StockMode, "Reel", StringComparison.OrdinalIgnoreCase);

        // AR_SuiviStock = 0 : article non suivi en stock, la boutique ne doit pas gérer de quantité...
        var manageStock = a.AR_SuiviStock != 0;
        decimal quantity = 0;
        if (manageStock && stock is not null)
            quantity = real ? stock.QteSto : stock.QteSto - stock.QteRes;

        // ... sauf un article composé (nomenclature commerciale) : son stock est celui que permettent ses composants.
        if (a.AR_Nomencl == 2 && extras.ComposedStock is { } composed)
        {
            manageStock = true;
            quantity = composed;
        }
        quantity = Whole(quantity);

        decimal? weight = a.AR_PoidsNet > 0 ? Math.Round(a.AR_PoidsNet * cfg.WeightToKgFactor, 3) : null;
        var barcode = string.IsNullOrWhiteSpace(a.AR_CodeBarre) ? null : a.AR_CodeBarre.Trim();

        // Prix : celui de la catégorie tarifaire retenue s'il est défini, sinon le prix de vente de la fiche.
        var (basePrice, includesTax) = extras.CategoryPrice ?? (a.AR_PrixVen, a.AR_PrixTTC != 0);
        // Article facturé au poids : le prix Sage est un prix par unité de poids ; une pièce coûte prix × poids net.
        var price = PerPiece(a, basePrice);
        // Taxes annexes (éco-contribution...) : ajoutées par Sage à la ligne, donc comprises dans le prix affiché sur la boutique.
        decimal WithLevy(decimal p, decimal units) => AddLevy(p, units, includesTax, extras);
        var levied = WithLevy(price, 1);

        IReadOnlyList<ProductVariant>? variants = null;
        if (cfg.PublishVariants)
        {
            if (a.AR_Gamme1 != 0 && extras.Gammes is { Count: > 0 } gammes)
                variants = gammes.Where(g => !g.Sommeil).Select(g => new ProductVariant(
                    g.Reference ?? VariantSku.Gamme(sku, g.No1, g.No2),
                    Options(g),
                    WithLevy(g.Price is { } gp ? PerPiece(a, gp) : price, 1),
                    a.AR_SuiviStock != 0,
                    a.AR_SuiviStock != 0 ? Whole(real ? g.QteSto : g.QteSto - g.QteRes) : 0,
                    g.Barcode)).ToList();
            else if (a.AR_Condition != 0 && extras.Conditions is { Count: > 0 } conditions)
            {
                var list = new List<ProductVariant>
                {
                    new(VariantSku.Unit(sku), [new(ConditionAxis, UnitLabel)], levied, manageStock, quantity, barcode)
                };
                list.AddRange(conditions.Select(c => new ProductVariant(
                    c.Reference ?? VariantSku.Condition(sku, c.No),
                    [new(ConditionAxis, c.Label)],
                    WithLevy(c.Price ?? Math.Round(price * c.Quantity, 2), c.Quantity),
                    manageStock,
                    manageStock ? Whole(quantity / c.Quantity) : 0,
                    c.Barcode)));
                variants = list;
            }
        }

        return new Product(sku, name, levied, includesTax, weight, manageStock, quantity, barcode, extras.VatRate,
            variants is { Count: > 0 } ? variants : null);
    }

    private static List<KeyValuePair<string, string>> Options(GammeVariant g)
    {
        var options = new List<KeyValuePair<string, string>> { new(g.Axis1, g.Value1) };
        if (g.Axis2 is not null && g.Value2 is not null) options.Add(new(g.Axis2, g.Value2));
        return options;
    }

    private static decimal AddLevy(decimal price, decimal units, bool includesTax, ArticleExtras extras)
    {
        if (extras.Levy is not { } levy) return price;
        // Prix TTC : la taxe annexe se calcule sur le HT et supporte la TVA.
        var vat = includesTax ? 1m + (extras.VatRate ?? 0m) / 100m : 1m;
        var ht = price / vat;
        return Math.Round(price + (ht * levy.Percent / 100m + levy.PerUnit * units) * vat, 2);
    }

    private static decimal PerPiece(F_ARTICLE a, decimal price) =>
        a.AR_FactPoids != 0 && a.AR_PoidsNet > 0 ? Math.Round(price * a.AR_PoidsNet, 2) : price;

    private static decimal Whole(decimal q) => Math.Max(0, Math.Floor(q));
}
