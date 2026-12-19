using Connector.Core;

namespace Connectors.WooCommerce;

/// <summary>Plugin boutique WooCommerce : Shop.Type = "woocommerce".</summary>
public sealed class WooChannelFactory : IChannelFactory
{
    public string Type => "woocommerce";

    public ChannelAdapter Create(AdapterContext context)
    {
        var config = context.Bind<WooConfig>();
        if (string.IsNullOrWhiteSpace(config.BaseUrl)) throw new InvalidDataException($"{context.Company} : Shop.Settings.BaseUrl est obligatoire (woocommerce).");
        if (string.IsNullOrWhiteSpace(config.ConsumerKey) || string.IsNullOrWhiteSpace(config.ConsumerSecret))
            throw new InvalidDataException($"{context.Company} : Shop.Settings.ConsumerKey et ConsumerSecret sont obligatoires (woocommerce).");

        var client = new WooClient(config);
        var orders = new WooOrderSource(client, config);
        return new ChannelAdapter
        {
            Products = new WooProductPublisher(client, context.Articles),
            Customers = new WooCustomerPublisher(client, config.SiretMetaKey),
            Orders = orders,
            PaymentMethods = orders,
            PaymentStatus = orders,
            SetupCheck = new WooSetupCheck(client, config, context.Orders)
        }.Owning(client);
    }
}
