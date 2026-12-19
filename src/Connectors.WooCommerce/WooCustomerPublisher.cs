using System.Globalization;
using System.Net;
using Connector.Core;

namespace Connectors.WooCommerce;

/// <summary>
/// Publie les clients Sage dans WooCommerce (clé de rapprochement : e-mail).
/// Attention : à la création, WooCommerce génère un mot de passe et peut envoyer l'e-mail « nouveau compte ».
/// </summary>
public sealed class WooCustomerPublisher(WooClient client, string? siretMetaKey = null) : ICustomerPublisher
{
    public const string SageNumberMeta = "sage_ct_num";

    public async Task<UpsertResult> UpsertAsync(Customer customer, string? knownExternalId, CancellationToken ct)
    {
        if (long.TryParse(knownExternalId, out var id))
        {
            try
            {
                await client.UpdateCustomerAsync(id, Build(customer, creating: false, siretMetaKey), ct);
                return new UpsertResult(id.ToString(CultureInfo.InvariantCulture), false);
            }
            catch (WooApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Compte supprimé côté boutique : recherche par e-mail.
            }
        }

        var existing = await client.FindCustomerByEmailAsync(customer.Email, ct);
        if (existing is not null)
        {
            await client.UpdateCustomerAsync(existing.Id, Build(customer, creating: false, siretMetaKey), ct);
            return new UpsertResult(existing.Id.ToString(CultureInfo.InvariantCulture), false);
        }

        var created = await client.CreateCustomerAsync(Build(customer, creating: true, siretMetaKey), ct);
        return new UpsertResult(created.Id.ToString(CultureInfo.InvariantCulture), true);
    }

    private static WooCustomerWrite Build(Customer c, bool creating, string? siretMetaKey)
    {
        var meta = new List<WooMeta> { new() { Key = SageNumberMeta, Value = c.SageNumber } };
        // Le SIRET suit le client dans la boutique (clé de la méta configurée par Shop.Settings.SiretMetaKey).
        if (!string.IsNullOrWhiteSpace(siretMetaKey) && Buyer.NormalizeSiret(c.Siret) is { } siret)
            meta.Add(new WooMeta { Key = siretMetaKey, Value = siret });

        return new WooCustomerWrite
        {
            Email = c.Email,
            // Username obligatoire si la boutique ne le génère pas : l'e-mail est unique, donc sans collision.
            Username = creating ? c.Email : null,
            FirstName = c.FirstName,
            LastName = c.LastName,
            Billing = ToWoo(c.Billing),
            Shipping = c.Shipping is null ? null : ToWoo(c.Shipping),
            MetaData = meta
        };
    }

    internal static WooAddress ToWoo(Address a) => new()
    {
        FirstName = a.FirstName,
        LastName = a.LastName,
        Company = a.Company,
        Address1 = a.Line1,
        Address2 = a.Line2,
        City = a.City,
        Postcode = a.PostalCode,
        Country = a.CountryIso2,
        Email = a.Email,
        Phone = a.Phone
    };
}
