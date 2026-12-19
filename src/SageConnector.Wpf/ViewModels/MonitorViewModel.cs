using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Connector.BackOffice;
using Connector.Core;

namespace SageConnector.Wpf.ViewModels;

public sealed record FlowRow(string Flow, string LastActivity, int Errors, int Warnings);

public sealed class RetryRow(RetryEntry entry)
{
    public RetryEntry Entry { get; } = entry;
    public string Order => entry.Key;
    public int Attempts => entry.Attempts;
    public string Reason => entry.Reason;
    public string State => entry.ActionRequired ? "ACTION REQUISE" : "En réessai";
    public string Since => entry.FirstUtc.ToLocalTime().ToString("g");
    public string Next => entry.NextUtc <= DateTime.UtcNow ? "au prochain passage" : entry.NextUtc.ToLocalTime().ToString("g");
}

public sealed record JournalLine(string When, string Flow, string Level, string Key, string Message);

/// <summary>Écran « Suivi des flux » : état par flux, commandes à corriger (file de réessai), journal, et lancement manuel d'un passage.</summary>
public sealed class MonitorViewModel : ObservableObject
{
    private static readonly string[] AllFlows = { "clients", "articles", "commandes", "reglements", "factures" };
    private const string AllLabel = "Tous";

    private readonly MainViewModel _main;
    private readonly DispatcherTimer _timer = new();
    private MonitorService? _service;
    private string _summary = "";
    private string _flowFilter = AllLabel;
    private string _levelFilter = AllLabel;
    private RetryRow? _selectedRetry;
    private bool _running;
    private string _output = "";
    private bool _refreshing;

    public MonitorViewModel(MainViewModel main)
    {
        _main = main;
        RefreshCommand = new RelayCommand(_ => RefreshAsync());
        RetryNowCommand = new RelayCommand(_ => RetryNowAsync(), _ => SelectedRetry is not null);
        LinkCustomerCommand = new RelayCommand(_ => DecideAsync(LinkCustomer, $"rattachée au client {LinkCustomer.Trim().ToUpperInvariant()}"), _ => SelectedRetry is not null);
        CreateCustomerCommand = new RelayCommand(_ => DecideAsync(MonitorService.CreateCustomerDecision, "le client sera créé dans Sage"), _ => SelectedRetry is not null);
        IgnoreOrderCommand = new RelayCommand(_ => DecideAsync(MonitorService.IgnoreDecision, "ignorée (ne sera pas importée)"), _ => SelectedRetry is not null);
        SimulateCommand = new RelayCommand(_ => RunAsync(dryRun: true), _ => _main.SelectedCompany is not null && !Running);
        RunCommand = new RelayCommand(_ => RunAsync(dryRun: false), _ => _main.SelectedCompany is not null && !Running);

        _timer.Interval = TimeSpan.FromSeconds(main.Settings.RefreshSeconds);
        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();
    }

    public ObservableCollection<FlowRow> Flows { get; } = new();
    public ObservableCollection<RetryRow> Retries { get; } = new();
    public ObservableCollection<JournalLine> Journal { get; } = new();
    public string[] FlowFilters { get; } = new[] { AllLabel }.Concat(AllFlows).ToArray();
    public string[] LevelFilters { get; } = { AllLabel, "Avertissements et erreurs", "Erreurs" };

    public RelayCommand RefreshCommand { get; }
    public RelayCommand RetryNowCommand { get; }
    public RelayCommand LinkCustomerCommand { get; }
    public RelayCommand CreateCustomerCommand { get; }
    public RelayCommand IgnoreOrderCommand { get; }
    private string _linkCustomer = "";
    public string LinkCustomer { get => _linkCustomer; set => Set(ref _linkCustomer, value); }
    public RelayCommand SimulateCommand { get; }
    public RelayCommand RunCommand { get; }

    public string Summary { get => _summary; set => Set(ref _summary, value); }
    public string Output { get => _output; set => Set(ref _output, value); }
    public bool Running { get => _running; private set { if (Set(ref _running, value)) { SimulateCommand.Refresh(); RunCommand.Refresh(); } } }

    public string FlowFilter { get => _flowFilter; set { if (Set(ref _flowFilter, value)) _ = RefreshAsync(); } }
    public string LevelFilter { get => _levelFilter; set { if (Set(ref _levelFilter, value)) _ = RefreshAsync(); } }

    public RetryRow? SelectedRetry
    {
        get => _selectedRetry;
        set { if (Set(ref _selectedRetry, value)) foreach (var c in new[] { RetryNowCommand, LinkCustomerCommand, CreateCustomerCommand, IgnoreOrderCommand }) c.Refresh(); }
    }

    public void CompanyChanged()
    {
        _service = null;
        Flows.Clear(); Retries.Clear(); Journal.Clear();
        Output = "";
        var company = _main.SelectedCompany;
        if (company is null) { Summary = ""; return; }

        try { _service = new MonitorService(_main.StoreDirectory(), company); }
        catch (Exception ex) { Summary = "Suivi indisponible : " + ex.Message; return; }
        _ = RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        var service = _service;
        if (service is null || _refreshing) return;
        _refreshing = true;
        try
        {
            var ct = CancellationToken.None;
            var snapshot = await service.SnapshotAsync(AllFlows, ct);
            var queue = await service.RetryQueueAsync(ct);
            var minLevel = LevelFilter switch { "Erreurs" => JournalLevel.Error, "Avertissements et erreurs" => JournalLevel.Warning, _ => (JournalLevel?)null };
            var journal = await service.JournalAsync(FlowFilter == AllLabel ? null : FlowFilter, minLevel, 300, ct);

            var selectedKey = SelectedRetry?.Entry.Key;
            Flows.Clear();
            foreach (var f in snapshot.Flows)
                Flows.Add(new FlowRow(f.Flow, f.LastActivityUtc is { } d ? d.ToLocalTime().ToString("g") : "jamais", f.ErrorsLast24h, f.WarningsLast24h));

            Retries.Clear();
            foreach (var e in queue) Retries.Add(new RetryRow(e));
            SelectedRetry = Retries.FirstOrDefault(r => r.Entry.Key == selectedKey);

            Journal.Clear();
            foreach (var j in journal)
                Journal.Add(new JournalLine(j.Utc.ToLocalTime().ToString("g"), j.Flow, j.Level.ToString(), j.Key, j.Message));

            Running = snapshot.Locked || _hostRunning;
            Summary = $"{snapshot.OrdersImported} commande(s) importée(s) au total · "
                      + (snapshot.RetryCount == 0 ? "aucune commande à corriger" : $"{snapshot.RetryCount} commande(s) à corriger dont {snapshot.ActionRequiredCount} nécessitant une action")
                      + (snapshot.Locked ? " · passage en cours" : "")
                      + $" · actualisé à {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            Summary = "Lecture du suivi impossible : " + ex.Message;
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>Commande en attente faute de client connu : rattacher à un client Sage, créer le client, ou ignorer la commande.</summary>
    private async Task DecideAsync(string decision, string done)
    {
        if (_service is null || SelectedRetry is null) return;
        if (string.IsNullOrWhiteSpace(decision)) { Output += "Saisissez le numéro du client Sage à rattacher.\n"; return; }
        var order = SelectedRetry.Order;
        await _service.SetCustomerDecisionAsync(SelectedRetry.Entry, decision, CancellationToken.None);
        Output += $"Commande {order} : {done} au prochain passage (« Lancer maintenant » pour l'immédiat).\n";
        LinkCustomer = "";
        await RefreshAsync();
    }

    private async Task RetryNowAsync()
    {
        if (_service is null || SelectedRetry is null) return;
        await _service.RetryNowAsync(SelectedRetry.Entry, CancellationToken.None);
        Output += $"Commande {SelectedRetry.Order} : sera reprise au prochain passage (lancez « Lancer maintenant » pour l'immédiat).\n";
        await RefreshAsync();
    }

    private bool _hostRunning;

    private async Task RunAsync(bool dryRun)
    {
        var company = _main.SelectedCompany;
        if (company is null) return;

        if (!dryRun)
        {
            var answer = MessageBox.Show(
                $"Lancer maintenant un passage réel pour « {company} » ?\nLes commandes seront créées dans Sage.",
                "SageConnector", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;
        }

        Output = dryRun ? "Simulation (aucune écriture)...\n" : "Passage réel...\n";
        _hostRunning = true;
        Running = true;
        var text = new StringBuilder(Output);
        try
        {
            var result = await _main.Host.RunFlowsAsync(company, null, dryRun,
                line => Application.Current.Dispatcher.Invoke(() => { text.AppendLine(line); Output = text.ToString(); }),
                CancellationToken.None);
            text.AppendLine().AppendLine(result.Describe());
            Output = text.ToString();
        }
        catch (Exception ex)
        {
            Output = text + Environment.NewLine + "Lancement impossible : " + ex.Message;
        }
        finally
        {
            _hostRunning = false;
            Running = false;
            await RefreshAsync();
        }
    }
}
