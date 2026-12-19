namespace Connectors.Shopify;

/// <summary>Réglages du plugin Shopify (section Shop.Settings de la configuration).</summary>
public sealed class ShopifyConfig
{
    /// <summary>Domaine myshopify de la boutique, par exemple "ma-boutique.myshopify.com".</summary>
    public string ShopDomain { get; set; } = "";

    /// <summary>
    /// Version de l'API Admin GraphQL, figée volontairement : Shopify publie une version par trimestre et en retire
    /// les plus anciennes. Passer à une version plus récente se fait ici, après test.
    /// </summary>
    public string ApiVersion { get; set; } = "2026-10";

    // Authentification : l'une OU l'autre.
    /// <summary>Jeton Admin API statique (application personnalisée « legacy » déjà créée). Ne pas renseigner avec ClientId.</summary>
    public string AccessToken { get; set; } = "";

    /// <summary>Application créée dans le Dev Dashboard : jeton obtenu par « client credentials » (valable 24 h, renouvelé automatiquement).</summary>
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";

    /// <summary>Emplacement dont on pilote le stock : identifiant numérique ou gid. Vide = le seul emplacement actif de la boutique (erreur s'il y en a plusieurs).</summary>
    public string LocationId { get; set; } = "";

    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>Filtre de recherche Shopify des commandes à importer (voir « search syntax »). Par défaut : commandes payées.</summary>
    public string ImportQuery { get; set; } = "financial_status:paid";

    /// <summary>Étiquette posée sur les commandes importées (sans espace). Les commandes qui la portent ne sont plus reprises.</summary>
    public string ImportedTag { get; set; } = "sage-imported";

    /// <summary>Étiquette posée en plus quand le total Sage diffère du total Shopify.</summary>
    public string MismatchTag { get; set; } = "sage-total-ecart";

    /// <summary>Garde-fou : nombre maximal de pages de commandes lues par passage.</summary>
    public int MaxOrderPages { get; set; } = 40;

    /// <summary>Étiquette posée sur les clients créés par le connecteur.</summary>
    public string CustomerTag { get; set; } = "sage";

    /// <summary>
    /// Filtre de recherche des commandes NON payées à lire aussi (par exemple "financial_status:pending"), pour les
    /// professionnels payant à échéance (Orders.B2B). Vide = commandes non payées ignorées. Une commande de particulier
    /// non payée n'est jamais importée.
    /// </summary>
    public string UnpaidImportQuery { get; set; } = "";

    /// <summary>
    /// Métachamp du CLIENT portant le SIRET, au format "espace.clé" (par exemple "custom.siret", à créer dans Shopify :
    /// Paramètres > Données personnalisées > Clients). Vide = aucun SIRET lu : tous les acheteurs sont des particuliers.
    /// </summary>
    public string SiretMetafield { get; set; } = "";
}
