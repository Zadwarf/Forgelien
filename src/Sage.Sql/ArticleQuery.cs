namespace Sage.Sql;

/// <summary>Critères de recherche d'articles dans Sage.</summary>
/// <param name="Text">Texte recherché dans la référence, la désignation ou le code-barres.</param>
/// <param name="SimplesOnly">Ne retourne que les articles simples (voir <see cref="ArticleReader.SimpleArticleFilter"/>).</param>
/// <param name="ExcludeSommeil">Exclut les articles en sommeil.</param>
/// <param name="PublieOnly">Ne retourne que les articles cochés « publié sur le site marchand ».</param>
/// <param name="MaxRows">Nombre maximum de lignes (borné entre 1 et 1 000 000).</param>
public sealed record ArticleQuery(
    string? Text = null,
    bool SimplesOnly = true,
    bool ExcludeSommeil = true,
    bool PublieOnly = false,
    int MaxRows = 1000);
