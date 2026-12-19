using System.Net;
using System.Text.Json;
using Connector.Core;
using Connector.Core.Configuration;

namespace Connectors.WooCommerce;

/// <summary>
/// Contrôle de mise en service côté WooCommerce, sans rien modifier : lecture, droit d'écriture de la clé d'API, statuts de
/// commandes configurés, moyens de paiement actifs.
/// </summary>
public sealed class WooSetupCheck(WooClient client, WooConfig config, OrderFlowConfig orders) : ISetupCheck
{
    public async Task<IReadOnlyList<DiagnosticResult>> CheckSetupAsync(CancellationToken ct)
    {
        var results = new List<DiagnosticResult>();
        void Add(string check, DiagnosticStatus status, string detail) => results.Add(new DiagnosticResult("Boutique : " + check, status, detail));

        // ---- Lecture
        try
        {
            var totals = await client.GetJsonAsync("reports/products/totals", ct);
            var count = Sum(totals);
            Add("clé d'API (lecture)", DiagnosticStatus.Ok, $"lecture autorisée ; {count} produit(s) dans la boutique");
        }
        catch (WooApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            Add("clé d'API (lecture)", DiagnosticStatus.Error,
                "clé refusée : vérifiez ConsumerKey / ConsumerSecret (WooCommerce > Réglages > Avancé > API REST). Sur un site en http, activez QueryStringAuth.");
            return results;   // sans lecture, les contrôles suivants n'ont pas de sens
        }

        // ---- Écriture
        try
        {
            await client.CheckWriteAccessAsync(ct);
            Add("clé d'API (écriture)", DiagnosticStatus.Ok, "droits Lecture/Écriture : produits, stocks et statuts de commandes modifiables");
        }
        catch (WooApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            Add("clé d'API (écriture)", DiagnosticStatus.Error,
                "clé en lecture seule : créez une clé avec les droits « Lecture/Écriture » (WooCommerce > Réglages > Avancé > API REST).");
        }

        // ---- Statuts de commandes
        if (orders.Enabled)
        {
            try
            {
                var totals = await client.GetJsonAsync("reports/orders/totals", ct);
                var known = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                if (totals.ValueKind == JsonValueKind.Array)
                    foreach (var t in totals.EnumerateArray())
                        if (t.TryGetProperty("slug", out var slug) && slug.GetString() is { } s)
                            known[s] = t.TryGetProperty("total", out var total) && total.TryGetInt64(out var n) ? n : 0;

                foreach (var status in config.ImportStatuses.Concat(config.UnpaidImportStatuses).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (known.Count > 0 && !known.ContainsKey(status))
                        Add("statut de commande", DiagnosticStatus.Error,
                            $"« {status} » n'existe pas dans la boutique (statuts connus : {string.Join(", ", known.Keys)}).");
                    else
                        Add("statut de commande", DiagnosticStatus.Ok,
                            $"« {status} » : {(known.TryGetValue(status, out var n) ? n : 0)} commande(s) dans ce statut");
                }
            }
            catch (WooApiException ex)
            {
                Add("statut de commande", DiagnosticStatus.Warning, "statuts non vérifiés : " + ex.Message);
            }

            // ---- Moyens de paiement
            var gateways = await client.GetPaymentGatewaysAsync(ct);
            var enabled = gateways.Where(g => g.Enabled).ToList();
            Add("moyens de paiement", enabled.Count == 0 ? DiagnosticStatus.Warning : DiagnosticStatus.Ok, enabled.Count == 0
                ? "aucun moyen de paiement activé dans la boutique"
                : $"{enabled.Count} activé(s) : {string.Join(", ", enabled.Select(g => string.IsNullOrWhiteSpace(g.Title) ? g.Id : $"{g.Title} ({g.Id})"))}");
        }

        return results;
    }

    private static long Sum(JsonElement totals)
    {
        long sum = 0;
        if (totals.ValueKind != JsonValueKind.Array) return 0;
        foreach (var t in totals.EnumerateArray())
            if (t.TryGetProperty("total", out var total) && total.TryGetInt64(out var n)) sum += n;
        return sum;
    }
}
