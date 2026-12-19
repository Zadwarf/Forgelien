using Connector.Core;
using Connector.Store.Sqlite;

namespace Connector.BackOffice;

/// <summary>État d'un flux, d'après le journal.</summary>
public sealed record FlowStatus(string Flow, DateTime? LastActivityUtc, int ErrorsLast24h, int WarningsLast24h);

/// <summary>Vue d'ensemble d'une société pour le tableau de bord.</summary>
public sealed record CompanySnapshot(
    string Company,
    IReadOnlyList<FlowStatus> Flows,
    int RetryCount,
    int ActionRequiredCount,
    int OrdersImported,
    bool Locked);

/// <summary>
/// Suivi des flux d'une société à partir de sa base SQLite (journal, correspondances, file de réessai).
/// Lecture seule, sauf « réessayer maintenant ». Peut tourner pendant qu'un passage est en cours.
/// </summary>
public sealed class MonitorService
{
    private readonly SqliteStore _store;
    private readonly string _lockPath;

    public string Company { get; }

    /// <summary>Même valeurs que OrderImportFlow (CustomerDecisionEntity, CreateCustomerDecision, IgnoreDecision).</summary>
    public const string CustomerDecisionEntity = "customer-decision";
    public const string CreateCustomerDecision = "*CREER*";
    public const string IgnoreDecision = "*IGNORER*";

    public MonitorService(string storeDirectory, string company)
    {
        Company = company;
        Directory.CreateDirectory(storeDirectory);
        _store = new SqliteStore(StorePaths.Database(storeDirectory, company), company);
        _lockPath = StorePaths.Lock(storeDirectory, company);
    }

    public async Task<CompanySnapshot> SnapshotAsync(IEnumerable<string> flows, CancellationToken ct)
    {
        var recent = await _store.ListJournalAsync(null, null, 2000, ct);
        var since = DateTime.UtcNow.AddHours(-24);

        var statuses = flows.Select(f =>
        {
            var rows = recent.Where(r => string.Equals(r.Flow, f, StringComparison.OrdinalIgnoreCase)).ToList();
            return new FlowStatus(
                f,
                rows.Count == 0 ? null : rows.Max(r => r.Utc),
                rows.Count(r => r.Utc >= since && r.Level == JournalLevel.Error),
                rows.Count(r => r.Utc >= since && r.Level == JournalLevel.Warning));
        }).ToList();

        var queue = await _store.ListAllRetriesAsync(ct);
        var counts = await _store.CountMapByEntityAsync(ct);
        return new CompanySnapshot(
            Company, statuses, queue.Count, queue.Count(e => e.ActionRequired),
            counts.TryGetValue("order", out var n) ? n : 0, IsRunning());
    }

    public Task<IReadOnlyList<RetryEntry>> RetryQueueAsync(CancellationToken ct) => _store.ListAllRetriesAsync(ct);

    public Task<IReadOnlyList<JournalRow>> JournalAsync(string? flow, JournalLevel? minLevel, int max, CancellationToken ct) =>
        _store.ListJournalAsync(flow, minLevel, max, ct);

    /// <summary>Contrôle des commandes et des flux sur les derniers jours (écran « Contrôle des commandes », exports CSV et HTML).</summary>
    public async Task<CheckReport> CheckAsync(int days, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var journal = await _store.ListJournalAsync(null, null, 50_000, ct);
        var retries = await _store.ListAllRetriesAsync(ct);
        return OrderCheckService.Build(Company, journal, retries, now.AddDays(-Math.Max(1, days)), now);
    }

    /// <summary>La commande sera reprise au prochain passage, sans attendre son délai.</summary>
    public Task RetryNowAsync(RetryEntry entry, CancellationToken ct) => _store.RetryNowAsync(entry.Platform, entry.Flow, entry.Key, ct);

    /// <summary>
    /// Décision pour une commande en attente faute de client connu : un numéro client Sage existant (rattachement),
    /// « créer » ou « ignorer ». Prise en compte au prochain passage, qui reprend la commande aussitôt.
    /// </summary>
    public async Task SetCustomerDecisionAsync(RetryEntry entry, string decision, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(decision)) throw new ArgumentException("Indiquez le numéro du client Sage.");
        await _store.SaveAsync(new MapEntry(entry.Platform, CustomerDecisionEntity,
            entry.Key, entry.Key, decision.Trim().ToUpperInvariant(), DateTime.UtcNow), ct);
        await _store.RetryNowAsync(entry.Platform, entry.Flow, entry.Key, ct);
    }

    /// <summary>Vrai si un passage est en cours pour cette société (le fichier de verrou est tenu ouvert par l'exécutable).</summary>
    public bool IsRunning()
    {
        if (!File.Exists(_lockPath)) return false;
        try
        {
            using var _ = new FileStream(_lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }
}
