using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Connector.Core;

namespace Connectors.PrestaShop;

/// <summary>
/// Publie les clients Sage dans PrestaShop (clé de rapprochement : e-mail) avec leurs adresses de facturation
/// (alias « Sage ») et de livraison (alias « Sage-livraison »). Le Webservice n'envoie pas d'e-mail de bienvenue ;
/// le client reçoit un mot de passe aléatoire et utilisera « mot de passe oublié ».
/// </summary>
public sealed class PrestaShopCustomerPublisher(PrestaShopClient client, PrestaShopConfig config) : ICustomerPublisher
{
    public const string BillingAlias = "Sage";
    public const string ShippingAlias = "Sage-livraison";

    private readonly Dictionary<string, long> _countries = new(StringComparer.OrdinalIgnoreCase);

    public async Task<UpsertResult> UpsertAsync(Customer customer, string? knownExternalId, CancellationToken ct)
    {
        long? id = null;
        if (long.TryParse(knownExternalId, out var known) && await ExistsAsync(known, ct)) id = known;
        if (id is null)
        {
            var found = await client.ListIdsAsync("customers", PrestaShopClient.Filter("email", customer.Email), ct);
            if (found.Count > 0) id = found[0];
        }

        var created = id is null;
        id = created ? await CreateAsync(customer, ct) : await UpdateAsync(id!.Value, customer, ct);

        await UpsertAddressAsync(id.Value, BillingAlias, customer.Billing, customer, ct);
        if (customer.Shipping is not null && !SameAddress(customer.Billing, customer.Shipping))
            await UpsertAddressAsync(id.Value, ShippingAlias, customer.Shipping, customer, ct);

        return new UpsertResult(id.Value.ToString(CultureInfo.InvariantCulture), created);
    }

    private async Task<bool> ExistsAsync(long id, CancellationToken ct)
    {
        try
        {
            await client.GetAsync($"customers/{id}", "display=[id]", ct);
            return true;
        }
        catch (PrestaShopApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    private async Task<long> CreateAsync(Customer c, CancellationToken ct)
    {
        var doc = await client.GetAsync("customers", "schema=blank", ct);
        var node = PrestaShopXml.Resource(doc, "customer");
        PrestaShopXml.Remove(node, "associations");

        Fill(node, c);
        PrestaShopXml.Set(node, "passwd", RandomPassword());
        PrestaShopXml.Set(node, "id_default_group", config.CustomerGroupId.ToString(CultureInfo.InvariantCulture));
        PrestaShopXml.Set(node, "id_lang", config.LanguageId.ToString(CultureInfo.InvariantCulture));
        PrestaShopXml.Set(node, "active", "1");
        PrestaShopXml.Set(node, "newsletter", "0");
        PrestaShopXml.Set(node, "optin", "0");

        var response = await client.PostAsync("customers", new XDocument(doc.Root), ct);
        return long.Parse(PrestaShopXml.Text(PrestaShopXml.Resource(response, "customer"), "id")
                          ?? throw new PrestaShopApiException(HttpStatusCode.OK, "création de client sans identifiant dans la réponse"), CultureInfo.InvariantCulture);
    }

    private async Task<long> UpdateAsync(long id, Customer c, CancellationToken ct)
    {
        var doc = await client.GetAsync($"customers/{id}", null, ct);
        var node = PrestaShopXml.Resource(doc, "customer");
        // Le mot de passe renvoyé est un hachage : le renvoyer le hacherait une seconde fois.
        PrestaShopXml.Remove(node, "passwd", "associations");
        Fill(node, c);
        await client.PutAsync($"customers/{id}", new XDocument(doc.Root), ct);
        return id;
    }

    private static void Fill(XElement node, Customer c)
    {
        PrestaShopXml.Set(node, "email", c.Email);
        PrestaShopXml.Set(node, "firstname", Name(c.FirstName, "-"));
        PrestaShopXml.Set(node, "lastname", Name(c.LastName ?? c.Company, "-"));
        if (!string.IsNullOrWhiteSpace(c.Company)) PrestaShopXml.Set(node, "company", c.Company);
        if (Buyer.NormalizeSiret(c.Siret) is { } siret) PrestaShopXml.Set(node, "siret", siret);
        // Le numéro Sage est reporté dans la note privée (visible de l'administrateur seulement).
        PrestaShopXml.Set(node, "note", "Sage : " + c.SageNumber);
    }

    // ---- Adresses -----------------------------------------------------------------------------

    private async Task UpsertAddressAsync(long customerId, string alias, Address a, Customer c, CancellationToken ct)
    {
        var countryId = await CountryIdAsync(a.CountryIso2, ct);
        var existing = await client.ListIdsAsync("addresses",
            PrestaShopClient.Filter("id_customer", customerId.ToString(CultureInfo.InvariantCulture)) + "&" + PrestaShopClient.Filter("alias", alias), ct);

        XDocument doc;
        XElement node;
        if (existing.Count > 0)
        {
            doc = await client.GetAsync($"addresses/{existing[0]}", null, ct);
            node = PrestaShopXml.Resource(doc, "address");
        }
        else
        {
            doc = await client.GetAsync("addresses", "schema=blank", ct);
            node = PrestaShopXml.Resource(doc, "address");
            PrestaShopXml.Set(node, "id_customer", customerId.ToString(CultureInfo.InvariantCulture));
            PrestaShopXml.Set(node, "alias", alias);
        }

        PrestaShopXml.Set(node, "id_country", countryId.ToString(CultureInfo.InvariantCulture));
        PrestaShopXml.Set(node, "firstname", Name(a.FirstName ?? c.FirstName, "-"));
        PrestaShopXml.Set(node, "lastname", Name(a.LastName ?? c.LastName ?? c.Company, "-"));
        PrestaShopXml.Set(node, "company", a.Company ?? c.Company);
        PrestaShopXml.Set(node, "address1", a.Line1);
        PrestaShopXml.Set(node, "address2", a.Line2);
        PrestaShopXml.Set(node, "postcode", a.PostalCode);
        PrestaShopXml.Set(node, "city", a.City);
        PrestaShopXml.Set(node, "phone", a.Phone);
        PrestaShopXml.Set(node, "deleted", "0");

        if (existing.Count > 0) await client.PutAsync($"addresses/{existing[0]}", new XDocument(doc.Root), ct);
        else await client.PostAsync("addresses", new XDocument(doc.Root), ct);
    }

    private async Task<long> CountryIdAsync(string? iso2, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(iso2)) throw new RejectedException("adresse sans pays");
        if (_countries.TryGetValue(iso2, out var cached)) return cached;

        var ids = await client.ListIdsAsync("countries", PrestaShopClient.Filter("iso_code", iso2.ToUpperInvariant()), ct);
        if (ids.Count == 0) throw new RejectedException($"pays {iso2} inconnu ou désactivé dans PrestaShop (Paramètres internationaux > Localisation > Pays)");
        return _countries[iso2] = ids[0];
    }

    // ---- Utilitaires --------------------------------------------------------------------------

    /// <summary>PrestaShop refuse chiffres et caractères spéciaux dans un prénom ou un nom : on les remplace par une espace.</summary>
    public static string Name(string? value, string fallback)
    {
        var cleaned = Regex.Replace(value ?? "", "[0-9!<>,;?=+()@#\"°{}_$%:¤|]", " ");
        cleaned = Regex.Replace(cleaned, @"\s{2,}", " ").Trim();
        return cleaned.Length == 0 ? fallback : cleaned.Length > 255 ? cleaned[..255] : cleaned;
    }

    private static string RandomPassword() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));

    private static bool SameAddress(Address a, Address b) =>
        a.Line1 == b.Line1 && a.Line2 == b.Line2 && a.PostalCode == b.PostalCode && a.City == b.City && a.CountryIso2 == b.CountryIso2;
}
