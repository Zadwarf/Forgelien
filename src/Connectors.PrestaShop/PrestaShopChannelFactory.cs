using Connector.Core;

namespace Connectors.PrestaShop;

/// <summary>Plugin boutique PrestaShop : Shop.Type = "prestashop".</summary>
public sealed class PrestaShopChannelFactory : IChannelFactory
{
    public string Type => "prestashop";

    public ChannelAdapter Create(AdapterContext context)
    {
        var config = context.Bind<PrestaShopConfig>();
        var where = $"{context.Company} : Shop.Settings";

        // HTTPS obligatoire (la clé du Webservice transite en Basic) ; seule exception : une boutique de
        // test sur cette machine (localhost, 127.0.0.1, ::1), typiquement l'environnement de PoC en Docker.
        if (!Uri.TryCreate(config.BaseUrl, UriKind.Absolute, out var uri)
            || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
            throw new InvalidDataException($"{where}.BaseUrl doit être l'adresse HTTPS de la boutique (ex. https://boutique.exemple.fr ; http n'est accepté que pour localhost).");
        if (config.BaseUrl.TrimEnd('/').EndsWith("/api", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{where}.BaseUrl ne doit pas se terminer par /api.");
        if (string.IsNullOrWhiteSpace(config.ApiKey))
            throw new InvalidDataException($"{where}.ApiKey est obligatoire (clé du Webservice).");
        if (context.Articles.Enabled && context.Articles.ShopPricesIncludeTax)
            throw new InvalidDataException($"{context.Company} : PrestaShop enregistre ses prix HT, Articles.ShopPricesIncludeTax doit être false.");

        if (context.Orders.Enabled)
        {
            if (config.ImportStateIds.Count == 0) throw new InvalidDataException($"{where}.ImportStateIds est vide.");
            if (config.StateAfterImport <= 0)
                throw new InvalidDataException($"{where}.StateAfterImport est obligatoire : créez un état « Importée dans Sage » sans envoi d'e-mail et donnez son identifiant.");
            if (config.ImportStateIds.Contains(config.StateAfterImport))
                throw new InvalidDataException($"{where}.StateAfterImport ne doit pas figurer dans ImportStateIds (la commande serait réimportée en boucle).");
            if (config.UnpaidImportStateIds.Contains(config.StateAfterImport))
                throw new InvalidDataException($"{where}.StateAfterImport ne doit pas figurer dans UnpaidImportStateIds.");
            if (config.PaidStateId > 0 && (config.ImportStateIds.Contains(config.PaidStateId)
                                           || config.UnpaidImportStateIds.Contains(config.PaidStateId)
                                           || config.PaidStateId == config.StateAfterImport))
                throw new InvalidDataException($"{where}.PaidStateId ne doit être ni dans ImportStateIds ni dans UnpaidImportStateIds, ni égal à StateAfterImport (la commande serait relue en boucle).");
        }

        var client = new PrestaShopClient(config);
        var orders = new PrestaShopOrderSource(client, config);
        return new ChannelAdapter
        {
            Products = new PrestaShopProductPublisher(client, config, context.Articles),
            Customers = new PrestaShopCustomerPublisher(client, config),
            Orders = orders,
            PaymentMethods = orders,
            PaymentStatus = orders
        }.Owning(client);
    }
}
