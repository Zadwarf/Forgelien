using System.Globalization;
using System.Xml.Linq;
using Connector.Core;

namespace Connectors.PrestaShop;

/// <summary>
/// Source de commandes PrestaShop : commandes dans un des états à importer (ImportStateIds), lues avec leurs lignes
/// (display=full). Une fois la pièce créée, la commande passe dans l'état StateAfterImport (order_histories) :
/// c'est ce changement d'état qui la sort des passages suivants.
///
/// Le numéro de commande retenu est l'identifiant (id_order) et non la « référence » affichée au client : plusieurs
/// commandes issues d'un même panier (transporteurs multiples) partagent la même référence.
/// </summary>
public sealed class PrestaShopOrderSource(PrestaShopClient client, PrestaShopConfig config) : IOrderSource, IPaymentStatusSink, IPaymentMethodSource
{
    private const int PageSize = 50;

    private readonly Dictionary<long, XElement> _customers = new();
    private readonly Dictionary<long, Address?> _addresses = new();
    private readonly Dictionary<long, string> _countryIso = new();
    private readonly Dictionary<long, string> _currencyIso = new();

    public async Task<IReadOnlyList<Order>> GetPendingOrdersAsync(int max, CancellationToken ct)
    {
        var states = string.Join("|", config.ImportStateIds.Concat(config.UnpaidImportStateIds).Distinct());
        var pending = new List<Order>();

        for (var page = 0; page < config.MaxOrderPages && pending.Count < max; page++)
        {
            var query = $"filter[current_state]=[{states}]&sort=[id_ASC]&limit={page * PageSize},{PageSize}&display=full";
            var doc = await client.GetAsync("orders", query, ct);
            var items = PrestaShopXml.ListItems(doc).ToList();

            foreach (var item in items)
            {
                if (pending.Count >= max) break;
                pending.Add(await ToOrderAsync(item, ct));
            }

            if (items.Count < PageSize) break;
        }

        return pending;
    }

    public async Task MarkImportedAsync(Order order, string sageDocumentNumber, string? warning, CancellationToken ct)
    {
        // Idempotent : une commande déjà dans l'état final n'est pas touchée (pas de ligne d'historique en double).
        var current = await client.GetAsync($"orders/{order.ExternalId}", "display=[id,current_state]", ct);
        var item = current.Root?.Element("order");
        if (item is not null && PrestaShopXml.Text(item, "current_state") == config.StateAfterImport.ToString(CultureInfo.InvariantCulture)) return;

        var doc = await client.GetAsync("order_histories", "schema=blank", ct);
        var node = PrestaShopXml.Resource(doc, "order_history");
        PrestaShopXml.Set(node, "id_order", order.ExternalId);
        PrestaShopXml.Set(node, "id_order_state", config.StateAfterImport.ToString(CultureInfo.InvariantCulture));
        PrestaShopXml.Set(node, "id_employee", "0");
        await client.PostAsync("order_histories", new XDocument(doc.Root), ct);
    }

    // ---- Mapping PrestaShop vers canonique ----------------------------------------------------

    private async Task<Order> ToOrderAsync(XElement o, CancellationToken ct)
    {
        var id = PrestaShopXml.Text(o, "id") ?? throw new InvalidDataException("commande sans id");
        var customerId = long.TryParse(PrestaShopXml.Text(o, "id_customer"), out var cid) ? cid : 0;

        var customer = customerId > 0 ? await GetCustomerAsync(customerId, ct) : null;
        var email = customer is null ? null : PrestaShopXml.Text(customer, "email");

        var invoice = await GetAddressAsync(PrestaShopXml.Text(o, "id_address_invoice"), email, ct);
        var delivery = await GetAddressAsync(PrestaShopXml.Text(o, "id_address_delivery"), email, ct);
        var billing = invoice ?? delivery ?? new Address(null, null, null, null, null, null, null, null, null, email);
        var shipping = delivery ?? billing;

        var lines = new List<OrderLine>();
        var rows = o.Element("associations")?.Element("order_rows")?.Elements("order_row") ?? Enumerable.Empty<XElement>();
        foreach (var row in rows)
        {
            var quantity = PrestaShopXml.Dec(row, "product_quantity");
            if (quantity == 0) continue;
            var sku = PrestaShopXml.Text(row, "product_reference");
            lines.Add(new OrderLine(sku, PrestaShopXml.Text(row, "product_name") ?? "", quantity,
                PrestaShopXml.Dec(row, "unit_price_tax_excl"), OrderLineKind.Product));
        }

        // Emballage cadeau : porté par la commande, ligne de frais.
        var wrapping = PrestaShopXml.Dec(o, "total_wrapping_tax_excl");
        if (wrapping > 0) lines.Add(new OrderLine(null, "Emballage cadeau", 1, wrapping, OrderLineKind.Fee));

        // Remises (règles panier, codes promo, port offert) : PrestaShop ne donne qu'un total HT pour la commande.
        // Une seule ligne de remise à un seul taux fausserait la TVA d'une commande à plusieurs taux : la remise est
        // répartie au prorata du HT de chaque ligne et du port, chaque part suivant le taux de sa ligne.
        var shippingExcl = PrestaShopXml.Dec(o, "total_shipping_tax_excl");
        var shippingDiscount = 0m;
        var discount = PrestaShopXml.Dec(o, "total_discounts_tax_excl");
        if (discount > 0)
        {
            var bases = lines.Select(l => l.GrossExclTax).Append(shippingExcl).ToList();
            var shares = DiscountAllocation.Allocate(bases, discount);
            for (var i = 0; i < lines.Count; i++)
                lines[i] = lines[i] with { DiscountExclTax = shares[i] };
            shippingDiscount = shares[^1];
        }

        var currencyId = long.TryParse(PrestaShopXml.Text(o, "id_currency"), out var cur) ? cur : 0;

        return new Order(
            ExternalId: id,
            Number: id,
            Date: DateTime.TryParse(PrestaShopXml.Text(o, "date_add"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : DateTime.Now,
            Currency: currencyId > 0 ? await GetCurrencyIsoAsync(currencyId, ct) : "EUR",
            ExternalCustomerId: customerId > 0 ? customerId.ToString(CultureInfo.InvariantCulture) : null,
            CustomerEmail: email,
            Billing: billing,
            Shipping: shipping,
            Lines: lines,
            ShippingExclTax: shippingExcl,
            TotalInclTax: PrestaShopXml.Dec(o, "total_paid_tax_incl"),
            PaymentMethod: PrestaShopXml.Text(o, "payment"),
            CustomerNote: null,
            // SIRET : champ « siret » de la fiche client PrestaShop (professionnel si valide).
            Buyer: Buyer.From(customer is null ? null : PrestaShopXml.Text(customer, "siret"), null),
            PaymentMethodId: PrestaShopXml.Text(o, "module"),
            IsPaid: !int.TryParse(PrestaShopXml.Text(o, "current_state"), out var state) || !config.UnpaidImportStateIds.Contains(state),
            TransactionReference: PrestaShopXml.Text(o, "reference"),
            AmountPaid: PrestaShopXml.Dec(o, "total_paid_real") is > 0 and var real ? real : null,
            ShippingDiscountExclTax: shippingDiscount);
    }

    private async Task<XElement> GetCustomerAsync(long id, CancellationToken ct)
    {
        if (_customers.TryGetValue(id, out var cached)) return cached;
        var doc = await client.GetAsync($"customers/{id}", null, ct);
        return _customers[id] = PrestaShopXml.Resource(doc, "customer");
    }

    private async Task<Address?> GetAddressAsync(string? idText, string? email, CancellationToken ct)
    {
        if (!long.TryParse(idText, out var id) || id <= 0) return null;
        if (_addresses.TryGetValue(id, out var cached)) return cached is null ? null : cached with { Email = email };

        var doc = await client.GetAsync($"addresses/{id}", null, ct);
        var a = PrestaShopXml.Resource(doc, "address");
        var countryId = long.TryParse(PrestaShopXml.Text(a, "id_country"), out var c) ? c : 0;

        var address = new Address(
            PrestaShopXml.Text(a, "firstname"), PrestaShopXml.Text(a, "lastname"), PrestaShopXml.Text(a, "company"),
            PrestaShopXml.Text(a, "address1"), PrestaShopXml.Text(a, "address2"),
            PrestaShopXml.Text(a, "postcode"), PrestaShopXml.Text(a, "city"),
            countryId > 0 ? await GetCountryIsoAsync(countryId, ct) : null,
            PrestaShopXml.Text(a, "phone") ?? PrestaShopXml.Text(a, "phone_mobile"), email);
        _addresses[id] = address;
        return address;
    }

    private async Task<string> GetCountryIsoAsync(long id, CancellationToken ct)
    {
        if (_countryIso.TryGetValue(id, out var iso)) return iso;
        var doc = await client.GetAsync($"countries/{id}", null, ct);
        return _countryIso[id] = PrestaShopXml.Text(PrestaShopXml.Resource(doc, "country"), "iso_code") ?? "";
    }

    private async Task<string> GetCurrencyIsoAsync(long id, CancellationToken ct)
    {
        if (_currencyIso.TryGetValue(id, out var iso)) return iso;
        var doc = await client.GetAsync($"currencies/{id}", null, ct);
        return _currencyIso[id] = PrestaShopXml.Text(PrestaShopXml.Resource(doc, "currency"), "iso_code") ?? "EUR";
    }

    // ---- Règlements et moyens de paiement ------------------------------------------------------

    /// <summary>Le règlement constaté dans Sage est reporté sur la commande : passage dans l'état PaidStateId.</summary>
    public async Task MarkPaidAsync(string externalOrderId, string invoiceNumber, CancellationToken ct)
    {
        if (config.PaidStateId <= 0) return;

        var current = await client.GetAsync($"orders/{externalOrderId}", "display=[id,current_state]", ct);
        var item = current.Root?.Element("order");
        if (item is not null && PrestaShopXml.Text(item, "current_state") == config.PaidStateId.ToString(CultureInfo.InvariantCulture)) return;

        var doc = await client.GetAsync("order_histories", "schema=blank", ct);
        var node = PrestaShopXml.Resource(doc, "order_history");
        PrestaShopXml.Set(node, "id_order", externalOrderId);
        PrestaShopXml.Set(node, "id_order_state", config.PaidStateId.ToString(CultureInfo.InvariantCulture));
        PrestaShopXml.Set(node, "id_employee", "0");
        await client.PostAsync("order_histories", new XDocument(doc.Root), ct);
    }

    /// <summary>
    /// Le Webservice ne liste pas les modules de paiement : ils sont déduits des 200 dernières commandes
    /// (identifiant technique = champ « module », libellé = champ « payment »).
    /// </summary>
    public async Task<IReadOnlyList<ShopPaymentMethod>> GetPaymentMethodsAsync(CancellationToken ct)
    {
        var doc = await client.GetAsync("orders", "display=[id,module,payment]&sort=[id_DESC]&limit=0,200", ct);
        return PrestaShopXml.ListItems(doc)
            .Select(o => (Id: PrestaShopXml.Text(o, "module"), Label: PrestaShopXml.Text(o, "payment")))
            .Where(x => !string.IsNullOrWhiteSpace(x.Id))
            .GroupBy(x => x.Id!, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ShopPaymentMethod(g.Key, g.Select(x => x.Label).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? g.Key))
            .ToList();
    }
}
