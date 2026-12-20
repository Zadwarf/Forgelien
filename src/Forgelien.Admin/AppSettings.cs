using System.IO;
using System.Text.Json;

namespace Forgelien.Admin;

/// <summary>Réglages de l'interface (BackOffice.json, à côté de l'exécutable). Les chemins relatifs partent du dossier de l'interface.</summary>
public sealed class AppSettings
{
    public string ConfigPath { get; set; } = "Config.json";
    public string HostPath { get; set; } = "Forgelien.exe";
    public int RefreshSeconds { get; set; } = 10;

    public static AppSettings Load()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "BackOffice.json");
        var settings = File.Exists(file)
            ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(file), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new AppSettings()
            : new AppSettings();
        settings.ConfigPath = Resolve(settings.ConfigPath);
        settings.HostPath = Resolve(settings.HostPath);
        // Installation antérieure au renommage : BackOffice.json conservé pointe encore vers SageConnector.exe.
        if (!File.Exists(settings.HostPath) && Path.GetFileName(settings.HostPath).Equals("SageConnector.exe", StringComparison.OrdinalIgnoreCase))
            settings.HostPath = Path.Combine(Path.GetDirectoryName(settings.HostPath) ?? AppContext.BaseDirectory, "Forgelien.exe");
        if (settings.RefreshSeconds < 2) settings.RefreshSeconds = 2;
        return settings;
    }

    private static string Resolve(string path) =>
        Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, path));
}
