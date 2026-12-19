namespace Sage.Models;

/// <summary>Réglages du plugin Sage 100c (section Referential.Settings de la configuration).</summary>
public sealed class SageConfig
{
    /// <summary>Connexion SQL en lecture (compte en lecture seule recommandé).</summary>
    public string SqlConnectionString { get; set; } = "";

    /// <summary>Chemins des fichiers de la société pour les Objets métiers (écriture des commandes).</summary>
    public string MaePath { get; set; } = "";
    public string GcmPath { get; set; } = "";
    public string User { get; set; } = "<Administrateur>";
    public string Password { get; set; } = "";

    /// <summary>
    /// Requête SQL listant les modes de règlement, avec deux colonnes : Id et Label (libellé tel que saisi dans Sage).
    /// À VALIDER sur la base : la valeur par défaut suppose la table P_REGLEMENT (R_Intitule).
    /// </summary>
    public string PaymentModesQuery { get; set; } =
        "SELECT CAST(cbIndice AS varchar(20)) AS Id, LTRIM(RTRIM(R_Intitule)) AS Label FROM P_REGLEMENT " +
        "WHERE R_Intitule IS NOT NULL AND LTRIM(RTRIM(R_Intitule)) <> '' ORDER BY cbIndice";

    /// <summary>Types de pièce considérés comme facture (DO_Type : 6 = facture, 7 = facture comptabilisée).</summary>
    public int[] InvoiceDocumentTypes { get; set; } = [6, 7];

    /// <summary>Origine du fichier PDF des factures.</summary>
    public SageInvoiceFileConfig InvoiceFile { get; set; } = new();
}

/// <summary>Où trouver le PDF d'une facture émise.</summary>
public sealed class SageInvoiceFileConfig
{
    /// <summary>"None" (pas de fichier), "Sql" (colonne binaire, par exemple FILESTREAM) ou "Folder" (dossier surveillé).</summary>
    public string Mode { get; set; } = "None";

    /// <summary>
    /// Mode Sql : requête paramétrée par @invoice (numéro de facture) renvoyant une colonne Content (varbinary) et
    /// éventuellement FileName. Le nom de la table qui stocke les PDF dépend de l'installation : il n'est pas supposé ici.
    /// </summary>
    public string Query { get; set; } = "";

    /// <summary>Mode Folder : dossier contenant les PDF.</summary>
    public string Folder { get; set; } = "";

    /// <summary>Mode Folder : nom du fichier attendu, {invoice} est remplacé par le numéro de facture.</summary>
    public string FileNamePattern { get; set; } = "{invoice}.pdf";
}
