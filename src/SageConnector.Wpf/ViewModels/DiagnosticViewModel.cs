using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using Connector.BackOffice;
using Microsoft.Win32;
using System.Windows.Media;
using Connector.Core;

namespace SageConnector.Wpf.ViewModels;

public sealed class DiagnosticRow(DiagnosticResult result)
{
    public string Icon { get; } = result.Status switch { DiagnosticStatus.Ok => "✔", DiagnosticStatus.Warning => "⚠", _ => "✖" };
    public Brush Color { get; } = result.Status switch
    {
        DiagnosticStatus.Ok => Brushes.SeaGreen,
        DiagnosticStatus.Warning => Brushes.DarkOrange,
        _ => Brushes.Firebrick
    };
    public string Check { get; } = result.Check;
    public string Detail { get; } = result.Detail;
    public DiagnosticResult Result { get; } = result;
    private readonly DiagnosticHint? _hint = DiagnosticHints.For(result);
    public bool HasHint => _hint is not null;
    public string Hint => _hint is null ? "" : $"À faire [{_hint.Code}] : {_hint.Fix}";
    public string HintCause => _hint?.Cause ?? "";
}

/// <summary>Écran « Diagnostic » : lance le contrôle de l'exécutable (Sage SQL, Objets métiers, boutique, correspondances) sans rien écrire.</summary>
public sealed class DiagnosticViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private string _summary = "Cliquez sur « Lancer le diagnostic ».";
    private bool _busy;

    public DiagnosticViewModel(MainViewModel main)
    {
        _main = main;
        RunCommand = new RelayCommand(_ => RunAsync(), _ => _main.SelectedCompany is not null);
        ExportCommand = new RelayCommand(_ => { Export(); return Task.CompletedTask; }, _ => Rows.Count > 0);
        GuideCommand = new RelayCommand(_ => { OpenGuide(); return Task.CompletedTask; });
        HintCommand = new RelayCommand(p => { if (p is DiagnosticRow r && DiagnosticHints.For(r.Result) is { } h) OpenGuide("err-" + h.Code); return Task.CompletedTask; });
    }

    public ObservableCollection<DiagnosticRow> Rows { get; } = new();
    public RelayCommand RunCommand { get; }
    public RelayCommand ExportCommand { get; }
    public RelayCommand GuideCommand { get; }
    public RelayCommand HintCommand { get; }
    public string Summary { get => _summary; set => Set(ref _summary, value); }
    public bool Busy { get => _busy; set => Set(ref _busy, value); }

    public void Clear()
    {
        Rows.Clear();
        Summary = "Cliquez sur « Lancer le diagnostic ».";
        RunCommand.Refresh();
    }

    public async Task RunAsync()
    {
        var company = _main.SelectedCompany;
        if (company is null) return;

        Rows.Clear();
        Busy = true;
        Summary = "Diagnostic en cours (connexions à Sage et à la boutique)...";
        try
        {
            var results = await _main.Host.DiagnoseAsync(company, CancellationToken.None);
            foreach (var r in results) Rows.Add(new DiagnosticRow(r));

            var errors = results.Count(r => r.Status == DiagnosticStatus.Error);
            var warnings = results.Count(r => r.Status == DiagnosticStatus.Warning);
            Summary = errors > 0 ? $"{errors} problème(s) à corriger, {warnings} avertissement(s)."
                : warnings > 0 ? $"Aucune erreur, {warnings} avertissement(s)."
                : "Tout fonctionne.";
        }
        catch (Exception ex)
        {
            Summary = "Diagnostic impossible : " + ex.Message;
        }
        finally
        {
            Busy = false;
            ExportCommand.Refresh();
        }
    }

    /// <summary>Enregistre le dernier diagnostic (page HTML ou texte) pour le support, avec date, poste, compte et version.</summary>
    private void Export()
    {
        var company = _main.SelectedCompany ?? "societe";
        var results = Rows.Select(r => r.Result).ToList();
        var dialog = new SaveFileDialog
        {
            Title = "Exporter le diagnostic",
            FileName = $"Diagnostic-{company}-{Environment.MachineName}-{DateTime.Now:yyyy-MM-dd_HHmm}.html",
            Filter = "Page HTML (*.html)|*.html|Texte (*.txt)|*.txt"
        };
        if (dialog.ShowDialog() != true) return;
        var ctx = DiagnosticExport.CurrentContext(company);
        var text = dialog.FileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
            ? DiagnosticExport.ToText(ctx, results) : DiagnosticExport.ToHtml(ctx, results);
        File.WriteAllText(dialog.FileName, text, new System.Text.UTF8Encoding(true));
        Process.Start(new ProcessStartInfo(dialog.FileName) { UseShellExecute = true });
        Summary = "Diagnostic exporté : " + Path.GetFileName(dialog.FileName);
    }

    /// <summary>Ouvre le guide d'utilisation (docs\Guide.html, installé avec le connecteur).</summary>
    public static void OpenGuide(string? anchor = null)
    {
        var guide = Path.Combine(AppContext.BaseDirectory, "docs", "Guide.html");
        if (!File.Exists(guide)) guide = Path.Combine(AppContext.BaseDirectory, "..", "docs", "Guide.html");
        if (!File.Exists(guide)) { System.Windows.MessageBox.Show("Guide introuvable : " + guide, "SageConnector"); return; }
        var uri = new Uri(Path.GetFullPath(guide)).AbsoluteUri + (anchor is null ? "" : "#" + anchor);
        Process.Start(new ProcessStartInfo("explorer.exe", "\"" + uri + "\"") { UseShellExecute = true });
    }
}
