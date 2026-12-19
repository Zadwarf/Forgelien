using System.Globalization;
using Connector.Core;
using Microsoft.Data.Sqlite;

namespace Connector.Store.Sqlite;

/// <summary>Une ligne du journal, pour l'affichage.</summary>
public sealed record JournalRow(DateTime Utc, string Flow, JournalLevel Level, string Key, string Message);

/// <summary>
/// Base SQLite d'une société : table de correspondance SageId ↔ identifiant boutique (idempotence)
/// et journal des opérations. Un fichier par société, hors de la base Sage.
/// </summary>
public sealed class SqliteStore : IIdMap, IJournal, IRetryStore
{
    private readonly string _connectionString;
    private readonly string _company;
    private readonly int _retentionDays;

    public SqliteStore(string path, string company, int journalRetentionDays = 90)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
        _company = company;
        _retentionDays = journalRetentionDays;
        Initialize();
    }

    private void Initialize()
    {
        using var cn = Open();
        Execute(cn, """
            CREATE TABLE IF NOT EXISTS IdMap (
                Platform   TEXT NOT NULL,
                Entity     TEXT NOT NULL,
                SageId     TEXT NOT NULL,
                ExternalId TEXT NOT NULL,
                Hash       TEXT NULL,
                UpdatedUtc TEXT NOT NULL,
                PRIMARY KEY (Platform, Entity, SageId)
            );
            CREATE INDEX IF NOT EXISTS IX_IdMap_External ON IdMap (Platform, Entity, ExternalId);

            CREATE TABLE IF NOT EXISTS Journal (
                Id      INTEGER PRIMARY KEY AUTOINCREMENT,
                Utc     TEXT NOT NULL,
                Company TEXT NOT NULL,
                Flow    TEXT NOT NULL,
                Level   TEXT NOT NULL,
                Key     TEXT NOT NULL,
                Message TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_Journal_Utc ON Journal (Utc);

            CREATE TABLE IF NOT EXISTS Retry (
                Platform       TEXT NOT NULL,
                Flow           TEXT NOT NULL,
                Key            TEXT NOT NULL,
                ExternalId     TEXT NOT NULL,
                Attempts       INTEGER NOT NULL,
                Reason         TEXT NOT NULL,
                FirstUtc       TEXT NOT NULL,
                LastUtc        TEXT NOT NULL,
                NextUtc        TEXT NOT NULL,
                ActionRequired INTEGER NOT NULL,
                PRIMARY KEY (Platform, Flow, Key)
            );
            """);

        // Purge du journal ancien (la table de correspondance, elle, n'est jamais purgée).
        using var purge = cn.CreateCommand();
        purge.CommandText = "DELETE FROM Journal WHERE Utc < @limit";
        purge.Parameters.AddWithValue("@limit", DateTime.UtcNow.AddDays(-_retentionDays).ToString("o", CultureInfo.InvariantCulture));
        purge.ExecuteNonQuery();
    }

    // ---- IIdMap ------------------------------------------------------------------------------

    public Task<MapEntry?> GetBySageIdAsync(string platform, string entity, string sageId, CancellationToken ct) =>
        QueryOneAsync("WHERE Platform = @p AND Entity = @e AND SageId = @id", platform, entity, sageId, ct);

    public Task<MapEntry?> GetByExternalIdAsync(string platform, string entity, string externalId, CancellationToken ct) =>
        QueryOneAsync("WHERE Platform = @p AND Entity = @e AND ExternalId = @id", platform, entity, externalId, ct);

    private async Task<MapEntry?> QueryOneAsync(string where, string platform, string entity, string id, CancellationToken ct)
    {
        await using var cn = Open();
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = "SELECT Platform, Entity, SageId, ExternalId, Hash, UpdatedUtc FROM IdMap " + where + " LIMIT 1";
        cmd.Parameters.AddWithValue("@p", platform);
        cmd.Parameters.AddWithValue("@e", entity);
        cmd.Parameters.AddWithValue("@id", id);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;

        return new MapEntry(
            reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            DateTime.Parse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
    }

    public async Task SaveAsync(MapEntry entry, CancellationToken ct)
    {
        await using var cn = Open();
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO IdMap (Platform, Entity, SageId, ExternalId, Hash, UpdatedUtc)
            VALUES (@p, @e, @s, @x, @h, @u)
            ON CONFLICT (Platform, Entity, SageId) DO UPDATE SET
                ExternalId = excluded.ExternalId,
                Hash = excluded.Hash,
                UpdatedUtc = excluded.UpdatedUtc
            """;
        cmd.Parameters.AddWithValue("@p", entry.Platform);
        cmd.Parameters.AddWithValue("@e", entry.Entity);
        cmd.Parameters.AddWithValue("@s", entry.SageId);
        cmd.Parameters.AddWithValue("@x", entry.ExternalId);
        cmd.Parameters.AddWithValue("@h", (object?)entry.Hash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@u", entry.UpdatedUtc.ToString("o", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<MapEntry>> ListAsync(string platform, string entity, string? hash, int max, CancellationToken ct)
    {
        await using var cn = Open();
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = "SELECT Platform, Entity, SageId, ExternalId, Hash, UpdatedUtc FROM IdMap WHERE Platform = @p AND Entity = @e"
                          + (hash is null ? "" : " AND Hash = @h") + " ORDER BY UpdatedUtc LIMIT @m";
        cmd.Parameters.AddWithValue("@p", platform);
        cmd.Parameters.AddWithValue("@e", entity);
        if (hash is not null) cmd.Parameters.AddWithValue("@h", hash);
        cmd.Parameters.AddWithValue("@m", max);

        var list = new List<MapEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(new MapEntry(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                DateTime.Parse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        return list;
    }

    // ---- IJournal ----------------------------------------------------------------------------

    public void Write(JournalLevel level, string flow, string key, string message)
    {
        using var cn = Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = "INSERT INTO Journal (Utc, Company, Flow, Level, Key, Message) VALUES (@u, @c, @f, @l, @k, @m)";
        cmd.Parameters.AddWithValue("@u", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@c", _company);
        cmd.Parameters.AddWithValue("@f", flow);
        cmd.Parameters.AddWithValue("@l", level.ToString());
        cmd.Parameters.AddWithValue("@k", key);
        cmd.Parameters.AddWithValue("@m", message);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Lecture du journal pour l'interface : du plus récent au plus ancien.</summary>
    public async Task<IReadOnlyList<JournalRow>> ListJournalAsync(string? flow, JournalLevel? minLevel, int max, CancellationToken ct)
    {
        await using var cn = Open();
        await using var cmd = cn.CreateCommand();
        var where = new List<string>();
        if (flow is not null) { where.Add("Flow = @f"); cmd.Parameters.AddWithValue("@f", flow); }
        if (minLevel is { } lv)
        {
            var levels = Enum.GetValues<JournalLevel>().Where(l => l >= lv).Select(l => "'" + l + "'");
            where.Add("Level IN (" + string.Join(",", levels) + ")");
        }
        cmd.CommandText = "SELECT Utc, Flow, Level, Key, Message FROM Journal"
                          + (where.Count == 0 ? "" : " WHERE " + string.Join(" AND ", where))
                          + " ORDER BY Id DESC LIMIT @m";
        cmd.Parameters.AddWithValue("@m", max);

        var list = new List<JournalRow>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(new JournalRow(
                DateTime.Parse(reader.GetString(0), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                reader.GetString(1), Enum.Parse<JournalLevel>(reader.GetString(2)), reader.GetString(3), reader.GetString(4)));
        return list;
    }

    /// <summary>Nombre d'entrées de correspondance par entité (pour le tableau de bord).</summary>
    public async Task<IReadOnlyDictionary<string, int>> CountMapByEntityAsync(CancellationToken ct)
    {
        await using var cn = Open();
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = "SELECT Entity, COUNT(*) FROM IdMap GROUP BY Entity";
        var result = new Dictionary<string, int>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result[reader.GetString(0)] = reader.GetInt32(1);
        return result;
    }

    // ---- IRetryStore -------------------------------------------------------------------------

    public async Task<RetryEntry?> GetAsync(string platform, string flow, string key, CancellationToken ct)
    {
        var list = await QueryRetryAsync("WHERE Platform = @p AND Flow = @f AND Key = @k", platform, flow, key, ct);
        return list.Count == 0 ? null : list[0];
    }

    public Task<IReadOnlyList<RetryEntry>> ListAsync(string platform, string flow, CancellationToken ct) =>
        QueryRetryAsync("WHERE Platform = @p AND Flow = @f ORDER BY FirstUtc", platform, flow, null, ct);

    /// <summary>Toute la file (toutes plateformes et flux), pour l'interface.</summary>
    public Task<IReadOnlyList<RetryEntry>> ListAllRetriesAsync(CancellationToken ct) =>
        QueryRetryAsync("ORDER BY ActionRequired DESC, FirstUtc", null, null, null, ct);

    private async Task<IReadOnlyList<RetryEntry>> QueryRetryAsync(string where, string? platform, string? flow, string? key, CancellationToken ct)
    {
        await using var cn = Open();
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = "SELECT Platform, Flow, Key, ExternalId, Attempts, Reason, FirstUtc, LastUtc, NextUtc, ActionRequired FROM Retry " + where;
        if (platform is not null) cmd.Parameters.AddWithValue("@p", platform);
        if (flow is not null) cmd.Parameters.AddWithValue("@f", flow);
        if (key is not null) cmd.Parameters.AddWithValue("@k", key);

        var list = new List<RetryEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(new RetryEntry(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4), reader.GetString(5),
                ParseUtc(reader.GetString(6)), ParseUtc(reader.GetString(7)), ParseUtc(reader.GetString(8)), reader.GetInt32(9) != 0));
        return list;
    }

    public async Task SaveAsync(RetryEntry e, CancellationToken ct)
    {
        await using var cn = Open();
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Retry (Platform, Flow, Key, ExternalId, Attempts, Reason, FirstUtc, LastUtc, NextUtc, ActionRequired)
            VALUES (@p, @f, @k, @x, @a, @r, @first, @last, @next, @act)
            ON CONFLICT (Platform, Flow, Key) DO UPDATE SET
                ExternalId = excluded.ExternalId, Attempts = excluded.Attempts, Reason = excluded.Reason,
                LastUtc = excluded.LastUtc, NextUtc = excluded.NextUtc, ActionRequired = excluded.ActionRequired
            """;
        cmd.Parameters.AddWithValue("@p", e.Platform);
        cmd.Parameters.AddWithValue("@f", e.Flow);
        cmd.Parameters.AddWithValue("@k", e.Key);
        cmd.Parameters.AddWithValue("@x", e.ExternalId);
        cmd.Parameters.AddWithValue("@a", e.Attempts);
        cmd.Parameters.AddWithValue("@r", e.Reason);
        cmd.Parameters.AddWithValue("@first", e.FirstUtc.ToString("o", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@last", e.LastUtc.ToString("o", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@next", e.NextUtc.ToString("o", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@act", e.ActionRequired ? 1 : 0);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task RemoveAsync(string platform, string flow, string key, CancellationToken ct)
    {
        await using var cn = Open();
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = "DELETE FROM Retry WHERE Platform = @p AND Flow = @f AND Key = @k";
        cmd.Parameters.AddWithValue("@p", platform);
        cmd.Parameters.AddWithValue("@f", flow);
        cmd.Parameters.AddWithValue("@k", key);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Remet une commande à réessayer immédiatement (bouton « Réessayer maintenant » de l'interface).</summary>
    public async Task RetryNowAsync(string platform, string flow, string key, CancellationToken ct)
    {
        await using var cn = Open();
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = "UPDATE Retry SET NextUtc = @now WHERE Platform = @p AND Flow = @f AND Key = @k";
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@p", platform);
        cmd.Parameters.AddWithValue("@f", flow);
        cmd.Parameters.AddWithValue("@k", key);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static DateTime ParseUtc(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    // ---- Technique ---------------------------------------------------------------------------

    private SqliteConnection Open()
    {
        var cn = new SqliteConnection(_connectionString);
        cn.Open();
        return cn;
    }

    private static void Execute(SqliteConnection cn, string sql)
    {
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
