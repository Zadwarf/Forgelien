using System.Globalization;
using System.Net;
using Connector.Core;
using Connector.Core.Configuration;

namespace Connectors.WooCommerce;

/// <summary>Publie les produits canoniques dans WooCommerce (produits simples, clé = SKU).</summary>
public sealed class WooProductPublisher(WooClient client, ArticleFlowConfig config) : IProductPublisher
{
    private readonly HashSet<string> _fields =
        new(config.SyncFields.Select(f => f.Trim().ToLowerInvariant()), StringComparer.OrdinalIgnoreCase);

    public async Task<UpsertResult> UpsertAsync(Product product, string? knownExternalId, CancellationToken ct)
    {
        // Pas de conversion HT/TTC en v1 : on refuse plutôt que de publier un prix faux.
        if (_fields.Contains("price") && product.PriceIncludesTax != config.ShopPricesIncludeTax)
            throw new RejectedException(
                $"prix {(product.PriceIncludesTax ? "TTC" : "HT")} dans Sage mais boutique configurée " +
                $"en {(config.ShopPricesIncludeTax ? "TTC" : "HT")} (ShopPricesIncludeTax)");

        // 1) Identifiant déjà connu : mise à jour directe.
        if (long.TryParse(knownExternalId, out var id))
        {
            try
            {
                await client.UpdateProductAsync(id, Build(product, creating: false), ct);
                return new UpsertResult(id.ToString(CultureInfo.InvariantCulture), false);
            }
            catch (WooApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Produit supprimé côté boutique : on retombe sur la recherche par SKU.
            }
        }

        // 2) Recherche par SKU (première synchronisation, ou produit déjà présent dans la boutique).
        var existing = await client.FindProductBySkuAsync(product.Sku, ct);
        if (existing is not null)
        {
            await client.UpdateProductAsync(existing.Id, Build(product, creating: false), ct);
            return new UpsertResult(existing.Id.ToString(CultureInfo.InvariantCulture), false);
        }

        // 3) Création.
        var created = await client.CreateProductAsync(Build(product, creating: true), ct);
        return new UpsertResult(created.Id.ToString(CultureInfo.InvariantCulture), true);
    }

    private WooProductWrite Build(Product p, bool creating)
    {
        var w = new WooProductWrite();

        if (creating)
        {
            w.Sku = p.Sku;
            w.Type = "simple";
            w.Status = config.NewProductStatus;
            // À la création, nom et prix sont toujours envoyés, quels que soient les champs synchronisés.
            w.Name = p.Name;
            w.RegularPrice = Price(p.Price);
        }
        else
        {
            if (_fields.Contains("name")) w.Name = p.Name;
            if (_fields.Contains("price")) w.RegularPrice = Price(p.Price);
        }

        if (_fields.Contains("stock") || creating)
        {
            w.ManageStock = p.ManageStock;
            if (p.ManageStock) w.StockQuantity = (int)p.StockQuantity;
        }

        if (_fields.Contains("weight") && p.WeightKg is not null)
            w.Weight = p.WeightKg.Value.ToString("0.###", CultureInfo.InvariantCulture);

        return w;
    }

    private static string Price(decimal value) => value.ToString("0.00####", CultureInfo.InvariantCulture);
}
