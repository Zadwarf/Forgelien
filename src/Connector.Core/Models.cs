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
    string? Siret = null,
    bool IsBusiness = false)
{
    /// <summary>Professionnel (B2B) dès qu'un SIRET valide est connu ou que la commande a été reconnue professionnelle, sinon particulier (B2C).</summary>
    public BuyerKind Kind => IsBusiness || global::Connector.Core.Buyer.NormalizeSiret(Siret) is not null ? BuyerKind.Business : BuyerKind.Consumer;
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

public sealed record OrderLine(
    string? Sku,
    string Name,
    decimal Quantity,
    decimal UnitPriceExclTax,
    OrderLineKind Kind = OrderLineKind.Product);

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
    decimal? AmountPaid = null)
{
    public Buyer BuyerOrConsumer => Buyer ?? global::Connector.Core.Buyer.Consumer;
}
