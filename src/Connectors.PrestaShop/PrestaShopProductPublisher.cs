using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Connector.Core;
using Connector.Core.Configuration;

namespace Connectors.PrestaShop;

/// <summary>
/// Publie les produits canoniques dans PrestaShop (produits simples, clé = référence du produit = SKU).
/// Le Webservice remplace la ressource entière à chaque PUT : on relit le produit, on modifie les seuls champs
/// synchronisés, puis on le renvoie. Le prix PrestaShop est toujours HT.
/// </summary>
public sealed class PrestaShopProductPublisher(PrestaShopClient client, PrestaShopConfig config, ArticleFlowConfig articles) : IProductPublisher
{
    // Champs en lecture seule : le Webservice refuse ou ignore un produit renvoyé avec eux.
    private static readonly string[] ReadOnly = { "manufacturer_name", "quantity", "position_in_category" };

    private readonly HashSet<string> _fields =
        new(articles.SyncFields.Select(f => f.Trim().ToLowerInvariant()), StringComparer.OrdinalIgnoreCase);

    public async Task<UpsertResult> UpsertAsync(Product product, string? knownExternalId, CancellationToken ct)
    {
        // PrestaShop stocke ses prix HT et applique les taxes à l'affichage : pas de conversion en v1.
        if (_fields.Contains("price") && product.PriceIncludesTax)
            throw new RejectedException("prix TTC dans Sage : PrestaShop enregistre des prix HT (conversion non prise en charge)");

        var ids = await client.ListIdsAsync("products", PrestaShopClient.Filter("reference", product.Sku), ct);
        if (ids.Count > 1) throw new RejectedException($"plusieurs produits PrestaShop portent la référence « {product.Sku} » : à corriger dans la boutique");

        long? id = ids.Count == 1 ? ids[0] : null;
        if (id is null && long.TryParse(knownExternalId, out var known) && await ExistsAsync(known, ct)) id = known;

        if (id is null) return await CreateAsync(product, ct);

        await UpdateAsync(id.Value, product, ct);
        return new UpsertResult(id.Value.ToString(CultureInfo.InvariantCulture), false);
    }

    private async Task<bool> ExistsAsync(long id, CancellationToken ct)
    {
        try
        {
            await client.GetAsync($"products/{id}", "display=[id]", ct);
            return true;
        }
        catch (PrestaShopApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    // ---- Création -----------------------------------------------------------------------------

    private async Task<UpsertResult> CreateAsync(Product p, CancellationToken ct)
    {
        var doc = await client.GetAsync("products", "schema=blank", ct);
        var node = PrestaShopXml.Resource(doc, "product");
        PrestaShopXml.Remove(node, ReadOnly);

        PrestaShopXml.Set(node, "reference", p.Sku);
        PrestaShopXml.SetLang(node, "name", p.Name, config.LanguageId);
        PrestaShopXml.SetLang(node, "link_rewrite", Slug(p.Name, p.Sku), config.LanguageId);
        PrestaShopXml.Set(node, "price", PrestaShopXml.Decimal(p.Price));
        PrestaShopXml.Set(node, "id_category_default", config.DefaultCategoryId.ToString(CultureInfo.InvariantCulture));
        PrestaShopXml.Set(node, "id_tax_rules_group", config.TaxRulesGroupId.ToString(CultureInfo.InvariantCulture));
        PrestaShopXml.Set(node, "active", string.Equals(articles.NewProductStatus, "active", StringComparison.OrdinalIgnoreCase) ? "1" : "0");
        PrestaShopXml.Set(node, "state", "1");
        PrestaShopXml.Set(node, "minimal_quantity", "1");
        PrestaShopXml.Set(node, "available_for_order", "1");
        PrestaShopXml.Set(node, "show_price", "1");
        PrestaShopXml.Set(node, "indexed", "1");
        PrestaShopXml.Set(node, "visibility", "both");
        if (p.WeightKg is not null) PrestaShopXml.Set(node, "weight", PrestaShopXml.Decimal(p.WeightKg.Value, 3));
        if (IsEan13(p.Barcode)) PrestaShopXml.Set(node, "ean13", p.Barcode);

        // Seule l'association aux catégories est utile à la création.
        var assoc = node.Element("associations");
        assoc?.Elements().Where(e => e.Name != "categories").Remove();
        var categories = assoc?.Element("categories");
        if (categories is not null)
        {
            categories.RemoveNodes();
            categories.Add(new XElement("category", new XElement("id", config.DefaultCategoryId)));
        }

        var created = await client.PostAsync("products", new XDocument(doc.Root), ct);
        var id = PrestaShopXml.Text(PrestaShopXml.Resource(created, "product"), "id")
                 ?? throw new PrestaShopApiException(HttpStatusCode.OK, "création de produit sans identifiant dans la réponse");

        // Le produit existe : si le stock échoue, il sera retrouvé par sa référence au passage suivant (pas de doublon).
        if (p.ManageStock) await SetStockAsync(long.Parse(id, CultureInfo.InvariantCulture), p, ct);
        return new UpsertResult(id, true);
    }

    // ---- Mise à jour --------------------------------------------------------------------------

    private async Task UpdateAsync(long id, Product p, CancellationToken ct)
    {
        var wantsProductWrite = _fields.Contains("name") || _fields.Contains("price") || _fields.Contains("weight");
        if (wantsProductWrite)
        {
            var doc = await client.GetAsync($"products/{id}", null, ct);
            var node = PrestaShopXml.Resource(doc, "product");
            PrestaShopXml.Remove(node, ReadOnly);
            // Les associations (catégories, déclinaisons, stock) ne sont pas renvoyées : on n'y touche pas.
            PrestaShopXml.Remove(node, "associations");

            if (_fields.Contains("name")) PrestaShopXml.SetLang(node, "name", p.Name, config.LanguageId);
            if (_fields.Contains("price")) PrestaShopXml.Set(node, "price", PrestaShopXml.Decimal(p.Price));
            if (_fields.Contains("weight") && p.WeightKg is not null) PrestaShopXml.Set(node, "weight", PrestaShopXml.Decimal(p.WeightKg.Value, 3));

            await client.PutAsync($"products/{id}", new XDocument(doc.Root), ct);
        }

        if (_fields.Contains("stock") && p.ManageStock) await SetStockAsync(id, p, ct);
    }

    // ---- Stock --------------------------------------------------------------------------------

    private async Task SetStockAsync(long productId, Product p, CancellationToken ct)
    {
        // id_product_attribute = 0 : le stock du produit lui-même (pas d'une déclinaison).
        var ids = await client.ListIdsAsync("stock_availables",
            PrestaShopClient.Filter("id_product", productId.ToString(CultureInfo.InvariantCulture)) + "&" + PrestaShopClient.Filter("id_product_attribute", "0"), ct);
        if (ids.Count == 0) throw new PrestaShopApiException(HttpStatusCode.NotFound, $"aucune ligne de stock pour le produit {productId}");

        var doc = await client.GetAsync($"stock_availables/{ids[0]}", null, ct);
        var node = PrestaShopXml.Resource(doc, "stock_available");
        PrestaShopXml.Set(node, "quantity", ((int)Math.Max(0, Math.Floor(p.StockQuantity))).ToString(CultureInfo.InvariantCulture));
        PrestaShopXml.Set(node, "depends_on_stock", "0");   // quantité pilotée directement, pas par la gestion avancée des stocks
        await client.PutAsync($"stock_availables/{ids[0]}", new XDocument(doc.Root), ct);
    }

    // ---- Utilitaires --------------------------------------------------------------------------

    private static bool IsEan13(string? code) => code is { Length: 13 } && code.All(char.IsAsciiDigit);

    /// <summary>Adresse de page : minuscules sans accents, tirets. À défaut, la référence.</summary>
    public static string Slug(string name, string fallback)
    {
        var sb = new StringBuilder();
        foreach (var c in name.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-');
        }
        var slug = Regex.Replace(sb.ToString(), "-{2,}", "-").Trim('-');
        return slug.Length > 0 ? slug : Regex.Replace(fallback.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-') is { Length: > 0 } f ? f : "produit";
    }
}
