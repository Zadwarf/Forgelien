namespace Sage.Mapping;

/// <summary>Énuméré de gamme vendable d'un article (F_ARTENUMREF, F_ARTGAMME, P_GAMME, F_TARIFGAM, F_GAMSTOCK).</summary>
/// <param name="Reference">Référence énumérée Sage (AE_Ref), ou null.</param>
/// <param name="Price">Prix de la catégorie tarifaire pour cet énuméré, ou null (prix de l'article).</param>
public sealed record GammeVariant(
    int No1, int No2, string? Reference, string? Barcode, bool Sommeil,
    string Axis1, string Value1, string? Axis2, string? Value2,
    decimal? Price, decimal QteSto, decimal QteRes);

/// <summary>Conditionnement de vente d'un article (F_CONDITION, F_TARIFCOND).</summary>
/// <param name="Quantity">Nombre d'unités de stock dans le conditionnement (EC_Quantite).</param>
/// <param name="Price">Prix du conditionnement dans la catégorie tarifaire, ou null (prix unitaire × quantité).</param>
public sealed record ConditionVariant(int No, string Label, decimal Quantity, string? Reference, string? Barcode, decimal? Price);

/// <summary>Ce que Sage sait d'un article au-delà de F_ARTICLE, pour publier le bon prix, la bonne TVA et le bon stock.</summary>
/// <param name="VatRate">Taux de TVA (en %) de la catégorie comptable retenue.</param>
/// <param name="CategoryPrice">Prix de la catégorie tarifaire retenue (F_ARTCLIENT), s'il est défini.</param>
/// <param name="ComposedStock">Stock d'un article composé (nomenclature commerciale) calculé depuis ses composants.</param>
public sealed record ArticleExtras(
    decimal? VatRate = null,
    (decimal Price, bool IncludesTax)? CategoryPrice = null,
    decimal? ComposedStock = null,
    IReadOnlyList<GammeVariant>? Gammes = null,
    IReadOnlyList<ConditionVariant>? Conditions = null,
    ArticleLevy? Levy = null)
{
    public static readonly ArticleExtras None = new();
}

/// <summary>
/// Taxes annexes d'un article (taxes 2 et 3 de sa catégorie comptable : éco-contribution, taxe parafiscale...), soumises à TVA.
/// Sage les ajoute à la ligne ; la boutique ne les connaît pas, elles sont donc comprises dans le prix publié.
/// </summary>
/// <param name="Percent">Taux en % du prix HT (taxes au taux).</param>
/// <param name="PerUnit">Montant par unité vendue (taxes à la quantité).</param>
public sealed record ArticleLevy(decimal Percent, decimal PerUnit)
{
    /// <summary>Montant des taxes annexes pour un prix HT unitaire.</summary>
    public decimal On(decimal priceExclTax) => Math.Round(priceExclTax * Percent / 100m + PerUnit, 4);

    /// <summary>Prix HT hors taxes annexes, à partir d'un prix qui les comprend.</summary>
    public decimal Remove(decimal priceWithLevy) => (priceWithLevy - PerUnit) / (1m + Percent / 100m);
}
