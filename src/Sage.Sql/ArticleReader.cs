using Dapper;
using Sage.Models;

namespace Sage.Sql;

public interface IArticleReader
{
    Task<IReadOnlyList<F_ARTICLE>> SearchAsync(ArticleQuery query, CancellationToken ct = default);
    Task<F_ARTICLE?> GetByRefAsync(string arRef, CancellationToken ct = default);
}

/// <summary>Lecture des articles Sage en SQL. Lecture seule : aucune écriture dans la base Sage.</summary>
public sealed class ArticleReader(ISageConnectionFactory connections) : IArticleReader
{
    /// <summary>
    /// Définition unique d'« article simple » : article standard, sans gamme.
    /// À valider sur une base réelle (AR_Type, AR_Nomencl, conditionnements) avant de s'y fier.
    /// </summary>
    public const string SimpleArticleFilter = "AR_Type = 0 AND AR_Gamme1 = 0 AND AR_Gamme2 = 0";

    public async Task<IReadOnlyList<F_ARTICLE>> SearchAsync(ArticleQuery query, CancellationToken ct = default)
    {
        var where = new List<string>();
        var parameters = new DynamicParameters();
        parameters.Add("max", Math.Clamp(query.MaxRows, 1, 1_000_000));

        if (query.SimplesOnly) where.Add(query.AllowGammes ? "AR_Type IN (0, 1)" : SimpleArticleFilter); // AR_Type 1 = article à gamme
        if (query.ExcludeSommeil) where.Add("AR_Sommeil = 0");
        if (query.PublieOnly) where.Add("AR_Publie = 1");

        if (!string.IsNullOrWhiteSpace(query.Text))
        {
            where.Add("(AR_Ref LIKE @text ESCAPE '\\' OR AR_Design LIKE @text ESCAPE '\\' OR AR_CodeBarre LIKE @text ESCAPE '\\')");
            parameters.Add("text", "%" + EscapeLike(query.Text.Trim()) + "%");
        }

        // SELECT * volontaire : Dapper ignore les colonnes absentes du POCO, ce qui rend la lecture
        // tolérante aux différences de version et aux colonnes ajoutées par les clients.
        var sql = "SELECT TOP (@max) * FROM F_ARTICLE"
                + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "")
                + " ORDER BY AR_Ref";

        await using var cn = connections.Create();
        await cn.OpenAsync(ct);
        var rows = await cn.QueryAsync<F_ARTICLE>(new CommandDefinition(sql, parameters, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<F_ARTICLE?> GetByRefAsync(string arRef, CancellationToken ct = default)
    {
        await using var cn = connections.Create();
        await cn.OpenAsync(ct);
        return await cn.QuerySingleOrDefaultAsync<F_ARTICLE>(
            new CommandDefinition("SELECT * FROM F_ARTICLE WHERE AR_Ref = @arRef", new { arRef }, cancellationToken: ct));
    }

    private static string EscapeLike(string s) =>
        s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[");
}
