using Dapper;
using Sage.Models;

namespace Sage.Sql;

/// <summary>Lecture du stock (F_ARTSTOCK) agrégé par article sur les dépôts retenus.</summary>
public sealed class StockReader(ISageConnectionFactory connections)
{
    /// <param name="depotNumbers">Dépôts à additionner (DE_No). Liste vide : tous les dépôts.</param>
    public async Task<Dictionary<string, ArticleStock>> GetByArticleAsync(IReadOnlyCollection<int> depotNumbers, CancellationToken ct = default)
    {
        var sql = "SELECT AR_Ref, SUM(AS_QteSto) AS QteSto, SUM(AS_QteRes) AS QteRes FROM F_ARTSTOCK"
                + (depotNumbers.Count > 0 ? " WHERE DE_No IN @depots" : "")
                + " GROUP BY AR_Ref";

        await using var cn = connections.Create();
        await cn.OpenAsync(ct);
        var rows = await cn.QueryAsync<ArticleStock>(new CommandDefinition(sql, new { depots = depotNumbers.ToArray() }, cancellationToken: ct));

        // Clé = référence nettoyée, sans tenir compte de la casse (cohérent avec le collation SQL de Sage).
        return rows.ToDictionary(r => r.AR_Ref.Trim(), StringComparer.OrdinalIgnoreCase);
    }
}
