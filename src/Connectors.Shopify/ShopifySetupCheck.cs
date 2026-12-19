using System.Text.Json.Nodes;
using Connector.Core;
using Connector.Core.Configuration;

namespace Connectors.Shopify;

/// <summary>
/// Contrôle de mise en service côté Shopify, sans rien modifier : droits (scopes) accordés à l'application, emplacement de
/// stock configuré.
/// </summary>
public sealed class ShopifySetupCheck(ShopifyClient client, ShopifyConfig config, ArticleFlowConfig articles, CustomerFlowConfig customers, OrderFlowConfig orders) : ISetupCheck
{
    public async Task<IReadOnlyList<DiagnosticResult>> CheckSetupAsync(CancellationToken ct)
    {
        var results = new List<DiagnosticResult>();
        void Add(string check, DiagnosticStatus status, string detail) => results.Add(new DiagnosticResult("Boutique : " + check, status, detail));

        var data = await client.QueryAsync(
            "{ shop { name } currentAppInstallation { accessScopes { handle } } locations(first: 50) { nodes { id name isActive } } }", null, ct);

        var granted = (data["currentAppInstallation"]?["accessScopes"] as JsonArray ?? new JsonArray())
            .Select(s => s?["handle"]?.GetValue<string>() ?? "").Where(s => s != "").ToHashSet(StringComparer.OrdinalIgnoreCase);

        var needed = new List<string>();
        if (articles.Enabled) needed.AddRange(new[] { "read_products", "write_products", "read_inventory", "write_inventory", "read_locations" });
        if (orders.Enabled) needed.AddRange(new[] { "read_orders", "write_orders" });
        if (customers.Enabled) needed.AddRange(new[] { "read_customers", "write_customers" });

        // Un droit write_x inclut read_x.
        var missing = needed.Distinct()
            .Where(s => !granted.Contains(s) && !(s.StartsWith("read_") && granted.Contains("write_" + s[5..])))
            .ToList();
        Add("droits de l'application", missing.Count == 0 ? DiagnosticStatus.Ok : DiagnosticStatus.Error, missing.Count == 0
            ? $"boutique « {data["shop"]?["name"]?.GetValue<string>()} » : tous les droits nécessaires sont accordés"
            : $"droits manquants : {string.Join(", ", missing)}. Ajoutez-les dans la configuration de l'application (Paramètres > Applications > Développer des applications), puis réinstallez-la.");

        if (articles.Enabled)
        {
            var locations = (data["locations"]?["nodes"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
            if (string.IsNullOrWhiteSpace(config.LocationId))
                Add("emplacement de stock", locations.Count == 1 ? DiagnosticStatus.Ok : DiagnosticStatus.Warning, locations.Count == 1
                    ? $"un seul emplacement : {locations[0]["name"]}"
                    : $"{locations.Count} emplacements : précisez Shop.Settings.LocationId ({string.Join(", ", locations.Select(l => $"{l["name"]} = {l["id"]}"))}).");
            else
            {
                var gid = ShopifyClient.ToGid("Location", config.LocationId);
                var found = locations.FirstOrDefault(l => string.Equals(l["id"]?.GetValue<string>(), gid, StringComparison.OrdinalIgnoreCase));
                Add("emplacement de stock", found is null ? DiagnosticStatus.Error : DiagnosticStatus.Ok, found is null
                    ? $"l'emplacement {config.LocationId} n'existe pas dans la boutique."
                    : $"{found["name"]}");
            }
        }

        return results;
    }
}
