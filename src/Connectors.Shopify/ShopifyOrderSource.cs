using System.Globalization;
using System.Text.Json.Nodes;
using Connector.Core;

namespace Connectors.Shopify;

/// <summary>
/// Source de commandes Shopify : requête « orders » filtrée (ImportQuery, hors étiquette d'import) puis marquage
/// par étiquette et métachamp une fois la pièce créée dans le référentiel.
///
/// Limites connues de Shopify, à connaître :
///  - sans l'accès « read_all_orders », seules les commandes des 60 derniers jours sont visibles ;
///  - les données clients (e-mail, nom, adresses) exigent l'approbation « protected customer data » de l'application ;
///  - une commande modifiée ou remboursée avant import n'est pas reprise fidèlement : l'écart de total est signalé.
/// </summary>
public sealed class ShopifyOrderSource(ShopifyClient client, ShopifyConfig config) : IOrderSource, IPaymentStatusSink, IPaymentMethodSource
{
    public const string MetafieldNamespace = "sage";
    public const string MetafieldKey = "document";

    private const int PageSize = 50;

    private string OrdersQuery => OrdersQueryTemplate.Replace("__CUSTOMER_EXTRA__", SiretSelection());

    /// <summary>Sélection GraphQL du métachamp SIRET du client (espace et clé validés : ils sont insérés dans la requête).</summary>
    private string SiretSelection()
    {
        var parts = config.SiretMetafield.Split('.', 2);
        if (parts.Length != 2 || !System.Text.RegularExpressions.Regex.IsMatch(config.SiretMetafield, @"^[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+$"))
            return "";
        return $"siret: metafield(namespace: \"{parts[0]}\", key: \"{parts[1]}\") {{ value }}";
    }

    private const string OrdersQueryTemplate = """
        query($first: Int!, $after: String, $q: String!) {
          orders(first: $first, after: $after, query: $q, sortKey: CREATED_AT) {
            pageInfo { hasNextPage endCursor }
            nodes {
              id
              name
              createdAt
              cancelledAt
              currencyCode
              email
              note
              taxesIncluded
              tags
              paymentGatewayNames
              displayFinancialStatus
              customer { id email __CUSTOMER_EXTRA__ }
              totalPriceSet { shopMoney { amount } }
              billingAddress { firstName lastName company address1 address2 zip city countryCodeV2 phone }
              shippingAddress { firstName lastName company address1 address2 zip city countryCodeV2 phone }
              lineItems(first: 100) {
                nodes {
                  sku
                  name
                  quantity
                  originalTotalSet { shopMoney { amount } }
                  discountAllocations { allocatedAmountSet { shopMoney { amount } } }
                  taxLines { priceSet { shopMoney { amount } } }
                }
              }
              shippingLines(first: 10) {
                nodes {
                  discountedPriceSet { shopMoney { amount } }
                  taxLines { priceSet { shopMoney { amount } } }
                }
              }
            }
          }
        }
        """;

    public async Task<IReadOnlyList<Order>> GetPendingOrdersAsync(int max, CancellationToken ct)
    {
        var wanted = string.IsNullOrWhiteSpace(config.UnpaidImportQuery)
            ? config.ImportQuery
            : $"(({config.ImportQuery}) OR ({config.UnpaidImportQuery}))";
        var search = $"{wanted} tag_not:{config.ImportedTag}".Trim();
        var pending = new List<Order>();
        string? cursor = null;

        for (var page = 1; page <= config.MaxOrderPages && pending.Count < max; page++)
        {
            var variables = new JsonObject { ["first"] = PageSize, ["after"] = cursor, ["q"] = search };
            var data = await Query(variables, ct);
            var orders = data["orders"] ?? throw new ShopifyApiException("Réponse Shopify : orders absent.");

            foreach (var node in orders["nodes"]!.AsArray())
            {
                if (node is null) continue;
                // L'index de recherche peut être en retard de quelques secondes sur les étiquettes : on revérifie.
                if (node["tags"] is JsonArray tags && tags.Any(t => string.Equals(t?.GetValue<string>(), config.ImportedTag, StringComparison.OrdinalIgnoreCase))) continue;
                if (node["cancelledAt"] is not null) continue;   // commande annulée : jamais importée

                pending.Add(ToOrder(node));
                if (pending.Count >= max) break;
            }

            if (orders["pageInfo"]?["hasNextPage"]?.GetValue<bool>() != true) break;
            cursor = orders["pageInfo"]!["endCursor"]!.GetValue<string>();
        }

        return pending;
    }

    private async Task<JsonNode> Query(JsonObject variables, CancellationToken ct)
    {
        try
        {
            return await client.QueryAsync(OrdersQuery, variables, ct);
        }
        catch (ShopifyApiException ex) when (ex.Message.Contains("protected customer data", StringComparison.OrdinalIgnoreCase)
                                             || ex.Message.Contains("not approved", StringComparison.OrdinalIgnoreCase))
        {
            throw new ShopifyApiException(
                "Shopify refuse l'accès aux données clients des commandes : l'application doit être approuvée pour les « protected customer data » " +
                "(Dev Dashboard, section Protected customer data). Détail : " + ex.Message);
        }
    }

    public async Task MarkImportedAsync(Order order, string sageDocumentNumber, string? warning, CancellationToken ct)
    {
        // 1) Étiquette(s) : c'est elle qui sort la commande des prochains passages.
        var tags = new JsonArray(config.ImportedTag);
        if (!string.IsNullOrWhiteSpace(warning) && !string.IsNullOrWhiteSpace(config.MismatchTag)) tags.Add(config.MismatchTag);

        await client.MutateAsync("tagsAdd", """
            mutation($id: ID!, $tags: [String!]!) {
              tagsAdd(id: $id, tags: $tags) { node { id } userErrors { field message } }
            }
            """,
            new JsonObject { ["id"] = order.ExternalId, ["tags"] = tags }, ct);

        // 2) Numéro de pièce dans un métachamp (le champ « note » appartient au client : on n'y touche pas).
        await client.MutateAsync("orderUpdate", """
            mutation($input: OrderInput!) {
              orderUpdate(input: $input) { order { id } userErrors { field message } }
            }
            """,
            new JsonObject
            {
                ["input"] = new JsonObject
                {
                    ["id"] = order.ExternalId,
                    ["metafields"] = new JsonArray(new JsonObject
                    {
                        ["namespace"] = MetafieldNamespace,
                        ["key"] = MetafieldKey,
                        ["type"] = "single_line_text_field",
                        ["value"] = sageDocumentNumber
                    })
                }
            }, ct);
    }

    // ---- Mapping Shopify vers canonique -------------------------------------------------------

    internal static Order ToOrder(JsonNode o)
    {
        var taxesIncluded = o["taxesIncluded"]?.GetValue<bool>() ?? false;
        var lines = new List<OrderLine>();

        foreach (var li in o["lineItems"]?["nodes"]?.AsArray() ?? new JsonArray())
        {
            if (li is null) continue;
            var quantity = li["quantity"]?.GetValue<decimal>() ?? 0;
            if (quantity == 0) continue;

            // Net de la ligne = prix d'origine - remises (de la ligne et de la commande, réparties sur la ligne).
            var gross = Amount(li["originalTotalSet"]);
            var discounts = Sum(li["discountAllocations"], "allocatedAmountSet");
            var tax = Sum(li["taxLines"], "priceSet");
            var netExclTax = gross - discounts - (taxesIncluded ? tax : 0m);

            var sku = li["sku"]?.GetValue<string>();
            lines.Add(new OrderLine(
                string.IsNullOrWhiteSpace(sku) ? null : sku.Trim(),
                li["name"]?.GetValue<string>() ?? "",
                quantity,
                Math.Round(netExclTax / quantity, 4),
                OrderLineKind.Product));
        }

        var shippingExcl = 0m;
        foreach (var sl in o["shippingLines"]?["nodes"]?.AsArray() ?? new JsonArray())
        {
            if (sl is null) continue;
            shippingExcl += Amount(sl["discountedPriceSet"]) - (taxesIncluded ? Sum(sl["taxLines"], "priceSet") : 0m);
        }

        var name = o["name"]?.GetValue<string>() ?? "";
        var email = o["email"]?.GetValue<string>() ?? o["customer"]?["email"]?.GetValue<string>();
        var billing = ToAddress(o["billingAddress"], email);
        var shipping = o["shippingAddress"] is null ? billing : ToAddress(o["shippingAddress"], email);
        var customerId = o["customer"]?["id"]?.GetValue<string>();
        var gateways = o["paymentGatewayNames"] as JsonArray;

        return new Order(
            ExternalId: o["id"]!.GetValue<string>(),
            // « #1001 » : le « # » n'a rien à faire dans DO_Ref.
            Number: name.TrimStart('#'),
            Date: DateTime.TryParse(o["createdAt"]?.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : DateTime.UtcNow,
            Currency: o["currencyCode"]?.GetValue<string>() ?? "EUR",
            ExternalCustomerId: customerId,
            CustomerEmail: string.IsNullOrWhiteSpace(email) ? null : email.Trim(),
            Billing: billing,
            Shipping: shipping,
            Lines: lines,
            ShippingExclTax: Math.Round(shippingExcl, 4),
            TotalInclTax: Amount(o["totalPriceSet"]),
            PaymentMethod: gateways is { Count: > 0 } ? string.Join(", ", gateways.Select(g => g?.GetValue<string>())) : null,
            CustomerNote: Clean(o["note"]?.GetValue<string>()),
            Buyer: Buyer.From(o["customer"]?["siret"]?["value"]?.GetValue<string>(), null),
            PaymentMethodId: gateways is { Count: > 0 } ? Clean(gateways[0]?.GetValue<string>()) : null,
            IsPaid: IsPaidStatus(o["displayFinancialStatus"]?.GetValue<string>()),
            TransactionReference: name);
    }

    /// <summary>Statut financier Shopify (displayFinancialStatus) considéré comme payé. Absent : payé (comportement antérieur).</summary>
    private static bool IsPaidStatus(string? status) =>
        status is null || status.ToUpperInvariant() is "PAID" or "PARTIALLY_REFUNDED" or "REFUNDED";

    private static Address ToAddress(JsonNode? a, string? email) => new(
        Clean(a?["firstName"]?.GetValue<string>()),
        Clean(a?["lastName"]?.GetValue<string>()),
        Clean(a?["company"]?.GetValue<string>()),
        Clean(a?["address1"]?.GetValue<string>()),
        Clean(a?["address2"]?.GetValue<string>()),
        Clean(a?["zip"]?.GetValue<string>()),
        Clean(a?["city"]?.GetValue<string>()),
        Clean(a?["countryCodeV2"]?.GetValue<string>()),
        Clean(a?["phone"]?.GetValue<string>()),
        Clean(email));

    /// <summary>Montant d'un MoneyBag (montant dans la devise de la boutique, texte décimal).</summary>
    private static decimal Amount(JsonNode? moneyBag) =>
        decimal.Parse(moneyBag?["shopMoney"]?["amount"]?.GetValue<string>() ?? "0", NumberStyles.Number, CultureInfo.InvariantCulture);

    private static decimal Sum(JsonNode? array, string bagField) =>
        (array as JsonArray)?.Sum(x => Amount(x?[bagField])) ?? 0m;

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    // ---- Règlements et moyens de paiement ------------------------------------------------------

    /// <summary>Le règlement constaté dans Sage est reporté sur la commande (orderMarkAsPaid).</summary>
    public async Task MarkPaidAsync(string externalOrderId, string invoiceNumber, CancellationToken ct) =>
        await client.MutateAsync("orderMarkAsPaid", """
            mutation($input: OrderMarkAsPaidInput!) {
              orderMarkAsPaid(input: $input) { order { id } userErrors { field message } }
            }
            """,
            new JsonObject { ["input"] = new JsonObject { ["id"] = externalOrderId } }, ct);

    /// <summary>Passerelles de paiement relevées sur les 100 dernières commandes (Shopify ne les liste pas par ailleurs).</summary>
    public async Task<IReadOnlyList<ShopPaymentMethod>> GetPaymentMethodsAsync(CancellationToken ct)
    {
        var data = await client.QueryAsync("""
            query { orders(first: 100, sortKey: CREATED_AT, reverse: true) { nodes { paymentGatewayNames } } }
            """, null, ct);

        return (data["orders"]?["nodes"]?.AsArray() ?? new JsonArray())
            .SelectMany(n => n?["paymentGatewayNames"]?.AsArray() ?? new JsonArray())
            .Select(g => g?.GetValue<string>())
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(g => new ShopPaymentMethod(g!, g!))
            .ToList();
    }
}
