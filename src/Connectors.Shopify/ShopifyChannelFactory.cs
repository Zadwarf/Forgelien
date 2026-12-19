using Connector.Core;

namespace Connectors.Shopify;

/// <summary>Plugin boutique Shopify : Shop.Type = "shopify".</summary>
public sealed class ShopifyChannelFactory : IChannelFactory
{
    public string Type => "shopify";

    public ChannelAdapter Create(AdapterContext context)
    {
        var config = context.Bind<ShopifyConfig>();
        var where = $"{context.Company} : Shop.Settings";

        if (string.IsNullOrWhiteSpace(config.ShopDomain) || !config.ShopDomain.EndsWith(".myshopify.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{where}.ShopDomain doit être le domaine myshopify de la boutique (ex. ma-boutique.myshopify.com).");

        var hasToken = !string.IsNullOrWhiteSpace(config.AccessToken);
        var hasClient = !string.IsNullOrWhiteSpace(config.ClientId) || !string.IsNullOrWhiteSpace(config.ClientSecret);
        if (hasToken == hasClient)
            throw new InvalidDataException($"{where} : renseignez soit AccessToken, soit ClientId + ClientSecret (pas les deux, pas aucun).");
        if (hasClient && (string.IsNullOrWhiteSpace(config.ClientId) || string.IsNullOrWhiteSpace(config.ClientSecret)))
            throw new InvalidDataException($"{where} : ClientId et ClientSecret vont ensemble.");

        if (string.IsNullOrWhiteSpace(config.ApiVersion) || !System.Text.RegularExpressions.Regex.IsMatch(config.ApiVersion, @"^\d{4}-\d{2}$|^unstable$"))
            throw new InvalidDataException($"{where}.ApiVersion doit être de la forme AAAA-MM (ex. 2026-10).");
        if (config.ImportedTag.Any(char.IsWhiteSpace) || string.IsNullOrWhiteSpace(config.ImportedTag))
            throw new InvalidDataException($"{where}.ImportedTag est obligatoire et ne doit pas contenir d'espace.");

        if (config.SiretMetafield.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(config.SiretMetafield, @"^[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+$"))
            throw new InvalidDataException($"{where}.SiretMetafield doit être de la forme espace.clé (ex. custom.siret).");

        var client = new ShopifyClient(config);
        var orders = new ShopifyOrderSource(client, config);
        return new ChannelAdapter
        {
            Products = new ShopifyProductPublisher(client, context.Articles, config.LocationId),
            Customers = new ShopifyCustomerPublisher(client, config.CustomerTag, config.SiretMetafield),
            Orders = orders,
            PaymentMethods = orders,
            PaymentStatus = orders,
            SetupCheck = new ShopifySetupCheck(client, config, context.Articles, context.Customers, context.Orders)
        }.Owning(client);
    }
}
