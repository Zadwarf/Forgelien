namespace Connector.Core;

// Modèle canonique : volontairement pauvre. Il ne contient que ce que Sage ET une boutique savent exprimer.
// Aucune notion Sage (gammes, dépôts, conditionnements...) ni propre à une plateforme ici.

public sealed record Address(
    string? FirstName,
    string? LastName,
    string? Company,
    string? Line1,
    string? Line2,
    string? PostalCode,
    string? City,
    string? CountryIso2,
    string? Phone,
    string? Email);

public sealed record Customer(
    string SageNumber,
    string Email,
    string? FirstName,
    string? LastName,
    string? Company,
    string? VatNumber,
    Address Billing,
    Address? Shipping,
    string? Siret = null)
{
    /// <summary>Professionnel (B2B) dès qu'un SIRET valide est connu, sinon particulier (B2C).</summary>
    public BuyerKind Kind => global::Connector.Core.Buyer.NormalizeSiret(Siret) is null ? BuyerKind.Consumer : BuyerKind.Business;
}

public sealed record Product(
    string Sku,
    string Name,
    decimal Price,
    bool PriceIncludesTax,
    decimal? WeightKg,
    bool ManageStock,
    decimal StockQuantity,
    string? Barcode);

public enum OrderLineKind { Product, Fee }

/// <param name="DiscountExclTax">
/// Remise HT portée par la ligne (montant total de la ligne, pas par unité), à déduire de Quantity × UnitPriceExclTax.
/// Sert quand la boutique ne donne qu'une remise globale (PrestaShop) : elle est répartie sur les lignes pour que
/// chaque part prenne le taux de TVA de sa ligne. Zéro quand le prix unitaire est déjà net (WooCommerce, Shopify).
/// </param>
public sealed record OrderLine(
    string? Sku,
    string Name,
    decimal Quantity,
    decimal UnitPriceExclTax,
    OrderLineKind Kind = OrderLineKind.Product,
    decimal DiscountExclTax = 0m)
{
    public decimal GrossExclTax => Quantity * UnitPriceExclTax;
    public decimal NetExclTax => GrossExclTax - DiscountExclTax;
}

/// <summary>
/// Répartition d'une remise globale au prorata des montants HT, pour respecter la TVA par taux : chaque part suit le taux
/// de la ligne qui la porte (règle fiscale : une réduction de prix diminue la base imposable de chaque taux à proportion).
/// </summary>
public static class DiscountAllocation
{
    /// <summary>
    /// Parts arrondies au centime, dont la somme vaut exactement <paramref name="discount"/>. Le reste d'arrondi va à la
    /// plus grosse base. Les bases nulles ou négatives ne reçoivent rien. Une remise supérieure au total est refusée.
    /// </summary>
    public static decimal[] Allocate(IReadOnlyList<decimal> bases, decimal discount)
    {
        var shares = new decimal[bases.Count];
        if (discount == 0) return shares;
        if (discount < 0) throw new RejectedException($"remise négative ({discount:0.00})");

        var total = bases.Where(b => b > 0).Sum();
        if (total <= 0) throw new RejectedException($"remise de {discount:0.00} HT sur une commande sans montant à remiser");
        if (discount > total) throw new RejectedException($"remise de {discount:0.00} HT supérieure au montant de la commande ({total:0.00} HT)");

        var largest = -1;
        for (var i = 0; i < bases.Count; i++)
        {
            if (bases[i] <= 0) continue;
            shares[i] = Math.Round(discount * bases[i] / total, 2, MidpointRounding.AwayFromZero);
            if (largest < 0 || bases[i] > bases[largest]) largest = i;
        }
        shares[largest] += discount - shares.Sum();
        return shares;
    }
}

public enum BuyerKind { Consumer, Business }

/// <summary>Qui achète : particulier ou professionnel. Un professionnel est identifié par son SIRET.</summary>
public sealed record Buyer(BuyerKind Kind, string? Siret, string? VatNumber)
{
    public static readonly Buyer Consumer = new(BuyerKind.Consumer, null, null);

    public static Buyer From(string? siret, string? vatNumber)
    {
        var normalized = NormalizeSiret(siret);
        var vat = string.IsNullOrWhiteSpace(vatNumber) ? null : vatNumber.Trim();
        return normalized is null ? new Buyer(BuyerKind.Consumer, null, vat) : new Buyer(BuyerKind.Business, normalized, vat);
    }

    /// <summary>
    /// SIRET à 14 chiffres, sans espaces ni points ; null si absent ou de forme invalide.
    /// Pas de contrôle de clé (algorithme de Luhn) : certains établissements (La Poste...) y font exception.
    /// </summary>
    public static string? NormalizeSiret(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var digits = new string(raw.Where(char.IsDigit).ToArray());
        return digits.Length == 14 ? digits : null;
    }
}

public sealed record Order(
    string ExternalId,
    string Number,
    DateTime Date,
    string Currency,
    string? ExternalCustomerId,
    string? CustomerEmail,
    Address Billing,
    Address Shipping,
    IReadOnlyList<OrderLine> Lines,
    decimal ShippingExclTax,
    decimal TotalInclTax,
    string? PaymentMethod,
    string? CustomerNote,
    Buyer? Buyer = null,
    string? PaymentMethodId = null,
    bool IsPaid = true,
    string? TransactionReference = null,
    decimal? AmountPaid = null,
    decimal ShippingDiscountExclTax = 0m)
{
    public Buyer BuyerOrConsumer => Buyer ?? global::Connector.Core.Buyer.Consumer;
}
