using System.Collections.ObjectModel;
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
    }

    public ObservableCollection<DiagnosticRow> Rows { get; } = new();
    public RelayCommand RunCommand { get; }
    public string Summary { get => _summary; set => Set(ref _summary, value); }
    public bool Busy { get => _busy; set => Set(ref _busy, value); }

    public void Clear()
    {
        Rows.Clear();
        Summary = "Cliquez sur « Lancer le diagnostic ».";
        RunCommand.Refresh();
    }

    private async Task RunAsync()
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
        }
    }
}
