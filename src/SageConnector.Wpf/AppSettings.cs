using System.IO;
using System.Text.Json;

namespace SageConnector.Wpf;

/// <summary>Réglages de l'interface (BackOffice.json, à côté de l'exécutable). Les chemins relatifs partent du dossier de l'interface.</summary>
public sealed class AppSettings
{
    public string ConfigPath { get; set; } = "Config.json";
    public string HostPath { get; set; } = "SageConnector.exe";
    public int RefreshSeconds { get; set; } = 10;

    public static AppSettings Load()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "BackOffice.json");
        var settings = File.Exists(file)
            ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(file), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new AppSettings()
            : new AppSettings();
        settings.ConfigPath = Resolve(settings.ConfigPath);
        settings.HostPath = Resolve(settings.HostPath);
        if (settings.RefreshSeconds < 2) settings.RefreshSeconds = 2;
        return settings;
    }

    private static string Resolve(string path) =>
        Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, path));
}
