using Dapper;
using Sage.Models;

namespace Sage.Sql;

/// <summary>Lecture des clients (F_COMPTET, CT_Type = 0) en SQL, en lecture seule.</summary>
public sealed class CustomerReader(ISageConnectionFactory connections)
{
    /// <param name="sqlFilter">
    /// Condition SQL optionnelle venant de Config.json (écrite par l'administrateur, jamais d'une saisie externe),
    /// par exemple "CT_Num LIKE 'W%'".
    /// </param>
    public async Task<IReadOnlyList<F_COMPTET>> GetClientsAsync(string? sqlFilter, CancellationToken ct = default)
    {
        // Les clients sans e-mail ne sont pas lus : ils ne sont pas publiables, et en B2B ils sont nombreux
        // (le diagnostic de conformité les compte, le flux n'a pas à les signaler un par un).
        var sql = "SELECT * FROM F_COMPTET WHERE CT_Type = 0 AND CT_Sommeil = 0 "
                + "AND LTRIM(RTRIM(ISNULL(CT_EMail, ''))) <> ''"
                + (string.IsNullOrWhiteSpace(sqlFilter) ? "" : $" AND ({sqlFilter})")
                + " ORDER BY CT_Num";

        await using var cn = connections.Create();
        await cn.OpenAsync(ct);
        var rows = await cn.QueryAsync<F_COMPTET>(new CommandDefinition(sql, cancellationToken: ct));
        return rows.AsList();
    }
}
