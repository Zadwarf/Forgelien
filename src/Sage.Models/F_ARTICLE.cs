namespace Sage.Models;

/// <summary>
/// Reflet de la table F_ARTICLE (Sage 100c).
/// Règles : un POCO par table, noms de propriétés = noms de colonnes, aucune logique.
/// Lecture seule : l'écriture dans Sage passe par les Objets métiers, jamais par cette classe.
/// Sous-ensemble des colonnes : les colonnes absentes de la classe sont ignorées au mapping.
/// À terme cette classe sera générée depuis le schéma SQL (types et nullabilité réels).
/// </summary>
public class F_ARTICLE
{
    public int cbMarq { get; set; }

    // Identification
    public string AR_Ref { get; set; } = "";
    public string? AR_Design { get; set; }
    public string? AR_Raccourci { get; set; }
    public string? AR_CodeBarre { get; set; }
    public string? FA_CodeFamille { get; set; }

    // Nature de l'article (sert à définir « article simple »)
    public short AR_Type { get; set; }
    public short AR_Gamme1 { get; set; }
    public short AR_Gamme2 { get; set; }
    public short AR_Nomencl { get; set; }
    /// <summary>Conditionnement de vente (index P_CONDITIONNEMENT, 0 = aucun) : écrins, cartons... détaillés dans F_CONDITION.</summary>
    public short AR_Condition { get; set; }
    public short AR_SuiviStock { get; set; }

    // Statuts
    public short AR_Sommeil { get; set; }
    public short AR_Publie { get; set; }

    // Prix et unités
    public decimal AR_PrixAch { get; set; }
    public decimal AR_PrixVen { get; set; }

    /// <summary>Indicateur : 0 = AR_PrixVen est HT, 1 = AR_PrixVen est TTC (à vérifier sur la base).</summary>
    public short AR_PrixTTC { get; set; }

    /// <summary>Index d'unité de vente (référence la table des unités), pas un libellé.</summary>
    public short AR_UniteVen { get; set; }

    public short AR_UnitePoids { get; set; }
    public decimal AR_PoidsNet { get; set; }
    /// <summary>1 = article facturé au poids : le montant de ligne vaut prix unitaire × poids net × quantité.</summary>
    public short AR_FactPoids { get; set; }
    public decimal AR_PoidsBrut { get; set; }

    // Textes multilingues
    public string? AR_Langue1 { get; set; }
    public string? AR_Langue2 { get; set; }

    public DateTime? AR_DateModif { get; set; }
}
