using Connector.Core;
using Connector.Core.Configuration;

namespace Connector.Engine;

/// <summary>Correspondance entre les moyens de paiement d'une boutique et les modes de règlement du référentiel.</summary>
public static class PaymentMapper
{
    /// <summary>Mode de règlement du référentiel pour une commande, ou RejectedException (jamais de mode deviné).</summary>
    public static PaymentMode Resolve(Order order, PaymentFlowConfig config, IReadOnlyList<PaymentMode> sageModes)
    {
        var label = FindSageLabel(order.PaymentMethodId, order.PaymentMethod, config)
                    ?? (string.IsNullOrWhiteSpace(config.DefaultSageMode) ? null : config.DefaultSageMode.Trim());

        if (label is null)
        {
            var shown = order.PaymentMethodId ?? order.PaymentMethod ?? "(aucun)";
            throw new RejectedException($"moyen de paiement « {shown} » sans correspondance (Orders.Payments.Mappings ou DefaultSageMode)");
        }

        var mode = sageModes.FirstOrDefault(m => Same(m.Label, label));
        if (mode is null)
            throw new RejectedException(
                $"mode de règlement Sage « {label} » introuvable (modes Sage : {string.Join(", ", sageModes.Select(m => m.Label))})");
        return mode;
    }

    /// <summary>Libellé Sage configuré pour ce moyen de paiement (identifiant technique d'abord, puis libellé de la boutique), ou null.</summary>
    public static string? FindSageLabel(string? shopId, string? shopLabel, PaymentFlowConfig config)
    {
        foreach (var key in new[] { shopId, shopLabel })
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            var found = config.Mappings.FirstOrDefault(m => Same(m.Shop, key));
            if (found is not null) return found.SageMode.Trim();
        }
        return null;
    }

    /// <summary>
    /// État du paramétrage : une ligne par moyen de paiement de la boutique, puis les anomalies (mode Sage inconnu,
    /// correspondance vers un moyen que la boutique ne connaît pas). Sert à la commande --payments.
    /// </summary>
    public static IReadOnlyList<string> Check(PaymentFlowConfig config, IReadOnlyList<ShopPaymentMethod> shopMethods, IReadOnlyList<PaymentMode> sageModes)
    {
        var lines = new List<string>();
        foreach (var method in shopMethods)
        {
            var label = FindSageLabel(method.Id, method.Label, config);
            var via = label is not null ? label : (string.IsNullOrWhiteSpace(config.DefaultSageMode) ? null : config.DefaultSageMode.Trim());
            var suffix = label is null && via is not null ? " (mode par défaut)" : "";
            var status = via is null
                ? "NON MAPPÉ : les commandes payées avec ce moyen seront rejetées"
                : sageModes.Any(m => Same(m.Label, via)) ? $"→ {via}{suffix}" : $"→ {via} : MODE ABSENT DE SAGE";
            lines.Add($"  boutique {method.Id} ({method.Label}) {status}");
        }

        foreach (var m in config.Mappings)
        {
            if (!sageModes.Any(s => Same(s.Label, m.SageMode)))
                lines.Add($"  ANOMALIE : « {m.Shop} » pointe vers le mode Sage « {m.SageMode} » qui n'existe pas.");
            if (!shopMethods.Any(s => Same(s.Id, m.Shop) || Same(s.Label, m.Shop)))
                lines.Add($"  À VÉRIFIER : « {m.Shop} » n'est pas dans la liste des moyens de paiement de la boutique.");
        }
        return lines;
    }

    private static bool Same(string? a, string? b) =>
        string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);
}
