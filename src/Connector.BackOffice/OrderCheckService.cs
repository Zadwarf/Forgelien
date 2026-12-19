using System.Globalization;
using System.Text;
using Connector.Core;
using Connector.Store.Sqlite;

namespace Connector.BackOffice;

public enum CheckState { Ok, Pending, Error }

/// <summary>Une commande vue par l'écran de contrôle : son dernier état connu.</summary>
public sealed record OrderCheckRow(string Order, CheckState State, string Document, string Detail, DateTime LastUtc, int Attempts);

/// <summary>Bilan d'un flux sur la période : éléments traités, en attente, en erreur.</summary>
public sealed record FlowCheck(string Flow, CheckState State, int Ok, int Pending, int Errors, DateTime? LastActivityUtc);

public sealed record CheckReport(string Company, DateTime FromUtc, DateTime GeneratedUtc, IReadOnlyList<FlowCheck> Flows, IReadOnlyList<OrderCheckRow> Orders);

/// <summary>
/// Contrôle visuel des commandes et des flux pour le client : à partir du journal et de la file de réessai de la société,
/// état de chaque commande (importée, en attente, en erreur) et de chaque flux, exportable en CSV et en récapitulatif HTML.
/// </summary>
public static class OrderCheckService
{
    public static readonly string[] Flows = { "articles", "clients", "commandes", "reglements", "factures" };
    private const string OrderFlow = "commandes";

    public static CheckReport Build(string company, IReadOnlyList<JournalRow> journal, IReadOnlyList<RetryEntry> retries, DateTime fromUtc, DateTime nowUtc)
    {
        var recent = journal.Where(j => j.Utc >= fromUtc).ToList();

        // ---- Commandes : dernier événement de chaque commande, la file de réessai l'emporte (attente ou erreur).
        var orders = new Dictionary<string, OrderCheckRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in recent.Where(j => j.Flow == OrderFlow && j.Key != "" && !j.Message.StartsWith("[simulation]")).OrderBy(j => j.Utc))
        {
            var state = row.Level switch
            {
                JournalLevel.Error => CheckState.Error,
                JournalLevel.Warning => orders.TryGetValue(row.Key, out var prev) && prev.State == CheckState.Ok ? CheckState.Ok : CheckState.Pending,
                _ => CheckState.Ok
            };
            var document = DocumentOf(row.Message) ?? (orders.TryGetValue(row.Key, out var p) ? p.Document : "");
            // Une ligne d'information sans pièce (simulation...) ne fait pas passer une erreur au vert.
            if (row.Level == JournalLevel.Info && document == "" && orders.TryGetValue(row.Key, out var before)) state = before.State;
            orders[row.Key] = new OrderCheckRow(row.Key, state, document, row.Message, row.Utc, 0);
        }
        foreach (var r in retries.Where(r => r.Flow == OrderFlow))
        {
            orders.TryGetValue(r.Key, out var known);
            orders[r.Key] = new OrderCheckRow(r.Key, r.ActionRequired ? CheckState.Error : CheckState.Pending,
                known?.Document ?? "", r.Reason, r.LastUtc, r.Attempts);
        }

        // ---- Flux : erreurs et attentes sur la période ; commandes comptées une fois chacune.
        var flows = new List<FlowCheck>();
        foreach (var flow in Flows)
        {
            var rows = recent.Where(j => j.Flow == flow).ToList();
            int ok, pending, errors;
            if (flow == OrderFlow)
            {
                ok = orders.Values.Count(o => o.State == CheckState.Ok);
                pending = orders.Values.Count(o => o.State == CheckState.Pending);
                errors = orders.Values.Count(o => o.State == CheckState.Error);
            }
            else
            {
                var queued = retries.Where(r => r.Flow == flow).ToList();
                ok = rows.Count(r => r.Level == JournalLevel.Info);
                pending = rows.Count(r => r.Level == JournalLevel.Warning) + queued.Count(q => !q.ActionRequired);
                errors = rows.Count(r => r.Level == JournalLevel.Error) + queued.Count(q => q.ActionRequired);
            }
            var state = errors > 0 ? CheckState.Error : pending > 0 ? CheckState.Pending : CheckState.Ok;
            flows.Add(new FlowCheck(flow, state, ok, pending, errors, rows.Count == 0 ? null : rows.Max(r => r.Utc)));
        }

        var list = orders.Values.OrderBy(o => o.State == CheckState.Error ? 0 : o.State == CheckState.Pending ? 1 : 2)
            .ThenByDescending(o => o.LastUtc).ToList();
        return new CheckReport(company, fromUtc, nowUtc, flows, list);
    }

    /// <summary>Numéro de pièce Sage cité par le journal (« pièce BC00012 »), ou null.</summary>
    public static string? DocumentOf(string message)
    {
        var i = message.IndexOf("pièce ", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;
        var rest = message[(i + 6)..];
        var end = rest.IndexOfAny(new[] { ' ', ')', '.', ',', ';', ':' });
        var number = end < 0 ? rest : rest[..end];
        return number.Length == 0 ? null : number;
    }

    public static string Label(CheckState state) => state switch
    {
        CheckState.Ok => "Traitée",
        CheckState.Pending => "En attente",
        _ => "En erreur"
    };

    // ---- Export CSV (Excel en français : séparateur « ; », UTF-8 avec BOM) ------------------------

    public static string ToCsv(CheckReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Commande;État;Pièce Sage;Détail;Dernier événement;Essais");
        foreach (var o in report.Orders)
            sb.AppendLine(string.Join(";", Csv(o.Order), Csv(Label(o.State)), Csv(o.Document), Csv(o.Detail),
                Csv(o.LastUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)), o.Attempts.ToString(CultureInfo.InvariantCulture)));
        return sb.ToString();
    }

    public static void WriteCsv(CheckReport report, string path) =>
        File.WriteAllText(path, ToCsv(report), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

    private static string Csv(string value)
    {
        var v = value.Replace("\r", " ").Replace("\n", " ");
        return v.IndexOfAny(new[] { ';', '"' }) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }

    // ---- Récapitulatif HTML (blocs de couleur : vert fixe, orange clignotant, rouge clignotant plus vite) ---------

    public static string ToHtml(CheckReport report)
    {
        static string H(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        static string Css(CheckState s) => s switch { CheckState.Ok => "ok", CheckState.Pending => "wait", _ => "err" };
        static string FlowLabel(string f) => f switch
        {
            "articles" => "Articles et stocks", "clients" => "Clients", "commandes" => "Commandes",
            "reglements" => "Règlements", "factures" => "Factures", _ => f
        };

        var sb = new StringBuilder();
        sb.Append("""
<!DOCTYPE html>
<html lang="fr"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>Forgelien – contrôle des flux</title>
<style>
  body { font-family: "Segoe UI", system-ui, sans-serif; margin: 24px; color: #1f2328; background: #f6f7f9; }
  h1 { font-size: 22px; margin: 0 0 4px; } .sub { color: #5b6470; margin-bottom: 20px; }
  .blocks { display: grid; grid-template-columns: repeat(auto-fill, minmax(190px, 1fr)); gap: 12px; margin-bottom: 26px; }
  .block { border-radius: 10px; padding: 14px 16px; color: #fff; box-shadow: 0 1px 3px rgba(0,0,0,.15); }
  .block h2 { font-size: 15px; margin: 0 0 6px; } .block .n { font-size: 13px; line-height: 1.5; } .block .t { font-size: 12px; opacity: .85; margin-top: 6px; }
  .ok { background: #1f8f4e; } .wait { background: #e08a00; } .err { background: #c62828; }
  .block.wait { animation: blink 1.6s ease-in-out infinite; } .block.err { animation: blink .6s ease-in-out infinite; }
  @keyframes blink { 50% { opacity: .35; } }
  @media (prefers-reduced-motion: reduce) { .block.wait, .block.err { animation: none; } }
  table { border-collapse: collapse; width: 100%; background: #fff; border-radius: 8px; overflow: hidden; font-size: 13px; }
  th, td { text-align: left; padding: 8px 10px; border-bottom: 1px solid #e6e8eb; vertical-align: top; }
  th { background: #eef0f3; font-weight: 600; }
  .pill { display: inline-block; padding: 2px 8px; border-radius: 10px; color: #fff; font-size: 12px; white-space: nowrap; }
  .legend { font-size: 12px; color: #5b6470; margin: -14px 0 18px; }
</style></head><body>
""");
        sb.Append(Brand.HtmlHeader());
        sb.Append($"<h1>Contrôle des flux – {H(report.Company)}</h1>");
        sb.Append($"<div class=\"sub\">Période du {report.FromUtc.ToLocalTime():dd/MM/yyyy HH:mm} au {report.GeneratedUtc.ToLocalTime():dd/MM/yyyy HH:mm}</div>");
        sb.Append("<div class=\"blocks\">");
        foreach (var f in report.Flows)
        {
            sb.Append($"<div class=\"block {Css(f.State)}\"><h2>{H(FlowLabel(f.Flow))}</h2>");
            sb.Append($"<div class=\"n\">{f.Ok} traité(s) · {f.Pending} en attente · {f.Errors} en erreur</div>");
            sb.Append($"<div class=\"t\">{(f.LastActivityUtc is { } t ? "Dernière activité : " + t.ToLocalTime().ToString("dd/MM HH:mm") : "Aucune activité sur la période")}</div></div>");
        }
        sb.Append("</div><div class=\"legend\">Vert : tout est traité · orange clignotant : en attente · rouge clignotant : en erreur, à corriger.</div>");

        sb.Append("<table><thead><tr><th>Commande</th><th>État</th><th>Pièce Sage</th><th>Détail</th><th>Dernier événement</th><th>Essais</th></tr></thead><tbody>");
        if (report.Orders.Count == 0) sb.Append("<tr><td colspan=\"6\">Aucune commande sur la période.</td></tr>");
        foreach (var o in report.Orders)
            sb.Append($"<tr><td>{H(o.Order)}</td><td><span class=\"pill {Css(o.State)}\">{Label(o.State)}</span></td><td>{H(o.Document)}</td>" +
                      $"<td>{H(o.Detail)}</td><td>{o.LastUtc.ToLocalTime():dd/MM/yyyy HH:mm}</td><td>{o.Attempts}</td></tr>");
        sb.Append("</tbody></table></body></html>");
        return sb.ToString();
    }

    public static void WriteHtml(CheckReport report, string path) =>
        File.WriteAllText(path, ToHtml(report), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
}
