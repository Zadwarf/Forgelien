using System.Globalization;
using System.Text.Json.Nodes;
using Connector.Core;
using Connector.Core.Configuration;

namespace Connectors.Shopify;

/// <summary>
/// Publie les produits canoniques dans Shopify (produit à une seule variante, clé = SKU de la variante).
/// Création : productCreate puis productVariantsBulkUpdate (prix, SKU, poids, suivi du stock) ; stock : inventorySetQuantities.
/// </summary>
public sealed class ShopifyProductPublisher(ShopifyClient client, ArticleFlowConfig config, string locationSetting) : IProductPublisher
{
    private readonly HashSet<string> _fields =
        new(config.SyncFields.Select(f => f.Trim().ToLowerInvariant()), StringComparer.OrdinalIgnoreCase);

    private string? _locationId;

    public async Task<UpsertResult> UpsertAsync(Product product, string? knownExternalId, CancellationToken ct)
    {
        if (product.Variants is { Count: > 0 })
            throw new RejectedException("article à gammes ou à conditionnements : les variantes ne sont pas encore publiées vers Shopify");

        // Prix dans la convention de la boutique (HT ou TTC), converti avec le taux de TVA de l'article si besoin.
        if (_fields.Contains("price") || knownExternalId is null)
            product = product with { Price = ProductPricing.ForShop(product.Price, product.PriceIncludesTax, product.VatRate, config.ShopPricesIncludeTax), PriceIncludesTax = config.ShopPricesIncludeTax };

        // 1) Retrouver la variante : par identifiant connu (identifiant de produit), sinon par SKU.
        var existing = await FindVariantBySkuAsync(product.Sku, ct);

        if (existing is null)
        {
            if (!string.IsNullOrEmpty(knownExternalId))
            {
                // Le produit connu n'a plus de variante portant ce SKU : modification manuelle ou suppression côté boutique.
                var known = await TryGetProductVariantAsync(knownExternalId, ct);
                if (known is not null) existing = known;
            }
        }

        if (existing is null) return await CreateAsync(product, ct);

        await UpdateAsync(existing, product, ct);
        return new UpsertResult(existing.ProductId, false);
    }

    // ---- Recherche ----------------------------------------------------------------------------

    private sealed record Variant(string ProductId, string VariantId, string InventoryItemId);

    private async Task<Variant?> FindVariantBySkuAsync(string sku, CancellationToken ct)
    {
        const string query = """
            query($q: String!) {
              productVariants(first: 2, query: $q) {
                nodes { id sku product { id } inventoryItem { id } }
              }
            }
            """;
        var data = await client.QueryAsync(query, new JsonObject { ["q"] = "sku:" + ShopifyClient.QuoteSearchValue(sku) }, ct);
        var nodes = data["productVariants"]?["nodes"] as JsonArray ?? new JsonArray();

        // La recherche par SKU peut renvoyer des correspondances partielles : on exige l'égalité exacte.
        var matches = nodes.Where(n => string.Equals(n?["sku"]?.GetValue<string>(), sku, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count > 1) throw new RejectedException($"plusieurs variantes Shopify portent le SKU « {sku} » : à corriger dans la boutique");
        return matches.Count == 0 ? null : ToVariant(matches[0]!);
    }

    private async Task<Variant?> TryGetProductVariantAsync(string productId, CancellationToken ct)
    {
        const string query = """
            query($id: ID!) {
              product(id: $id) { id variants(first: 1) { nodes { id inventoryItem { id } } } }
            }
            """;
        var data = await client.QueryAsync(query, new JsonObject { ["id"] = ShopifyClient.ToGid("Product", productId) }, ct);
        var product = data["product"];
        var first = product?["variants"]?["nodes"]?.AsArray().FirstOrDefault();
        if (product is null || first is null) return null;
        return new Variant(product["id"]!.GetValue<string>(), first["id"]!.GetValue<string>(), first["inventoryItem"]!["id"]!.GetValue<string>());
    }

    private static Variant ToVariant(JsonNode n) => new(
        n["product"]!["id"]!.GetValue<string>(), n["id"]!.GetValue<string>(), n["inventoryItem"]!["id"]!.GetValue<string>());

    // ---- Création -----------------------------------------------------------------------------

    private async Task<UpsertResult> CreateAsync(Product p, CancellationToken ct)
    {
        const string create = """
            mutation($product: ProductCreateInput!) {
              productCreate(product: $product) {
                product { id variants(first: 1) { nodes { id inventoryItem { id } } } }
                userErrors { field message }
              }
            }
            """;
        var status = string.Equals(config.NewProductStatus, "active", StringComparison.OrdinalIgnoreCase) ? "ACTIVE" : "DRAFT";
        var node = await client.MutateAsync("productCreate", create,
            new JsonObject { ["product"] = new JsonObject { ["title"] = p.Name, ["status"] = status } }, ct);

        var product = node["product"]!;
        var productId = product["id"]!.GetValue<string>();
        var first = product["variants"]!["nodes"]!.AsArray().FirstOrDefault()
                    ?? throw new ShopifyApiException("productCreate n'a renvoyé aucune variante par défaut.");
        var variant = new Variant(productId, first["id"]!.GetValue<string>(), first["inventoryItem"]!["id"]!.GetValue<string>());

        // Ce qui suit peut échouer après la création : le produit existe alors sans prix ni SKU. Le prochain passage
        // ne le retrouvera pas par SKU : on supprime donc le produit à moitié créé pour ne pas laisser de doublon.
        try
        {
            await UpdateVariantAsync(variant, p, creating: true, ct);
            if (p.ManageStock) await SetStockAsync(variant, p, activateFirst: true, ct);
        }
        catch
        {
            await TryDeleteAsync(productId, ct);
            throw;
        }

        return new UpsertResult(productId, true);
    }

    private async Task TryDeleteAsync(string productId, CancellationToken ct)
    {
        try
        {
            await client.MutateAsync("productDelete",
                "mutation($input: ProductDeleteInput!) { productDelete(input: $input) { deletedProductId userErrors { field message } } }",
                new JsonObject { ["input"] = new JsonObject { ["id"] = productId } }, ct);
        }
        catch
        {
            // Nettoyage au mieux : l'erreur d'origine est celle qui compte.
        }
    }

    // ---- Mise à jour --------------------------------------------------------------------------

    private async Task UpdateAsync(Variant v, Product p, CancellationToken ct)
    {
        if (_fields.Contains("name"))
        {
            await client.MutateAsync("productUpdate",
                "mutation($product: ProductUpdateInput!) { productUpdate(product: $product) { product { id } userErrors { field message } } }",
                new JsonObject { ["product"] = new JsonObject { ["id"] = v.ProductId, ["title"] = p.Name } }, ct);
        }

        await UpdateVariantAsync(v, p, creating: false, ct);

        if (_fields.Contains("stock") && p.ManageStock) await SetStockAsync(v, p, activateFirst: false, ct);
    }

    private async Task UpdateVariantAsync(Variant v, Product p, bool creating, CancellationToken ct)
    {
        var input = new JsonObject { ["id"] = v.VariantId };
        var inventoryItem = new JsonObject();

        if (creating)
        {
            // À la création : SKU, prix et suivi du stock toujours envoyés.
            inventoryItem["sku"] = p.Sku;
            inventoryItem["tracked"] = p.ManageStock;
            input["price"] = Money(p.Price);
        }
        else
        {
            if (_fields.Contains("price")) input["price"] = Money(p.Price);
            if (_fields.Contains("stock")) inventoryItem["tracked"] = p.ManageStock;
        }

        if (_fields.Contains("weight") && p.WeightKg is not null)
        {
            inventoryItem["measurement"] = new JsonObject
            {
                ["weight"] = new JsonObject { ["value"] = (double)p.WeightKg.Value, ["unit"] = "KILOGRAMS" }
            };
        }

        if (!string.IsNullOrWhiteSpace(p.Barcode)) input["barcode"] = p.Barcode;
        if (inventoryItem.Count > 0) input["inventoryItem"] = inventoryItem;

        if (input.Count == 1) return;   // rien à écrire

        await client.MutateAsync("productVariantsBulkUpdate", """
            mutation($productId: ID!, $variants: [ProductVariantsBulkInput!]!) {
              productVariantsBulkUpdate(productId: $productId, variants: $variants) {
                productVariants { id }
                userErrors { field message }
              }
            }
            """,
            new JsonObject { ["productId"] = v.ProductId, ["variants"] = new JsonArray(input) }, ct);
    }

    // ---- Stock --------------------------------------------------------------------------------

    private async Task SetStockAsync(Variant v, Product p, bool activateFirst, CancellationToken ct)
    {
        var location = await GetLocationAsync(ct);
        var quantity = (int)Math.Max(0, Math.Floor(p.StockQuantity));

        if (activateFirst) await ActivateAsync(v.InventoryItemId, location, ct);

        try
        {
            await WriteQuantityAsync(v.InventoryItemId, location, quantity, ct);
        }
        catch (ShopifyUserErrorException ex) when (!activateFirst && IsNotStocked(ex))
        {
            // Article suivi mais pas encore rattaché à l'emplacement : on l'active puis on réessaie une fois.
            await ActivateAsync(v.InventoryItemId, location, ct);
            await WriteQuantityAsync(v.InventoryItemId, location, quantity, ct);
        }
    }

    private async Task WriteQuantityAsync(string inventoryItemId, string locationId, int quantity, CancellationToken ct)
    {
        // « changeFromQuantity: null » = on écrase la quantité sans condition (Sage est le référentiel du stock).
        // La clé @idempotent rend l'appel rejouable après un échec réseau sans risque de double application.
        const string mutation = """
            mutation($input: InventorySetQuantitiesInput!, $key: String!) {
              inventorySetQuantities(input: $input) @idempotent(key: $key) {
                inventoryAdjustmentGroup { id }
                userErrors { field message }
              }
            }
            """;
        var input = new JsonObject
        {
            ["name"] = "available",
            ["reason"] = "correction",
            ["quantities"] = new JsonArray(new JsonObject
            {
                ["inventoryItemId"] = inventoryItemId,
                ["locationId"] = locationId,
                ["quantity"] = quantity,
                ["changeFromQuantity"] = null
            })
        };
        await client.MutateAsync("inventorySetQuantities", mutation,
            new JsonObject { ["input"] = input, ["key"] = Guid.NewGuid().ToString() }, ct, idempotent: true);
    }

    private async Task ActivateAsync(string inventoryItemId, string locationId, CancellationToken ct)
    {
        await client.MutateAsync("inventoryActivate", """
            mutation($inventoryItemId: ID!, $locationId: ID!) {
              inventoryActivate(inventoryItemId: $inventoryItemId, locationId: $locationId) {
                inventoryLevel { id }
                userErrors { field message }
              }
            }
            """,
            new JsonObject { ["inventoryItemId"] = inventoryItemId, ["locationId"] = locationId }, ct);
    }

    private static bool IsNotStocked(ShopifyUserErrorException ex) =>
        ex.Messages.Any(m => m.Contains("stocked", StringComparison.OrdinalIgnoreCase) || m.Contains("activate", StringComparison.OrdinalIgnoreCase));

    private async Task<string> GetLocationAsync(CancellationToken ct)
    {
        if (_locationId is not null) return _locationId;

        if (!string.IsNullOrWhiteSpace(locationSetting))
            return _locationId = ShopifyClient.ToGid("Location", locationSetting.Trim());

        var data = await client.QueryAsync("{ locations(first: 10) { nodes { id name isActive } } }", null, ct);
        var active = (data["locations"]?["nodes"] as JsonArray ?? new JsonArray())
            .Where(n => n?["isActive"]?.GetValue<bool>() ?? true).ToList();

        if (active.Count != 1)
            throw new InvalidOperationException(
                $"Shopify : {active.Count} emplacements actifs, précisez Shop.Settings.LocationId ({string.Join(", ", active.Select(n => n?["name"] + " = " + n?["id"]))}).");
        return _locationId = active[0]!["id"]!.GetValue<string>();
    }

    private static string Money(decimal value) => value.ToString("0.00####", CultureInfo.InvariantCulture);
}
