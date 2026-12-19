using System.Text.Json.Nodes;
using Connector.Core;

namespace Connectors.Shopify;

/// <summary>
/// Publie les clients Sage dans Shopify avec customerSet (création ou mise à jour selon l'identifiant).
/// customerSet n'envoie pas d'invitation de compte : la boutique garde la main sur ce qu'elle envoie aux clients.
/// </summary>
public sealed class ShopifyCustomerPublisher(ShopifyClient client, string customerTag, string siretMetafield = "") : ICustomerPublisher
{
    public const string MetafieldNamespace = "sage";
    public const string MetafieldKey = "ct_num";

    private const string Mutation = """
        mutation($identifier: CustomerSetIdentifiers!, $input: CustomerSetInput!) {
          customerSet(identifier: $identifier, input: $input) {
            customer { id }
            userErrors { field message code }
          }
        }
        """;

    public async Task<UpsertResult> UpsertAsync(Customer customer, string? knownExternalId, CancellationToken ct)
    {
        var input = Build(customer);

        // Identifiant connu : mise à jour directe (l'e-mail peut avoir changé dans Sage). Sinon, ou si le compte
        // a disparu de la boutique, rapprochement par e-mail (création si absent).
        if (!string.IsNullOrEmpty(knownExternalId))
        {
            try
            {
                var node = await client.MutateAsync("customerSet", Mutation,
                    new JsonObject { ["identifier"] = new JsonObject { ["id"] = knownExternalId }, ["input"] = input.DeepClone() }, ct);
                return new UpsertResult(node["customer"]!["id"]!.GetValue<string>(), false);
            }
            catch (ShopifyUserErrorException)
            {
                // Compte supprimé ou identifiant refusé : on retombe sur l'e-mail.
            }
        }

        var byEmail = await client.MutateAsync("customerSet", Mutation,
            new JsonObject { ["identifier"] = new JsonObject { ["email"] = customer.Email }, ["input"] = input }, ct);
        var id = byEmail["customer"]!["id"]!.GetValue<string>();
        return new UpsertResult(id, Created: string.IsNullOrEmpty(knownExternalId));
    }

    private JsonObject Build(Customer c)
    {
        var addresses = new JsonArray { ToAddress(c.Billing, c) };
        if (c.Shipping is not null && !SameAddress(c.Billing, c.Shipping)) addresses.Add(ToAddress(c.Shipping, c));

        var metafields = new JsonArray(new JsonObject
        {
            ["namespace"] = MetafieldNamespace,
            ["key"] = MetafieldKey,
            ["type"] = "single_line_text_field",
            ["value"] = c.SageNumber
        });
        // SIRET : écrit dans le métachamp configuré (Shop.Settings.SiretMetafield, "espace.clé").
        var siretParts = siretMetafield.Split('.', 2);
        if (siretParts.Length == 2 && Buyer.NormalizeSiret(c.Siret) is { } siret)
            metafields.Add(new JsonObject
            {
                ["namespace"] = siretParts[0],
                ["key"] = siretParts[1],
                ["type"] = "single_line_text_field",
                ["value"] = siret
            });

        return new JsonObject
        {
            ["email"] = c.Email,
            ["firstName"] = c.FirstName,
            ["lastName"] = c.LastName,
            ["tags"] = new JsonArray(customerTag),
            ["addresses"] = addresses,
            ["metafields"] = metafields
        };
    }

    private static JsonObject ToAddress(Address a, Customer c) => new()
    {
        ["firstName"] = a.FirstName ?? c.FirstName,
        ["lastName"] = a.LastName ?? c.LastName,
        ["company"] = a.Company ?? c.Company,
        ["address1"] = a.Line1,
        ["address2"] = a.Line2,
        ["city"] = a.City,
        ["zip"] = a.PostalCode,
        ["countryCode"] = a.CountryIso2,
        ["phone"] = a.Phone
    };

    private static bool SameAddress(Address a, Address b) =>
        a.Line1 == b.Line1 && a.Line2 == b.Line2 && a.PostalCode == b.PostalCode && a.City == b.City && a.CountryIso2 == b.CountryIso2;
}
