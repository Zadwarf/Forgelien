using System.Collections.ObjectModel;
using Connector.BackOffice;

namespace Forgelien.Admin.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    private string? _selectedCompany;
    private string _status = "";

    public MainViewModel(AppSettings settings)
    {
        Settings = settings;
        Host = new HostProcess(settings.HostPath, settings.ConfigPath);
        Links = new LinksViewModel(this);
        Diagnostic = new DiagnosticViewModel(this);
        Monitor = new MonitorViewModel(this);
        Setup = new SetupViewModel(this);
        Check = new CheckViewModel(this);
        ReloadCommand = new RelayCommand(_ => Reload());
        Reload();
        _ = Setup.RefreshLicenseAsync();
        _ = Setup.RefreshTaskAsync();
    }

    public AppSettings Settings { get; }
    public HostProcess Host { get; }
    public ConfigEditor? Editor { get; private set; }
    public string ConfigPath => Settings.ConfigPath;

    public LinksViewModel Links { get; }
    public DiagnosticViewModel Diagnostic { get; }
    public MonitorViewModel Monitor { get; }
    public SetupViewModel Setup { get; }
    public CheckViewModel Check { get; }

    public ObservableCollection<string> Companies { get; } = new();
    public RelayCommand ReloadCommand { get; }

    public string? SelectedCompany
    {
        get => _selectedCompany;
        set
        {
            if (!Set(ref _selectedCompany, value)) return;
            Links.Load();
            Diagnostic.Clear();
            Monitor.CompanyChanged();
            Setup.Load();
            Check.CompanyChanged();
            _ = Check.RefreshAsync();
        }
    }

    public string Status { get => _status; set => Set(ref _status, value); }

    /// <summary>Version installée (numéro passé à la construction de l'installeur), affichée en bas de la fenêtre.</summary>
    public string VersionText { get; } = "Forgelien " + (System.Reflection.Assembly.GetEntryAssembly()?
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion.Split('+')[0] ?? "?");

    /// <summary>Dossier des bases SQLite de la société, d'après la configuration enregistrée.</summary>
    public string StoreDirectory()
    {
        var config = Connector.Core.Configuration.ConnectorConfig.Load(ConfigPath);
        return config.ResolveStoreDirectory(ConfigPath);
    }

    public void Reload()
    {
        var previous = SelectedCompany;
        try
        {
            Editor = ConfigEditor.Load(ConfigPath);
            Companies.Clear();
            foreach (var name in Editor.CompanyNames) Companies.Add(name);
            Status = $"Configuration lue : {ConfigPath}";
        }
        catch (Exception ex)
        {
            Editor = null;
            Companies.Clear();
            Status = "Configuration illisible : " + ex.Message;
        }

        _selectedCompany = null;   // force le rechargement des écrans même si le nom est identique
        SelectedCompany = previous is not null && Companies.Contains(previous) ? previous : Companies.FirstOrDefault();
        if (SelectedCompany is null) Setup.Load();
    }
}
