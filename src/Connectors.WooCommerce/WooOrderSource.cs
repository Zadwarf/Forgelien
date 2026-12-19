using System.Globalization;
using Connector.Core;

namespace Connectors.WooCommerce;

/// <summary>Source de commandes WooCommerce : lecture des commandes à importer et marquage après import dans Sage.</summary>
public sealed class WooOrderSource(WooClient client, WooConfig config) : IOrderSource, IPaymentStatusSink, IPaymentMethodSource
{
    /// <summary>Méta-donnée (masquée dans l'admin) posée sur la commande une fois importée : numéro de pièce Sage.</summary>
    public const string SageDocumentMeta = "_sage_document";

    /// <summary>Garde-fou : nombre maximal de pages parcourues par passage (soit 10 000 commandes).</summary>
    private const int MaxPages = 200;

    public async Task<IReadOnlyList<Order>> GetPendingOrdersAsync(int max, CancellationToken ct)
    {
        // Le filtre « déjà importée » ne peut pas se faire côté API : on parcourt les pages jusqu'à avoir
        // réuni assez de commandes à traiter. Sans cela, si les commandes importées gardent leur statut
        // (StatusAfterImport vide), les plus anciennes occuperaient toute la fenêtre et les nouvelles
        // ne seraient jamais atteintes.
        var pending = new List<Order>();

        for (var page = 1; page <= MaxPages && pending.Count < max; page++)
        {
            var batch = await client.GetOrdersPageAsync(config.ImportStatuses.Concat(config.UnpaidImportStatuses).Distinct(), page, ct);

            foreach (var wooOrder in batch)
            {
                if (wooOrder.MetaData.Any(m => m.Key == SageDocumentMeta)) continue;   // déjà marquée
                pending.Add(ToOrder(wooOrder, config));
                if (pending.Count >= max) break;
            }

            if (batch.Count < WooClient.OrdersPerPage) break;   // dernière page
        }

        return pending;
    }

    public async Task MarkImportedAsync(Order order, string sageDocumentNumber, string? warning, CancellationToken ct)
    {
        var id = long.Parse(order.ExternalId, CultureInfo.InvariantCulture);

        var update = new WooOrderUpdate
        {
            Status = string.IsNullOrWhiteSpace(config.StatusAfterImport) ? null : config.StatusAfterImport,
            MetaData = new List<WooMeta> { new() { Key = SageDocumentMeta, Value = sageDocumentNumber } }
        };
        await client.UpdateOrderAsync(id, update, ct);

        var note = $"Commande importée dans le référentiel (pièce {sageDocumentNumber}).";
        if (!string.IsNullOrWhiteSpace(warning)) note += " Attention : " + warning;
        await client.AddOrderNoteAsync(id, note, ct);
    }

    // ---- Mapping WooCommerce vers canonique ---------------------------------------------------

    internal static Order ToOrder(WooOrder w, WooConfig config)
    {
        var lines = new List<OrderLine>();

        foreach (var li in w.LineItems)
        {
            if (li.Quantity == 0) continue;
            // Le total Woo d'une ligne est HT et après remise : prix unitaire net = total / quantité.
            var unit = Math.Round(li.Total / li.Quantity, 4);
            var sku = string.IsNullOrWhiteSpace(li.Sku) ? null : li.Sku.Trim();
            lines.Add(new OrderLine(sku, li.Name, li.Quantity, unit, OrderLineKind.Product));
        }

        foreach (var fee in w.FeeLines.Where(f => f.Total != 0))
            lines.Add(new OrderLine(null, fee.Name, 1, fee.Total, OrderLineKind.Fee));

        var shippingExcl = w.ShippingLines.Count > 0 ? w.ShippingLines.Sum(s => s.Total) : w.ShippingTotal;

        var billing = ToAddress(w.Billing);
        var shipping = ToAddress(w.Shipping);

        return new Order(
            ExternalId: w.Id.ToString(CultureInfo.InvariantCulture),
            Number: w.Number,
            Date: w.DateCreated ?? DateTime.Now,
            Currency: w.Currency,
            ExternalCustomerId: w.CustomerId > 0 ? w.CustomerId.ToString(CultureInfo.InvariantCulture) : null,
            CustomerEmail: string.IsNullOrWhiteSpace(w.Billing.Email) ? null : w.Billing.Email.Trim(),
            Billing: billing,
            Shipping: shipping,
            Lines: lines,
            ShippingExclTax: shippingExcl,
            TotalInclTax: w.Total,
            PaymentMethod: w.PaymentMethodTitle,
            CustomerNote: string.IsNullOrWhiteSpace(w.CustomerNote) ? null : w.CustomerNote.Trim(),
            Buyer: Buyer.From(Meta(w, config.SiretMetaKey), Meta(w, config.VatMetaKey)),
            PaymentMethodId: Clean(w.PaymentMethod),
            IsPaid: !config.UnpaidImportStatuses.Contains(w.Status, StringComparer.OrdinalIgnoreCase),
            TransactionReference: Clean(w.TransactionId));
    }

    private static string? Meta(WooOrder w, string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var value = w.MetaData.FirstOrDefault(m => m.Key == key)?.Value?.ToString();
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static Address ToAddress(WooAddress a) => new(
        Clean(a.FirstName), Clean(a.LastName), Clean(a.Company),
        Clean(a.Address1), Clean(a.Address2),
        Clean(a.Postcode), Clean(a.City),
        Clean(a.Country), Clean(a.Phone), Clean(a.Email));

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    // ---- Règlements et moyens de paiement ------------------------------------------------------

    /// <summary>Le règlement constaté dans Sage est reporté sur la commande : statut payé et note.</summary>
    public async Task MarkPaidAsync(string externalOrderId, string invoiceNumber, CancellationToken ct)
    {
        var id = long.Parse(externalOrderId, CultureInfo.InvariantCulture);
        await client.UpdateOrderAsync(id, new WooOrderUpdate { Status = config.PaidStatus }, ct);
        await client.AddOrderNoteAsync(id, $"Facture {invoiceNumber} réglée (constaté dans le référentiel).", ct);
    }

    public async Task<IReadOnlyList<ShopPaymentMethod>> GetPaymentMethodsAsync(CancellationToken ct) =>
        (await client.GetPaymentGatewaysAsync(ct))
            .Where(g => g.Enabled)
            .Select(g => new ShopPaymentMethod(g.Id, string.IsNullOrWhiteSpace(g.Title) ? g.Id : g.Title!))
            .ToList();
}
