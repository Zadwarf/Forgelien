using System.Reflection;
using System.Text;
using Connector.Core;

namespace Connector.BackOffice;

/// <summary>
/// Export du diagnostic pour le support : date, poste, compte Windows, version du connecteur, et pour chaque contrôle
/// son résultat avec l'aide associée (code du catalogue, cause, correction). En texte ou en page HTML autonome.
/// </summary>
public static class DiagnosticExport
{
    public sealed record Context(string Company, DateTime Local, string Machine, string User, string Version);

    public static Context CurrentContext(string company) => new(
        company, DateTime.Now, Environment.MachineName, Environment.UserDomainName + "\\" + Environment.UserName,
        Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "?");

    private static string Label(DiagnosticStatus s) => s switch
    {
        DiagnosticStatus.Ok => "OK", DiagnosticStatus.Warning => "ATTENTION", _ => "ERREUR"
    };

    public static string ToText(Context ctx, IReadOnlyList<DiagnosticResult> results)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Forgelien – diagnostic de la société {ctx.Company}");
        sb.AppendLine($"Date : {ctx.Local:dd/MM/yyyy HH:mm}   Poste : {ctx.Machine}   Compte : {ctx.User}   Version : {ctx.Version}");
        sb.AppendLine(Summary(results));
        sb.AppendLine(new string('-', 100));
        foreach (var r in results)
        {
            sb.AppendLine($"[{Label(r.Status)}] {r.Check} : {r.Detail}");
            if (DiagnosticHints.For(r) is { } h)
            {
                sb.AppendLine($"    Code {h.Code} – cause probable : {h.Cause}");
                sb.AppendLine($"    À faire : {h.Fix}");
            }
        }
        sb.AppendLine(new string('-', 100));
        sb.AppendLine("Le détail de chaque code figure dans le catalogue des erreurs du guide (menu Aide > Guide d'utilisation).");
        return sb.ToString();
    }

    public static string Summary(IReadOnlyList<DiagnosticResult> results)
    {
        var errors = results.Count(r => r.Status == DiagnosticStatus.Error);
        var warnings = results.Count(r => r.Status == DiagnosticStatus.Warning);
        return errors > 0 ? $"{errors} problème(s) à corriger, {warnings} avertissement(s)."
            : warnings > 0 ? $"Aucune erreur, {warnings} avertissement(s)." : "Tout fonctionne.";
    }

    public static string ToHtml(Context ctx, IReadOnlyList<DiagnosticResult> results)
    {
        static string H(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        var sb = new StringBuilder();
        sb.Append("""
<!DOCTYPE html>
<html lang="fr"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>Forgelien – diagnostic</title>
<style>
  body { font-family: "Segoe UI", system-ui, sans-serif; margin: 24px; color: #1f2328; background: #f6f7f9; }
  h1 { font-size: 22px; margin: 0 0 4px; } .meta { color: #5b6470; font-size: 13px; margin-bottom: 6px; }
  .sum { font-weight: 600; margin: 10px 0 18px; }
  .row { background: #fff; border-left: 6px solid; border-radius: 6px; padding: 10px 14px; margin-bottom: 8px; box-shadow: 0 1px 2px rgba(0,0,0,.08); }
  .ok { border-color: #1f8f4e; } .warn { border-color: #e08a00; } .err { border-color: #c62828; }
  .check { font-weight: 600; } .tag { font-size: 11px; color: #fff; border-radius: 8px; padding: 1px 7px; margin-right: 8px; }
  .ok .tag { background: #1f8f4e; } .warn .tag { background: #e08a00; } .err .tag { background: #c62828; }
  .detail { margin-top: 3px; font-size: 13px; }
  .hint { margin-top: 8px; background: #fff8e6; border-radius: 6px; padding: 8px 10px; font-size: 13px; }
  .err .hint { background: #fdecec; } .hint b { display: inline-block; min-width: 105px; } code { font-size: 12px; }
</style></head><body>
""");
        sb.Append(Brand.HtmlHeader());
        sb.Append($"<h1>Diagnostic – {H(ctx.Company)}</h1>");
        sb.Append($"<div class=\"meta\">{ctx.Local:dd/MM/yyyy HH:mm} · poste {H(ctx.Machine)} · compte {H(ctx.User)} · Forgelien {H(ctx.Version)}</div>");
        sb.Append($"<div class=\"sum\">{H(Summary(results))}</div>");
        foreach (var r in results.OrderBy(r => r.Status == DiagnosticStatus.Error ? 0 : r.Status == DiagnosticStatus.Warning ? 1 : 2))
        {
            var css = r.Status switch { DiagnosticStatus.Ok => "ok", DiagnosticStatus.Warning => "warn", _ => "err" };
            sb.Append($"<div class=\"row {css}\"><div class=\"check\"><span class=\"tag\">{Label(r.Status)}</span>{H(r.Check)}</div>");
            sb.Append($"<div class=\"detail\">{H(r.Detail)}</div>");
            if (DiagnosticHints.For(r) is { } h)
                sb.Append($"<div class=\"hint\"><div><b>Code</b><code>{H(h.Code)}</code></div><div><b>Cause probable</b>{H(h.Cause)}</div><div><b>À faire</b>{H(h.Fix)}</div></div>");
            sb.Append("</div>");
        }
        sb.Append("<p class=\"meta\">Le détail de chaque code figure dans le catalogue des erreurs du guide d'utilisation.</p></body></html>");
        return sb.ToString();
    }
}
