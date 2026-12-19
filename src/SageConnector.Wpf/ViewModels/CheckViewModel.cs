using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using Connector.BackOffice;
using Microsoft.Win32;

namespace SageConnector.Wpf.ViewModels;

public sealed class FlowBlock(FlowCheck flow)
{
    public string Title { get; } = flow.Flow switch
    {
        "articles" => "Articles et stocks", "clients" => "Clients", "commandes" => "Commandes",
        "reglements" => "Règlements", "factures" => "Factures", _ => flow.Flow
    };
    public string Counts { get; } = $"{flow.Ok} traité(s) · {flow.Pending} en attente · {flow.Errors} en erreur";
    public string Last { get; } = flow.LastActivityUtc is { } t ? "Dernière activité : " + t.ToLocalTime().ToString("dd/MM HH:mm") : "Aucune activité";
    public Brush Background { get; } = CheckColors.Of(flow.State);
    /// <summary>Clignotement : nul (vert), lent (attente), rapide (erreur), en secondes par demi-cycle.</summary>
    public string State { get; } = flow.State.ToString();
}

public sealed class CheckRow(OrderCheckRow row)
{
    public string Order { get; } = row.Order;
    public string State { get; } = OrderCheckService.Label(row.State);
    public Brush Color { get; } = CheckColors.Of(row.State);
    public string Document { get; } = row.Document;
    public string Detail { get; } = row.Detail;
    public string Last { get; } = row.LastUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
    public int Attempts { get; } = row.Attempts;
    public CheckState Raw { get; } = row.State;
}

internal static class CheckColors
{
    private static readonly Brush Green = Frozen(0x1F, 0x8F, 0x4E), Orange = Frozen(0xE0, 0x8A, 0x00), Red = Frozen(0xC6, 0x28, 0x28);
    public static Brush Of(CheckState s) => s switch { CheckState.Ok => Green, CheckState.Pending => Orange, _ => Red };
    private static Brush Frozen(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }
}

/// <summary>
/// Écran « Contrôle des commandes » : un bloc par flux (vert : traité ; orange clignotant : en attente ; rouge clignotant
/// plus vite : en erreur), la liste des commandes avec leur pièce Sage, et les exports CSV et HTML.
/// </summary>
public sealed class CheckViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private CheckReport? _report;
    private string _period = "7 derniers jours";
    private string _filter = "Toutes";
    private string _summary = "";

    public CheckViewModel(MainViewModel main)
    {
        _main = main;
        RefreshCommand = new RelayCommand(_ => RefreshAsync(), _ => _main.SelectedCompany is not null);
        CsvCommand = new RelayCommand(_ => Export(csv: true), _ => _report is not null);
        HtmlCommand = new RelayCommand(_ => Export(csv: false), _ => _report is not null);
    }

    public ObservableCollection<FlowBlock> Blocks { get; } = new();
    public ObservableCollection<CheckRow> Rows { get; } = new();
    public string[] Periods { get; } = { "Dernières 24 heures", "7 derniers jours", "30 derniers jours", "90 derniers jours" };
    public string[] Filters { get; } = { "Toutes", "Traitées", "En attente", "En erreur", "En attente ou en erreur" };
    public RelayCommand RefreshCommand { get; }
    public RelayCommand CsvCommand { get; }
    public RelayCommand HtmlCommand { get; }

    public string Period { get => _period; set { if (Set(ref _period, value)) _ = RefreshAsync(); } }
    public string Filter { get => _filter; set { if (Set(ref _filter, value)) Fill(); } }
    public string Summary { get => _summary; set => Set(ref _summary, value); }

    private int Days => Period switch { "Dernières 24 heures" => 1, "30 derniers jours" => 30, "90 derniers jours" => 90, _ => 7 };

    public void CompanyChanged()
    {
        _report = null;
        Blocks.Clear();
        Rows.Clear();
        Summary = "";
        RefreshCommand.Refresh();
        CsvCommand.Refresh();
        HtmlCommand.Refresh();
    }

    public async Task RefreshAsync()
    {
        var company = _main.SelectedCompany;
        if (company is null) return;
        try
        {
            var service = new MonitorService(_main.StoreDirectory(), company);
            _report = await service.CheckAsync(Days, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Summary = "Contrôle impossible : " + ex.Message;
            return;
        }

        Blocks.Clear();
        foreach (var f in _report.Flows) Blocks.Add(new FlowBlock(f));
        Fill();
        CsvCommand.Refresh();
        HtmlCommand.Refresh();
    }

    private void Fill()
    {
        Rows.Clear();
        if (_report is null) return;
        IEnumerable<OrderCheckRow> rows = _report.Orders;
        rows = Filter switch
        {
            "Traitées" => rows.Where(r => r.State == CheckState.Ok),
            "En attente" => rows.Where(r => r.State == CheckState.Pending),
            "En erreur" => rows.Where(r => r.State == CheckState.Error),
            "En attente ou en erreur" => rows.Where(r => r.State != CheckState.Ok),
            _ => rows
        };
        foreach (var r in rows) Rows.Add(new CheckRow(r));
        var all = _report.Orders;
        Summary = $"{all.Count} commande(s) : {all.Count(o => o.State == CheckState.Ok)} traitée(s), " +
                  $"{all.Count(o => o.State == CheckState.Pending)} en attente, {all.Count(o => o.State == CheckState.Error)} en erreur.";
    }

    private void Export(bool csv)
    {
        if (_report is null) return;
        var stamp = DateTime.Now.ToString("yyyy-MM-dd_HHmm");
        var dialog = new SaveFileDialog
        {
            Title = csv ? "Exporter les commandes (CSV)" : "Récapitulatif HTML",
            FileName = $"SageConnector-{_report.Company}-{stamp}{(csv ? ".csv" : ".html")}",
            Filter = csv ? "Fichier CSV (*.csv)|*.csv" : "Page HTML (*.html)|*.html"
        };
        if (dialog.ShowDialog() != true) return;

        // L'export reprend le filtre affiché : on exporte ce que l'on voit.
        var visible = Rows.Select(r => r.Order).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var report = _report with { Orders = _report.Orders.Where(o => visible.Contains(o.Order)).ToList() };
        if (csv) OrderCheckService.WriteCsv(report, dialog.FileName);
        else
        {
            OrderCheckService.WriteHtml(report, dialog.FileName);
            Process.Start(new ProcessStartInfo(dialog.FileName) { UseShellExecute = true });
        }
        Summary = $"Exporté : {Path.GetFileName(dialog.FileName)}";
    }
}
