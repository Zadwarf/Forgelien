namespace Connectors.PrestaShop;

/// <summary>Réglages du plugin PrestaShop (section Shop.Settings de la configuration).</summary>
public sealed class PrestaShopConfig
{
    /// <summary>Adresse de la boutique, sans « /api » (ex. https://boutique.exemple.fr). HTTPS obligatoire.</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>Clé du Webservice (Paramètres avancés > Webservice). Envoyée en Basic auth, mot de passe vide.</summary>
    public string ApiKey { get; set; } = "";

    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>Langue des libellés écrits (id_lang). Les autres langues reçoivent la même valeur.</summary>
    public int LanguageId { get; set; } = 1;

    /// <summary>Boutique d'un multiboutique (id_shop). 0 = boutique par défaut.</summary>
    public int ShopId { get; set; }

    /// <summary>Catégorie par défaut des produits créés (2 = « Accueil » dans une installation standard).</summary>
    public int DefaultCategoryId { get; set; } = 2;

    /// <summary>Règle de taxe des produits créés (id_tax_rules_group). 0 = aucune : à renseigner, sinon le prix TTC en boutique sera égal au prix HT.</summary>
    public int TaxRulesGroupId { get; set; }

    /// <summary>Groupe des clients créés (id_default_group ; 3 = « Client » dans une installation standard).</summary>
    public int CustomerGroupId { get; set; } = 3;

    /// <summary>États de commande à importer (id_order_state). 2 = « Paiement accepté » dans une installation standard.</summary>
    public List<int> ImportStateIds { get; set; } = new() { 2 };

    /// <summary>
    /// État posé sur la commande une fois importée (obligatoire) : il la sort des passages suivants. Créer un état dédié
    /// « Importée dans Sage » SANS envoi d'e-mail (Paramètres de la boutique > Commandes > Statuts), sinon le client reçoit un e-mail.
    /// </summary>
    public int StateAfterImport { get; set; }

    /// <summary>Garde-fou : nombre maximal de pages de 50 commandes lues par passage.</summary>
    public int MaxOrderPages { get; set; } = 40;

    /// <summary>
    /// États de commande NON payée à lire aussi (par exemple « En attente du paiement par virement »), pour les
    /// professionnels payant à échéance (Orders.B2B). Une commande de particulier dans l'un de ces états n'est jamais importée.
    /// </summary>
    public List<int> UnpaidImportStateIds { get; set; } = new();

    /// <summary>
    /// État posé sur la commande quand Sage constate le règlement de la facture (0 = ne rien changer). Ne doit être ni dans
    /// ImportStateIds ni dans UnpaidImportStateIds, ni égal à StateAfterImport : la commande serait relue en boucle.
    /// </summary>
    public int PaidStateId { get; set; }
}
