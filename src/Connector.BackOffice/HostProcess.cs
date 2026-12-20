using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Connector.Core;

namespace Connector.BackOffice;

public sealed record HostRunResult(int ExitCode, string Output, string Error)
{
    /// <summary>Message lisible pour un code de sortie de l'exécutable.</summary>
    public string Describe() => ExitCode switch
    {
        0 => "Terminé sans erreur.",
        1 => "Terminé avec des erreurs (voir le journal).",
        2 => "Configuration ou arguments invalides.",
        3 => "Licence absente, invalide ou échue : aucun flux exécuté.",
        _ => $"Code de sortie {ExitCode}."
    };
}

/// <summary>
/// Lance l'exécutable du connecteur (Forgelien.exe) : l'interface ne contient aucune logique de synchronisation, et un
/// passage lancé depuis l'interface prend le même verrou et les mêmes garde-fous qu'un passage de la tâche planifiée.
/// </summary>
public sealed class HostProcess(string exePath, string configPath)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static IReadOnlyList<string> BuildArguments(string configPath, string company, IEnumerable<string>? flows, bool dryRun, bool diagnostic)
    {
        var args = new List<string> { "--config", configPath, "--company", company };
        if (diagnostic) { args.Add("--diagnostic"); args.Add("--json"); return args; }
        if (flows is not null) { args.Add("--flow"); args.Add(string.Join(",", flows)); }
        if (dryRun) args.Add("--dry-run");
        return args;
    }

    public async Task<IReadOnlyList<DiagnosticResult>> DiagnoseAsync(string company, CancellationToken ct)
    {
        var run = await RunAsync(BuildArguments(configPath, company, null, false, diagnostic: true), null, ct);
        return ParseDiagnostic(run);
    }

    /// <summary>Lit la sortie JSON de --diagnostic ; si elle est inexploitable (licence, configuration...), un seul résultat d'erreur reprend le message.</summary>
    public static IReadOnlyList<DiagnosticResult> ParseDiagnostic(HostRunResult run)
    {
        try
        {
            var results = JsonSerializer.Deserialize<List<DiagnosticResult>>(run.Output.Trim(), JsonOptions);
            if (results is not null) return results;
        }
        catch (JsonException) { /* sortie non JSON : traitée ci-dessous */ }

        var detail = string.IsNullOrWhiteSpace(run.Error) ? run.Describe() : run.Error.Trim();
        return new[] { new DiagnosticResult("Exécution du diagnostic", DiagnosticStatus.Error, detail) };
    }

    /// <summary>Crée dans Sage les éléments indispensables manquants (--create-prerequisites) ; résultats au format du diagnostic.</summary>
    public async Task<IReadOnlyList<DiagnosticResult>> CreatePrerequisitesAsync(string company, CancellationToken ct)
    {
        var run = await RunAsync(new[] { "--config", configPath, "--company", company, "--create-prerequisites", "--json" }, null, ct);
        return ParseDiagnostic(run);
    }

    /// <summary>État de la licence (--license-info) : lisible même si la configuration n'est pas encore complète.</summary>
    public Task<HostRunResult> LicenseInfoAsync(CancellationToken ct) =>
        RunAsync(new[] { "--config", configPath, "--license-info" }, null, ct);

    /// <summary>Lance un passage (ou une simulation) ; chaque ligne affichée par l'exécutable est transmise à onLine.</summary>
    public Task<HostRunResult> RunFlowsAsync(string company, IEnumerable<string>? flows, bool dryRun, Action<string>? onLine, CancellationToken ct) =>
        RunAsync(BuildArguments(configPath, company, flows, dryRun, diagnostic: false), onLine, ct);

    private async Task<HostRunResult> RunAsync(IReadOnlyList<string> arguments, Action<string>? onLine, CancellationToken ct)
    {
        if (!File.Exists(exePath))
            throw new FileNotFoundException($"Exécutable du connecteur introuvable : {exePath} (réglage HostPath de BackOffice.json).");

        var info = new ProcessStartInfo(exePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(exePath))!,
            // Forgelien.exe écrit en UTF-8 : sans cela, les accents arrivent avec la page de code de la console (é → ‚).
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        foreach (var a in arguments) info.ArgumentList.Add(a);

        using var process = new Process { StartInfo = info };
        var output = new System.Text.StringBuilder();
        var error = new System.Text.StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) { lock (output) output.AppendLine(e.Data); onLine?.Invoke(e.Data); } };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) { lock (error) error.AppendLine(e.Data); onLine?.Invoke(e.Data); } };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // Arrêt demandé : l'exécutable termine proprement l'élément en cours quand on lui coupe la sortie ; sinon on le tue.
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        return new HostRunResult(process.ExitCode, output.ToString(), error.ToString());
    }
}
