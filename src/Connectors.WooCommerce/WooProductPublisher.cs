using System.Globalization;
using System.Net;
using System.Text.Json;
using Connector.Core;
using Connector.Core.Configuration;

namespace Connectors.WooCommerce;

/// <summary>
/// Publie les produits canoniques dans WooCommerce (clé = SKU). Un produit sans variante devient un produit simple ;
/// un produit à variantes (gammes, conditionnements Sage) devient un produit variable dont chaque variante a sa référence.
/// </summary>
public sealed class WooProductPublisher(WooClient client, ArticleFlowConfig config) : IProductPublisher
{
    private readonly HashSet<string> _fields =
        new(config.SyncFields.Select(f => f.Trim().ToLowerInvariant()), StringComparer.OrdinalIgnoreCase);

    public async Task<UpsertResult> UpsertAsync(Product product, string? knownExternalId, CancellationToken ct)
    {
        var variable = product.Variants is { Count: > 0 };

        // 1) Identifiant déjà connu : mise à jour directe.
        long? id = null;
        var created = false;
        if (long.TryParse(knownExternalId, out var knownId))
        {
            try
            {
                await client.UpdateProductAsync(knownId, Build(product, creating: false), ct);
                id = knownId;
            }
            catch (WooApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Produit supprimé côté boutique : on retombe sur la recherche par SKU.
            }
        }

        // 2) Recherche par SKU (première synchronisation, ou produit déjà présent dans la boutique).
        if (id is null)
        {
            var existing = await client.FindProductBySkuAsync(product.Sku, ct);
            if (existing is not null)
            {
                await client.UpdateProductAsync(existing.Id, Build(product, creating: false), ct);
                id = existing.Id;
            }
        }

        // 3) Création.
        if (id is null)
        {
            id = (await client.CreateProductAsync(Build(product, creating: true), ct)).Id;
            created = true;
        }

        if (variable) await SyncVariationsAsync(id.Value, product, created, ct);
        return new UpsertResult(id.Value.ToString(CultureInfo.InvariantCulture), created);
    }

    /// <summary>Article qui n'est plus à publier : repassé en brouillon (jamais supprimé, l'historique des commandes y renvoie).</summary>
    public async Task<bool> UnpublishAsync(string externalId, CancellationToken ct)
    {
        if (!long.TryParse(externalId, out var id)) return false;
        try
        {
            await client.UpdateProductAsync(id, new WooProductWrite { Status = "draft" }, ct);
            return true;
        }
        catch (WooApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    private WooProductWrite Build(Product p, bool creating)
    {
        var w = new WooProductWrite();
        var variable = p.Variants is { Count: > 0 };
        var price = creating || _fields.Contains("price") ? ShopPrice(p.Price, p) : (decimal?)null;

        if (creating)
        {
            w.Sku = p.Sku;
            w.Status = config.NewProductStatus;
            // À la création, nom et prix sont toujours envoyés, quels que soient les champs synchronisés.
            w.Name = p.Name;
        }
        else if (_fields.Contains("name")) w.Name = p.Name;

        // Le type suit Sage : un article qui gagne une gamme ou un conditionnement devient variable, et inversement.
        w.Type = variable ? "variable" : "simple";
        w.TaxClass = TaxClass(p.VatRate);

        if (variable)
        {
            w.Attributes = Attributes(p.Variants!);
            // Le stock est porté par les variantes.
            w.ManageStock = false;
        }
        else
        {
            if (price is not null) w.RegularPrice = Price(price.Value);
            if (_fields.Contains("stock") || creating)
            {
                w.ManageStock = p.ManageStock;
                if (p.ManageStock) w.StockQuantity = (int)p.StockQuantity;
            }
        }

        if (_fields.Contains("weight") && p.WeightKg is not null)
            w.Weight = p.WeightKg.Value.ToString("0.###", CultureInfo.InvariantCulture);

        return w;
    }

    private static List<WooAttribute> Attributes(IReadOnlyList<ProductVariant> variants) =>
        variants.SelectMany(v => v.Options)
            .GroupBy(o => o.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new WooAttribute { Name = g.Key, Options = g.Select(o => o.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList() })
            .ToList();

    private async Task SyncVariationsAsync(long productId, Product p, bool created, CancellationToken ct)
    {
        var existing = created ? new List<WooVariation>() : await client.GetVariationsAsync(productId, ct);
        var bySku = existing.Where(v => !string.IsNullOrWhiteSpace(v.Sku))
            .GroupBy(v => v.Sku!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);

        var batch = new WooVariationBatch();
        foreach (var v in p.Variants!)
        {
            var known = bySku.TryGetValue(v.Sku, out var vid);
            var w = new WooVariationWrite
            {
                Attributes = v.Options.Select(o => new WooVariationAttribute { Name = o.Key, Option = o.Value }).ToList(),
                TaxClass = TaxClass(p.VatRate)
            };
            if (!known || _fields.Contains("price")) w.RegularPrice = Price(ShopPrice(v.Price, p));
            if (!known || _fields.Contains("stock"))
            {
                w.ManageStock = v.ManageStock;
                if (v.ManageStock) w.StockQuantity = (int)v.StockQuantity;
            }
            if (known) { w.Id = vid; batch.Update.Add(w); }
            else { w.Sku = v.Sku; batch.Create.Add(w); }
        }

        // Variantes de la boutique qui ne correspondent plus à rien dans Sage (énuméré ou conditionnement supprimé).
        var wanted = new HashSet<string>(p.Variants!.Select(v => v.Sku), StringComparer.OrdinalIgnoreCase);
        batch.Delete.AddRange(existing.Where(v => v.Sku is null || !wanted.Contains(v.Sku.Trim())).Select(v => v.Id));

        // L'API limite un lot à 100 opérations.
        var errors = new List<string>();
        foreach (var chunk in Chunks(batch))
        {
            var result = await client.BatchVariationsAsync(productId, chunk, ct);
            foreach (var item in (result.Create ?? new()).Concat(result.Update ?? new()))
                if (item.Error is { ValueKind: JsonValueKind.Object } e)
                    errors.Add($"{item.Sku ?? item.Id.ToString(CultureInfo.InvariantCulture)} : " +
                               (e.TryGetProperty("message", out var m) ? m.GetString() : e.ToString()));
        }
        if (errors.Count > 0)
            throw new RejectedException($"variantes refusées par la boutique : {string.Join(" ; ", errors.Take(3))}");
    }

    private static IEnumerable<WooVariationBatch> Chunks(WooVariationBatch all)
    {
        var current = new WooVariationBatch();
        var count = 0;
        foreach (var d in all.Delete) { current.Delete.Add(d); if (++count == 100) { yield return current; current = new(); count = 0; } }
        foreach (var u in all.Update) { current.Update.Add(u); if (++count == 100) { yield return current; current = new(); count = 0; } }
        foreach (var c in all.Create) { current.Create.Add(c); if (++count == 100) { yield return current; current = new(); count = 0; } }
        if (count > 0) yield return current;
    }

    /// <summary>Prix dans la convention de la boutique (HT ou TTC), converti avec le taux de TVA de l'article si besoin.</summary>
    private decimal ShopPrice(decimal price, Product p) =>
        ProductPricing.ForShop(price, p.PriceIncludesTax, p.VatRate, config.ShopPricesIncludeTax);

    /// <summary>Classe de taxe de la boutique pour le taux de TVA de l'article (réglage TaxClasses) ; null = inchangée.</summary>
    private string? TaxClass(decimal? rate)
    {
        if (rate is null) return null;
        var key = rate.Value.ToString("0.##", CultureInfo.InvariantCulture);
        return config.TaxClasses.TryGetValue(key, out var cls) ? cls : null;
    }

    private static string Price(decimal value) => value.ToString("0.00####", CultureInfo.InvariantCulture);
}
