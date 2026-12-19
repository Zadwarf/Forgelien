using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Connector.Licensing;

/// <summary>
/// Une émission de licence, telle que l'outil de l'émetteur l'a enregistrée. Une ligne par émission : un contrat
/// renouvelé chaque mois a donc plusieurs lignes, la plus récente fait foi.
/// </summary>
/// <param name="MonthlyPriceExclTax">Prix mensuel HT facturé pour ce contrat (facultatif, sert au chiffre d'affaires du tableau).</param>
public sealed record LicenseIssue(
    string LicenseId,
    string Customer,
    string[] Companies,
    string[] Plugins,
    DateTime IssuedUtc,
    DateTime ValidFromUtc,
    DateTime ValidUntilUtc,
    int GraceDays,
    decimal? MonthlyPriceExclTax = null,
    string? Note = null)
{
    public LicensePayload ToPayload() => new(LicenseId, Customer, Companies, Plugins, IssuedUtc, ValidUntilUtc, GraceDays);
}

/// <summary>État d'un contrat à une date : sa dernière émission et ce qu'elle donne.</summary>
public sealed record ContractStatus(LicenseIssue Latest, LicenseState State, int DaysLeft, int IssueCount, DateTime FirstIssuedUtc);

public sealed record RegistrySummary(
    DateTime AtUtc,
    IReadOnlyList<ContractStatus> Contracts,
    int Active,
    int InGrace,
    int Expired,
    int ExpiringWithin30Days,
    decimal MonthlyRecurringRevenue,
    IReadOnlyDictionary<string, int> ActiveByPlugin,
    IReadOnlyList<(string Month, int Issues, decimal Revenue)> ByMonth);

/// <summary>
/// Registre local des licences émises (fichier JSON Lines, à côté de la clé privée de l'émetteur). Rien n'est envoyé
/// nulle part : le registre ne voit que ce que l'émetteur a émis, pas ce qui tourne réellement chez les clients.
/// </summary>
public static class LicenseRegistry
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static void Append(string path, LicenseIssue issue)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.AppendAllText(path, JsonSerializer.Serialize(issue, Json) + "\n", new UTF8Encoding(false));
    }

    public static IReadOnlyList<LicenseIssue> Load(string path)
    {
        if (!File.Exists(path)) return Array.Empty<LicenseIssue>();
        var list = new List<LicenseIssue>();
        var n = 0;
        foreach (var line in File.ReadLines(path))
        {
            n++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                list.Add(JsonSerializer.Deserialize<LicenseIssue>(line, Json) ?? throw new InvalidDataException("ligne vide"));
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"registre {path}, ligne {n} illisible : {ex.Message}");
            }
        }
        return list;
    }

    public static RegistrySummary Summarize(IReadOnlyList<LicenseIssue> issues, DateTime nowUtc)
    {
        var contracts = issues
            .GroupBy(i => i.LicenseId, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var latest = g.OrderBy(i => i.ValidUntilUtc).ThenBy(i => i.IssuedUtc).Last();
                var decision = LicenseChecker.CheckPeriod(latest.ToPayload(), nowUtc);
                // Une horloge « antérieure à l'émission » n'a pas de sens ici (c'est nous qui émettons) : licence future = valide.
                var state = decision.State == LicenseState.Invalid ? LicenseState.Valid : decision.State;
                return new ContractStatus(latest, state, decision.DaysLeft, g.Count(), g.Min(i => i.IssuedUtc));
            })
            .OrderBy(c => c.State).ThenBy(c => c.Latest.ValidUntilUtc).ThenBy(c => c.Latest.Customer)
            .ToList();

        var running = contracts.Where(c => c.State is LicenseState.Valid or LicenseState.Grace).ToList();
        var byPlugin = running
            .SelectMany(c => c.Latest.Plugins.Select(p => p == "*" ? "toutes" : p.ToLowerInvariant()))
            .GroupBy(p => p).OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
            .ToDictionary(g => g.Key, g => g.Count());

        var byMonth = issues
            .GroupBy(i => i.IssuedUtc.ToString("yyyy-MM", CultureInfo.InvariantCulture))
            .OrderBy(g => g.Key)
            .Select(g => (g.Key, g.Count(), g.Sum(i => (i.MonthlyPriceExclTax ?? 0m) * Months(i))))
            .ToList();

        return new RegistrySummary(
            nowUtc, contracts,
            Active: contracts.Count(c => c.State == LicenseState.Valid),
            InGrace: contracts.Count(c => c.State == LicenseState.Grace),
            Expired: contracts.Count(c => c.State == LicenseState.Expired),
            ExpiringWithin30Days: contracts.Count(c => c.State == LicenseState.Valid && c.Latest.ValidUntilUtc <= nowUtc.AddDays(30)),
            MonthlyRecurringRevenue: running.Sum(c => c.Latest.MonthlyPriceExclTax ?? 0m),
            byPlugin, byMonth);
    }

    /// <summary>Nombre de mois facturés par une émission (période arrondie au mois le plus proche, au moins 1).</summary>
    public static int Months(LicenseIssue i) =>
        Math.Max(1, (int)Math.Round((i.ValidUntilUtc - i.ValidFromUtc).TotalDays / 30.44, MidpointRounding.AwayFromZero));

    /// <summary>Tableau de suivi autonome (un fichier HTML, sans dépendance ni accès réseau).</summary>
    public static string ToHtml(RegistrySummary s)
    {
        var fr = CultureInfo.GetCultureInfo("fr-FR");
        // Échappement minimal (garde les accents lisibles dans la source du fichier).
        string E(string? v) => (v ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        string Money(decimal v) => v.ToString("#,##0.00 €", fr);
        string Label(LicenseState st) => st switch
        {
            LicenseState.Valid => "<span class=\"tag ok\">active</span>",
            LicenseState.Grace => "<span class=\"tag warn\">tolérance</span>",
            _ => "<span class=\"tag ko\">échue</span>"
        };

        var sb = new StringBuilder();
        sb.Append($$"""
            <!DOCTYPE html>
            <html lang="fr"><head><meta charset="utf-8"><title>Suivi des licences SageConnector</title>
            <style>
              body{font-family:Segoe UI,Arial,sans-serif;margin:24px;color:#1d2433;background:#f6f7f9}
              h1{font-size:20px;margin:0 0 4px} .sub{color:#667085;margin-bottom:20px}
              .kpis{display:flex;gap:12px;flex-wrap:wrap;margin-bottom:24px}
              .kpi{background:#fff;border:1px solid #e4e7ec;border-radius:8px;padding:12px 16px;min-width:140px}
              .kpi b{display:block;font-size:24px} .kpi span{color:#667085;font-size:13px}
              table{border-collapse:collapse;width:100%;background:#fff;border:1px solid #e4e7ec;margin-bottom:24px}
              th,td{text-align:left;padding:8px 10px;border-bottom:1px solid #eef0f3;font-size:13px} th{background:#f0f2f5}
              td.n{text-align:right} h2{font-size:15px;margin:8px 0}
              .tag{padding:2px 8px;border-radius:10px;font-size:12px} .ok{background:#dcfae6;color:#067647}
              .warn{background:#fef0c7;color:#93370d} .ko{background:#fee4e2;color:#b42318}
            </style></head><body>
            <h1>Suivi des licences SageConnector</h1>
            <div class="sub">Au {{s.AtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm", fr)}}, d'après le registre des licences émises (ce qui a été émis, pas ce qui tourne chez les clients).</div>
            <div class="kpis">
              <div class="kpi"><b>{{s.Active}}</b><span>licences actives</span></div>
              <div class="kpi"><b>{{s.InGrace}}</b><span>en tolérance (à relancer)</span></div>
              <div class="kpi"><b>{{s.ExpiringWithin30Days}}</b><span>échéance sous 30 jours</span></div>
              <div class="kpi"><b>{{s.Expired}}</b><span>échues</span></div>
              <div class="kpi"><b>{{s.Contracts.Count}}</b><span>clients au total</span></div>
              <div class="kpi"><b>{{Money(s.MonthlyRecurringRevenue)}}</b><span>revenu mensuel HT (actives + tolérance)</span></div>
            </div>
            <h2>Contrats</h2>
            <table><tr><th>Contrat</th><th>Client</th><th>État</th><th>Valable jusqu'au</th><th>Jours restants</th><th>Boutiques</th><th>Sociétés</th><th>Prix mensuel HT</th><th>Client depuis</th><th>Émissions</th></tr>
            """);
        foreach (var c in s.Contracts)
        {
            var l = c.Latest;
            sb.Append($"<tr><td>{E(l.LicenseId)}</td><td>{E(l.Customer)}</td><td>{Label(c.State)}</td>" +
                      $"<td>{l.ValidUntilUtc.ToString("dd/MM/yyyy", fr)}</td><td class=\"n\">{(c.State == LicenseState.Expired ? "" : c.DaysLeft.ToString(fr))}</td>" +
                      $"<td>{E(string.Join(", ", l.Plugins))}</td><td>{E(string.Join(", ", l.Companies))}</td>" +
                      $"<td class=\"n\">{(l.MonthlyPriceExclTax is { } p ? Money(p) : "")}</td><td>{c.FirstIssuedUtc.ToString("dd/MM/yyyy", fr)}</td><td class=\"n\">{c.IssueCount}</td></tr>\n");
        }
        sb.Append("</table>\n<h2>Licences actives par boutique</h2>\n<table><tr><th>Boutique</th><th>Licences</th></tr>\n");
        foreach (var (plugin, count) in s.ActiveByPlugin)
            sb.Append($"<tr><td>{E(plugin)}</td><td class=\"n\">{count}</td></tr>\n");
        sb.Append("</table>\n<h2>Émissions par mois</h2>\n<table><tr><th>Mois</th><th>Licences émises</th><th>Montant HT facturé</th></tr>\n");
        foreach (var (month, count, revenue) in s.ByMonth)
            sb.Append($"<tr><td>{month}</td><td class=\"n\">{count}</td><td class=\"n\">{Money(revenue)}</td></tr>\n");
        sb.Append("</table>\n</body></html>\n");
        return sb.ToString();
    }
}
