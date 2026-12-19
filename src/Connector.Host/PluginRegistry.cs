using Connector.Core;
using Connectors.PrestaShop;
using Connectors.Shopify;
using Connectors.WooCommerce;
using Sage.Referential;

namespace Connector.Host;

/// <summary>
/// Liste des plugins connus de l'hôte. Ajouter une boutique ou un logiciel = référencer son projet
/// dans Connector.Host.csproj et ajouter UNE ligne ici ; rien d'autre ne change dans le moteur.
/// </summary>
internal static class PluginRegistry
{
    private static readonly IReferentialFactory[] Referentials =
    {
        new SageReferentialFactory(),
    };

    private static readonly IChannelFactory[] Channels =
    {
        new WooChannelFactory(),
        new ShopifyChannelFactory(),
        new PrestaShopChannelFactory(),
    };

    public static IReferentialFactory Referential(string type) =>
        Referentials.FirstOrDefault(f => string.Equals(f.Type, type, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidDataException($"Référentiel inconnu : \"{type}\" (disponibles : {string.Join(", ", Referentials.Select(f => f.Type))}).");

    public static IChannelFactory Channel(string type) =>
        Channels.FirstOrDefault(f => string.Equals(f.Type, type, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidDataException($"Boutique inconnue : \"{type}\" (disponibles : {string.Join(", ", Channels.Select(f => f.Type))}).");
}
