using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Connector.BackOffice;

/// <summary>État de la tâche planifiée du connecteur, tel que l'affiche l'écran « Mise en service ».</summary>
public sealed record ScheduledTaskState(bool Exists, string State, string User, string Interval, string LastRun, string LastResult, string NextRun)
{
    public bool Enabled => Exists && !string.Equals(State, "Disabled", StringComparison.OrdinalIgnoreCase);

    public string Describe()
    {
        if (!Exists) return "Tâche planifiée absente : relancez l'installeur pour la créer (il demande le compte Windows et son mot de passe).";
        var state = State switch { "Disabled" => "désactivée", "Ready" => "activée", "Running" => "en cours d'exécution", _ => State };
        var result = LastResult switch { "" => "", "0" => " (terminé sans erreur)", "267011" => " (jamais lancée)", "1" => " (erreurs, voir le journal)", "3" => " (licence absente ou échue)", _ => $" (code {LastResult})" };
        return $"Tâche « {ScheduledTaskService.TaskName} » {state}, toutes les {Interval}, sous le compte {User}.\n"
             + $"Dernier passage : {(LastRun == "" ? "jamais" : LastRun + result)}. Prochain : {(NextRun == "" || !Enabled ? "—" : NextRun)}.";
    }
}

/// <summary>
/// Pilotage de la tâche planifiée « SageConnector » créée par l'installeur : lecture de l'état, activation, désactivation,
/// lancement immédiat. Passe par PowerShell (module ScheduledTasks) ; si Windows refuse faute de droits, l'opération est
/// relancée avec une demande d'élévation (fenêtre de contrôle de compte d'utilisateur).
/// </summary>
public sealed class ScheduledTaskService
{
    public const string TaskName = "SageConnector";

    public async Task<ScheduledTaskState> GetStateAsync(CancellationToken ct)
    {
        const string script =
            "$t = Get-ScheduledTask -TaskName '" + TaskName + "' -ErrorAction SilentlyContinue; " +
            "if (-not $t) { '{\"Exists\":false}'; exit 0 }; " +
            "$i = $t | Get-ScheduledTaskInfo; " +
            "$rep = [string]$t.Triggers[0].Repetition.Interval; " +
            "$fmt = { param($d) if ($d -and $d.Year -gt 2000) { $d.ToString('dd/MM/yyyy HH:mm') } else { '' } }; " +
            "[pscustomobject]@{ Exists = $true; State = [string]$t.State; User = [string]$t.Principal.UserId; Interval = $rep; " +
            "LastRun = (& $fmt $i.LastRunTime); LastResult = [string]$i.LastTaskResult; NextRun = (& $fmt $i.NextRunTime) } | ConvertTo-Json -Compress";

        var (code, output, error) = await RunPowerShellAsync(script, ct);
        if (code != 0) throw new InvalidOperationException("Lecture de la tâche planifiée impossible : " + error.Trim());

        using var doc = JsonDocument.Parse(output.Trim());
        var r = doc.RootElement;
        string S(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        if (!r.GetProperty("Exists").GetBoolean()) return new ScheduledTaskState(false, "", "", "", "", "", "");
        return new ScheduledTaskState(true, S("State"), S("User"), Interval(S("Interval")), S("LastRun"), S("LastResult"), S("NextRun"));
    }

    public Task EnableAsync(CancellationToken ct) => ChangeAsync($"Enable-ScheduledTask -TaskName '{TaskName}' | Out-Null", ct);
    public Task DisableAsync(CancellationToken ct) => ChangeAsync($"Disable-ScheduledTask -TaskName '{TaskName}' | Out-Null", ct);
    public Task RunNowAsync(CancellationToken ct) => ChangeAsync($"Start-ScheduledTask -TaskName '{TaskName}'", ct);

    /// <summary>Intervalle ISO 8601 de la répétition (PT10M, PT1H...) en texte lisible.</summary>
    public static string Interval(string iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "(sans répétition)";
        try
        {
            var span = System.Xml.XmlConvert.ToTimeSpan(iso);
            return span.TotalMinutes < 60 ? $"{span.TotalMinutes:0} minutes" : span.TotalHours == 1 ? "heure" : $"{span.TotalHours:0.#} heures";
        }
        catch (FormatException) { return iso; }
    }

    private static async Task ChangeAsync(string command, CancellationToken ct)
    {
        var (code, _, error) = await RunPowerShellAsync(command + "; exit 0", ct);
        if (code == 0 && string.IsNullOrWhiteSpace(error)) return;

        // Tâche créée par un administrateur : Windows demande l'élévation pour la modifier.
        var info = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };
        foreach (var a in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", command + "; if (-not $?) { exit 1 }" }) info.ArgumentList.Add(a);
        try
        {
            using var process = Process.Start(info) ?? throw new InvalidOperationException("PowerShell n'a pas pu être lancé.");
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0) throw new InvalidOperationException("Windows a refusé l'opération sur la tâche planifiée : " + error.Trim());
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException("Opération annulée : les droits administrateur sont nécessaires pour modifier la tâche planifiée.");
        }
    }

    private static async Task<(int Code, string Output, string Error)> RunPowerShellAsync(string command, CancellationToken ct)
    {
        var info = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", command }) info.ArgumentList.Add(a);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("PowerShell n'a pas pu être lancé.");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return (process.ExitCode, await output, await error);
    }
}
