namespace Sage.Models;

/// <summary>
/// Reflet de la table F_COMPTET (tiers Sage 100c), sous-ensemble des colonnes.
/// CT_Type : 0 = client, 1 = fournisseur, 2 = salarié, 3 = autre (à vérifier sur la base).
/// Lecture seule. Les colonnes absentes de la classe sont ignorées au mapping.
/// </summary>
public class F_COMPTET
{
    public int cbMarq { get; set; }
    public string CT_Num { get; set; } = "";
    public string? CT_Intitule { get; set; }
    public short CT_Type { get; set; }
    public string? CT_Contact { get; set; }
    public string? CT_Adresse { get; set; }
    public string? CT_Complement { get; set; }
    public string? CT_CodePostal { get; set; }
    public string? CT_Ville { get; set; }
    public string? CT_Pays { get; set; }
    public string? CT_Telephone { get; set; }
    public string? CT_EMail { get; set; }
    public string? CT_Identifiant { get; set; }
    public string? CT_Siret { get; set; }
    public short CT_Sommeil { get; set; }
}
