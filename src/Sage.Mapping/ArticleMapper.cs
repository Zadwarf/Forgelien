using Connector.Core;
using Connector.Core.Configuration;
using Sage.Models;

namespace Sage.Mapping;

/// <summary>F_ARTICLE (+ stock agrégé) vers Product canonique. C'est ici que la richesse de Sage est aplatie.</summary>
public static class ArticleMapper
{
    public static Product ToProduct(F_ARTICLE a, ArticleStock? stock, ArticleFlowConfig cfg)
    {
        var sku = a.AR_Ref.Trim();
        var name = string.IsNullOrWhiteSpace(a.AR_Design) ? sku : a.AR_Design.Trim();

        // AR_SuiviStock = 0 : article non suivi en stock, la boutique ne doit pas gérer de quantité.
        var manageStock = a.AR_SuiviStock != 0;

        decimal quantity = 0;
        if (manageStock && stock is not null)
        {
            quantity = string.Equals(cfg.StockMode, "Reel", StringComparison.OrdinalIgnoreCase)
                ? stock.QteSto
                : stock.QteSto - stock.QteRes;
        }
        quantity = Math.Max(0, Math.Floor(quantity));

        decimal? weight = a.AR_PoidsNet > 0 ? Math.Round(a.AR_PoidsNet * cfg.WeightToKgFactor, 3) : null;

        var barcode = string.IsNullOrWhiteSpace(a.AR_CodeBarre) ? null : a.AR_CodeBarre.Trim();

        // Article facturé au poids : AR_PrixVen est un prix par unité de poids ; une pièce coûte prix × poids net.
        var price = a.AR_FactPoids != 0 && a.AR_PoidsNet > 0 ? Math.Round(a.AR_PrixVen * a.AR_PoidsNet, 2) : a.AR_PrixVen;

        return new Product(sku, name, price, a.AR_PrixTTC != 0, weight, manageStock, quantity, barcode);
    }
}
