namespace Sage.Models;

/// <summary>Stock d'un article agrégé sur les dépôts retenus (somme de F_ARTSTOCK.AS_QteSto et AS_QteRes).</summary>
public class ArticleStock
{
    public string AR_Ref { get; set; } = "";
    public decimal QteSto { get; set; }
    public decimal QteRes { get; set; }
}
