namespace Connectors.WooCommerce;

/// <summary>Réglages du plugin WooCommerce (section Shop.Settings de la configuration).</summary>
public sealed class WooConfig
{
    public string BaseUrl { get; set; } = "";
    public string ConsumerKey { get; set; } = "";
    public string ConsumerSecret { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>À activer si le serveur supprime l'en-tête Authorization (certains hébergements Apache/FastCGI).</summary>
    public bool QueryStringAuth { get; set; }

    /// <summary>Statuts WooCommerce des commandes à importer.</summary>
    public List<string> ImportStatuses { get; set; } = new() { "processing" };

    /// <summary>Statut posé sur la commande après import (vide = inchangé ; l'import reste idempotent grâce à la méta _sage_document).</summary>
    public string? StatusAfterImport { get; set; }

    /// <summary>
    /// Statuts de commandes NON payées à lire aussi (typiquement "on-hold" pour un virement) : utile aux professionnels
    /// payant à échéance (Orders.B2B). Vide = seules les commandes de ImportStatuses sont lues. Une commande de particulier
    /// dans l'un de ces statuts n'est jamais importée.
    /// </summary>
    public List<string> UnpaidImportStatuses { get; set; } = new();

    /// <summary>Statut posé sur une commande lorsque Sage constate le règlement de la facture (suivi des règlements B2B).</summary>
    public string PaidStatus { get; set; } = "processing";

    /// <summary>Méta-donnée de la commande portant le SIRET de l'acheteur (selon le plugin de champs de la boutique, par exemple "_billing_siret").</summary>
    public string SiretMetaKey { get; set; } = "_billing_siret";

    /// <summary>Méta-donnée du n° de TVA intracommunautaire (facultatif).</summary>
    public string? VatMetaKey { get; set; }
}
