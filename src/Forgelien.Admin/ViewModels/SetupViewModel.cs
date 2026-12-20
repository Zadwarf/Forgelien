using Connector.Core;
using Connector.Core.Configuration;
using System.Collections.ObjectModel;
using System.Data.Common;
using System.IO;
using System.Windows.Media;
using Connector.BackOffice;
using Microsoft.Win32;

namespace Forgelien.Admin.ViewModels;

/// <summary>
/// Écran « Mise en service » : tout ce qu'il faut pour démarrer chez un client sans ouvrir un fichier. 1. la licence,
/// 2. la société et ses connexions (Sage et boutique), 3. le test de connexion et le contrôle des prérequis,
/// 4. la synchronisation automatique (tâche planifiée).
/// </summary>
public sealed class SetupViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly ScheduledTaskService _task = new();

    private string _licenseState = "État de la licence non lu.";
    private Brush _licenseColor = Brushes.Gray;
    private string _newCompanyName = "";
    private string _newShopType = "woocommerce";
    private string _message = "";
    private string _taskState = "État de la tâche non lu.";
    private bool _taskEnabled;

    // Champs de la société sélectionnée
    private string _sqlServer = "", _sqlDatabase = "", _sqlUser = "", _sqlPassword = "", _sqlRaw = "";
    private string _maePath = "", _gcmPath = "", _sageUser = "", _sagePassword = "";
    private string _shopType = "", _shopUrl = "", _shopKey = "", _shopSecret = "";
    private string _webCustomer = "", _shippingArticle = "";
    private string _clientMode = "", _b2bDetection = "", _souche = "", _compteCollectif = "";
    private bool _guestsOnWeb, _createConsumers, _b2bEnabled, _createBusinesses;
    private bool _sqlIsReference;

    public SetupViewModel(MainViewModel main)
    {
        _main = main;
        bool HasCompany(object? _) => _main.Editor is not null && _main.SelectedCompany is not null;

        ImportLicenseCommand = new RelayCommand(_ => ImportLicenseAsync());
        RefreshLicenseCommand = new RelayCommand(_ => RefreshLicenseAsync());
        AddCompanyCommand = new RelayCommand(_ => AddCompany());
        RemoveCompanyCommand = new RelayCommand(_ => RemoveCompany(), HasCompany);
        BrowseMaeCommand = new RelayCommand(_ => Browse(isMae: true), HasCompany);
        BrowseGcmCommand = new RelayCommand(_ => Browse(isMae: false), HasCompany);
        SaveCommand = new RelayCommand(_ => Save(), HasCompany);
        TestCommand = new RelayCommand(_ => TestAsync(), HasCompany);
        CreateMissingCommand = new RelayCommand(_ => CreateMissingAsync(), HasCompany);
        RefreshTaskCommand = new RelayCommand(_ => RefreshTaskAsync());
        EnableTaskCommand = new RelayCommand(_ => ChangeTaskAsync(() => _task.EnableAsync(CancellationToken.None), "Synchronisation automatique activée."));
        DisableTaskCommand = new RelayCommand(_ => ChangeTaskAsync(() => _task.DisableAsync(CancellationToken.None), "Synchronisation automatique désactivée."));
        RunTaskCommand = new RelayCommand(_ => ChangeTaskAsync(() => _task.RunNowAsync(CancellationToken.None), "Passage lancé : suivez-le dans l'onglet « Suivi des flux »."));
    }

    public DiagnosticViewModel Diagnostic => _main.Diagnostic;

    public RelayCommand ImportLicenseCommand { get; }
    public RelayCommand RefreshLicenseCommand { get; }
    public RelayCommand AddCompanyCommand { get; }
    public RelayCommand RemoveCompanyCommand { get; }
    public RelayCommand BrowseMaeCommand { get; }
    public RelayCommand BrowseGcmCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand TestCommand { get; }
    public RelayCommand CreateMissingCommand { get; }
    public RelayCommand RefreshTaskCommand { get; }
    public RelayCommand EnableTaskCommand { get; }
    public RelayCommand DisableTaskCommand { get; }
    public RelayCommand RunTaskCommand { get; }

    public string[] ShopTypes { get; } = { "woocommerce", "shopify" };

    public string LicenseState { get => _licenseState; set => Set(ref _licenseState, value); }
    public Brush LicenseColor { get => _licenseColor; set => Set(ref _licenseColor, value); }
    public string NewCompanyName { get => _newCompanyName; set => Set(ref _newCompanyName, value); }
    public string NewShopType { get => _newShopType; set => Set(ref _newShopType, value); }
    public string Message { get => _message; set => Set(ref _message, value); }
    public string TaskState { get => _taskState; set => Set(ref _taskState, value); }
    public bool TaskEnabled { get => _taskEnabled; set => Set(ref _taskEnabled, value); }

    public string SqlServer { get => _sqlServer; set => Set(ref _sqlServer, value); }
    public string SqlDatabase { get => _sqlDatabase; set => Set(ref _sqlDatabase, value); }
    public string SqlUser { get => _sqlUser; set => Set(ref _sqlUser, value); }
    public string SqlPassword { get => _sqlPassword; set => Set(ref _sqlPassword, value); }
    public string MaePath { get => _maePath; set => Set(ref _maePath, value); }
    public string GcmPath { get => _gcmPath; set => Set(ref _gcmPath, value); }
    public string SageUser { get => _sageUser; set => Set(ref _sageUser, value); }
    public string SagePassword { get => _sagePassword; set => Set(ref _sagePassword, value); }
    public string ShopType { get => _shopType; private set { Set(ref _shopType, value); Raise(nameof(IsShopify)); Raise(nameof(ShopUrlLabel)); Raise(nameof(ShopKeyLabel)); } }
    public string ShopUrl { get => _shopUrl; set => Set(ref _shopUrl, value); }
    public string ShopKey { get => _shopKey; set => Set(ref _shopKey, value); }
    public string ShopSecret { get => _shopSecret; set => Set(ref _shopSecret, value); }
    public string WebCustomer { get => _webCustomer; set => Set(ref _webCustomer, value); }
    public string ShippingArticle { get => _shippingArticle; set => Set(ref _shippingArticle, value); }

    public string[] ClientModes { get; } = { GenericMode, PerAccountMode };
    public string[] B2BDetections { get; } = { "SIRET", "SIRET ou n° de TVA", "SIRET, n° de TVA ou raison sociale" };
    private const string GenericMode = "Client générique (un seul client Sage)";
    private const string PerAccountMode = "Un client Sage par compte boutique";
    public string ClientMode { get => _clientMode; set { Set(ref _clientMode, value); Raise(nameof(IsPerAccount)); } }
    public bool IsPerAccount => ClientMode == PerAccountMode;
    public bool GuestsOnWeb { get => _guestsOnWeb; set => Set(ref _guestsOnWeb, value); }
    public bool CreateConsumers { get => _createConsumers; set => Set(ref _createConsumers, value); }
    public bool B2BEnabled { get => _b2bEnabled; set => Set(ref _b2bEnabled, value); }
    public string B2BDetection { get => _b2bDetection; set => Set(ref _b2bDetection, value); }
    public bool CreateBusinesses { get => _createBusinesses; set => Set(ref _createBusinesses, value); }
    public string Souche { get => _souche; set => Set(ref _souche, value); }
    public string CompteCollectif { get => _compteCollectif; set => Set(ref _compteCollectif, value); }

    // Articles : variantes, catégorie tarifaire publiée, retrait des articles plus publiés, références jamais publiées.
    private bool _publishVariants = true, _unpublishRemoved = true;
    private string _catTarif = "0", _excludedRefs = "";
    public bool PublishVariants { get => _publishVariants; set => Set(ref _publishVariants, value); }
    public bool UnpublishRemoved { get => _unpublishRemoved; set => Set(ref _unpublishRemoved, value); }
    public string CatTarif { get => _catTarif; set => Set(ref _catTarif, value); }
    public string ExcludedRefs { get => _excludedRefs; set => Set(ref _excludedRefs, value); }

    private static readonly string[] DetectionValues = { "Siret", "SiretOuTva", "SiretTvaOuSociete" };

    public bool IsShopify => string.Equals(ShopType, "shopify", StringComparison.OrdinalIgnoreCase);
    public string ShopUrlLabel => IsShopify ? "Domaine (xxx.myshopify.com)" : "Adresse du site";
    public string ShopKeyLabel => IsShopify ? "Jeton d'accès Admin API" : "Clé client (ck_...)";

    /// <summary>La connexion SQL est une référence (« env:NOM ») : les champs serveur et base ne l'affichent pas, elle est conservée.</summary>
    public bool SqlIsReference { get => _sqlIsReference; private set { Set(ref _sqlIsReference, value); Raise(nameof(SqlReferenceNote)); } }
    public string SqlReferenceNote => SqlIsReference
        ? $"Connexion SQL lue dans la variable « {_sqlRaw[4..]} » : laissez les champs vides pour la conserver."
        : "Laissez l'identifiant vide pour une authentification Windows (compte de la tâche planifiée).";

    // ---- Chargement --------------------------------------------------------------------------------

    public void Load()
    {
        Message = "";
        var editor = _main.Editor;
        var company = _main.SelectedCompany;
        if (editor is null || company is null)
        {
            SqlServer = SqlDatabase = SqlUser = SqlPassword = MaePath = GcmPath = SageUser = SagePassword = "";
            ShopType = ShopUrl = ShopKey = ShopSecret = WebCustomer = ShippingArticle = "";
            SqlIsReference = false;
            RefreshCommands();
            return;
        }

        string Sage(string key) => editor.GetValue(company, ConfigEditor.Referential, key);
        string Shop(string key) => editor.GetValue(company, ConfigEditor.Shop, key);

        _sqlRaw = Sage("SqlConnectionString");
        SqlIsReference = _sqlRaw.StartsWith("env:", StringComparison.OrdinalIgnoreCase);
        SqlServer = SqlDatabase = SqlUser = SqlPassword = "";
        var foreign = new List<string>();
        string Reveal(string value, string label)
        {
            var plain = Secret.TryReveal(value);
            if (plain is null) { foreign.Add(label); return ""; }
            return plain;
        }
        var sqlPlain = Reveal(_sqlRaw, "connexion SQL");
        if (!SqlIsReference && sqlPlain != "")
        {
            try
            {
                var b = new DbConnectionStringBuilder { ConnectionString = sqlPlain };
                SqlServer = Get(b, "Server", "Data Source");
                SqlDatabase = Get(b, "Database", "Initial Catalog");
                SqlUser = Get(b, "User Id", "UID", "User");
                SqlPassword = Get(b, "Password", "PWD");
            }
            catch (ArgumentException) { /* chaîne non standard : conservée si les champs restent vides */ }
        }

        MaePath = Sage("MaePath");
        GcmPath = Sage("GcmPath");
        SageUser = Sage("User");
        SagePassword = Reveal(Sage("Password"), "mot de passe Sage");

        ShopType = editor.GetPluginType(company, ConfigEditor.Shop) ?? "";
        ShopUrl = IsShopify ? Shop("ShopDomain") : Shop("BaseUrl");
        ShopKey = Reveal(IsShopify ? Shop("AccessToken") : Shop("ConsumerKey"), "clé de la boutique");
        ShopSecret = IsShopify ? "" : Reveal(Shop("ConsumerSecret"), "secret de la boutique");
        if (foreign.Count > 0)
            Message = "Secrets enregistrés sur un autre poste, à ressaisir : " + string.Join(", ", foreign) + ".";

        WebCustomer = editor.GetValue(company, ConfigEditor.Orders, "WebCustomerNumber");
        ShippingArticle = editor.GetValue(company, ConfigEditor.Orders, "ShippingArticleRef");
        string O(string key) => editor.GetValue(company, ConfigEditor.Orders, key);
        ClientMode = O("ClientMode") == "ParAcheteur" ? PerAccountMode : GenericMode;
        GuestsOnWeb = O("GuestsOnWebCustomer") == "true";
        CreateConsumers = O("CreateCustomerIfMissing") == "true";
        B2BEnabled = O("B2B.Enabled") == "true";
        var detection = Array.IndexOf(DetectionValues, O("B2B.Detection"));
        B2BDetection = B2BDetections[detection < 0 ? 0 : detection];
        CreateBusinesses = O("B2B.CreateCustomerIfMissing") == "true";
        Souche = O("Souche");
        CompteCollectif = O("CompteCollectif");
        var articles = editor.GetArticleOptions(company);
        PublishVariants = articles.PublishVariants;
        UnpublishRemoved = articles.UnpublishRemoved;
        CatTarif = articles.CatTarif.ToString();
        ExcludedRefs = articles.ExcludedRefs;
        RefreshCommands();
    }

    private static string Get(DbConnectionStringBuilder b, params string[] keys)
    {
        foreach (var k in keys)
            if (b.TryGetValue(k, out var v) && v is not null) return v.ToString() ?? "";
        return "";
    }

    private void RefreshCommands()
    {
        foreach (var c in new[] { RemoveCompanyCommand, BrowseMaeCommand, BrowseGcmCommand, SaveCommand, TestCommand, CreateMissingCommand }) c.Refresh();
    }

    // ---- 1. Licence --------------------------------------------------------------------------------

    public async Task RefreshLicenseAsync()
    {
        try
        {
            var run = await _main.Host.LicenseInfoAsync(CancellationToken.None);
            var text = (run.Output + run.Error).Trim();
            LicenseState = text == "" ? run.Describe() : text.Replace("Licence : ", "");
            LicenseColor = run.ExitCode == 0 ? (text.Contains("grâce", StringComparison.OrdinalIgnoreCase) ? Brushes.DarkOrange : Brushes.SeaGreen) : Brushes.Firebrick;
        }
        catch (Exception ex)
        {
            LicenseState = ex.Message;
            LicenseColor = Brushes.Firebrick;
        }
    }

    private async Task ImportLicenseAsync()
    {
        var editor = EnsureEditor();
        var dialog = new OpenFileDialog { Title = "Fichier de licence Forgelien", Filter = "Licence Forgelien (*.lic)|*.lic|Tous les fichiers (*.*)|*.*" };
        if (dialog.ShowDialog() != true) return;

        var target = editor.LicensePath;
        try
        {
            if (File.Exists(target)) File.Copy(target, target + ".bak", overwrite: true);
            File.Copy(dialog.FileName, target, overwrite: true);
        }
        catch (UnauthorizedAccessException)
        {
            LicenseState = $"Écriture refusée dans {Path.GetDirectoryName(target)} : relancez l'administration en tant qu'administrateur.";
            LicenseColor = Brushes.Firebrick;
            return;
        }
        await RefreshLicenseAsync();
    }

    // ---- 2. Sociétés et connexions -----------------------------------------------------------------

    private ConfigEditor EnsureEditor()
    {
        if (_main.Editor is { } editor) return editor;
        ConfigEditor.CreateEmpty(_main.ConfigPath);
        _main.Reload();
        return _main.Editor ?? throw new InvalidOperationException("Configuration illisible : " + _main.ConfigPath);
    }

    private void AddCompany()
    {
        var editor = EnsureEditor();
        var name = NewCompanyName.Trim().ToUpperInvariant();
        editor.AddCompany(name, NewShopType);
        if (!Write(editor)) { _main.Reload(); return; }
        NewCompanyName = "";
        _main.Reload();
        _main.SelectedCompany = name;
        Message = $"Société {name} ajoutée : renseignez ses connexions ci-dessous, enregistrez, puis testez.";
    }

    private void RemoveCompany()
    {
        var editor = _main.Editor;
        var company = _main.SelectedCompany;
        if (editor is null || company is null) return;
        var answer = System.Windows.MessageBox.Show($"Retirer la société « {company} » de la configuration ?\n(Ses données de suivi restent dans le dossier data.)",
            "Forgelien", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
        if (answer != System.Windows.MessageBoxResult.Yes) return;

        editor.RemoveCompany(company);
        if (!Write(editor, allowEmpty: true)) { _main.Reload(); return; }
        _main.Reload();
        Message = $"Société {company} retirée.";
    }

    private void Browse(bool isMae)
    {
        var dialog = new OpenFileDialog
        {
            Title = isMae ? "Fichier comptable de la société (.mae)" : "Fichier commercial de la société (.gcm)",
            Filter = isMae ? "Fichier comptable Sage (*.mae)|*.mae" : "Fichier commercial Sage (*.gcm)|*.gcm",
            FileName = isMae ? MaePath : GcmPath
        };
        if (dialog.ShowDialog() != true) return;
        if (isMae)
        {
            MaePath = dialog.FileName;
            // Les deux fichiers sont en général côte à côte : on propose le .gcm de même nom.
            var gcm = Path.ChangeExtension(dialog.FileName, ".gcm");
            if (GcmPath == "" && File.Exists(gcm)) GcmPath = gcm;
        }
        else GcmPath = dialog.FileName;

        if (MaePath.StartsWith(@"\\") is false && MaePath.Length > 2 && MaePath[1] == ':' && new DriveInfo(MaePath[..1]).DriveType == DriveType.Network)
            Message = "Attention : un lecteur réseau (lettre) n'existe pas pour la tâche planifiée ; préférez le chemin \\\\SERVEUR\\partage\\...";
    }

    private bool Save()
    {
        var editor = _main.Editor;
        var company = _main.SelectedCompany;
        if (editor is null || company is null) return false;

        void Sage(string key, string value) => editor.SetSetting(company, ConfigEditor.Referential, key, value);
        void Shop(string key, string value) => editor.SetSetting(company, ConfigEditor.Shop, key, value);

        if (!SqlIsReference || SqlServer.Trim() != "" || SqlDatabase.Trim() != "")
            Sage("SqlConnectionString", SqlUser.Trim() == "" ? BuildSql() : Secret.Protect(BuildSql()));
        Sage("MaePath", MaePath.Trim());
        Sage("GcmPath", GcmPath.Trim());
        Sage("User", SageUser.Trim());
        Sage("Password", Secret.Protect(SagePassword));

        if (IsShopify)
        {
            Shop("ShopDomain", ShopUrl.Trim().Replace("https://", "").TrimEnd('/'));
            Shop("AccessToken", Secret.Protect(ShopKey.Trim()));
        }
        else
        {
            Shop("BaseUrl", ShopUrl.Trim().TrimEnd('/'));
            Shop("ConsumerKey", Secret.Protect(ShopKey.Trim()));
            Shop("ConsumerSecret", Secret.Protect(ShopSecret.Trim()));
            // Un site en http (test local) n'accepte les clés que dans l'adresse.
            if (ShopUrl.Trim().StartsWith("http://", StringComparison.OrdinalIgnoreCase)) Shop("QueryStringAuth", "true");
        }

        editor.SetSetting(company, ConfigEditor.Orders, "WebCustomerNumber", WebCustomer.Trim());
        editor.SetSetting(company, ConfigEditor.Orders, "ShippingArticleRef", ShippingArticle.Trim());
        void O(string key, string value) => editor.SetSetting(company, ConfigEditor.Orders, key, value);
        O("ClientMode", IsPerAccount ? "ParAcheteur" : "Unique");
        O("GuestsOnWebCustomer", GuestsOnWeb ? "true" : "false");
        O("CreateCustomerIfMissing", CreateConsumers ? "true" : "false");
        O("B2B.Enabled", B2BEnabled ? "true" : "false");
        O("B2B.Detection", DetectionValues[Math.Max(0, Array.IndexOf(B2BDetections, B2BDetection))]);
        O("B2B.CreateCustomerIfMissing", CreateBusinesses ? "true" : "false");
        O("Souche", Souche.Trim());
        if (CompteCollectif.Trim() != "") O("CompteCollectif", CompteCollectif.Trim());
        editor.SetArticleOptions(company, new ArticleOptions(PublishVariants, int.TryParse(CatTarif.Trim(), out var cat) ? cat : 0, UnpublishRemoved, ExcludedRefs));

        if (!Write(editor)) return false;
        _main.Reload();
        Message = $"Enregistré à {DateTime.Now:HH:mm:ss}.";
        return true;
    }

    private string BuildSql()
    {
        var b = new DbConnectionStringBuilder
        {
            ["Server"] = SqlServer.Trim(),
            ["Database"] = SqlDatabase.Trim()
        };
        if (SqlUser.Trim() == "") b["Integrated Security"] = "True";
        else { b["User Id"] = SqlUser.Trim(); b["Password"] = SqlPassword; }
        b["TrustServerCertificate"] = "True";   // serveur Sage local : certificat auto-signé en général
        return b.ConnectionString;
    }

    private bool Write(ConfigEditor editor, bool allowEmpty = false)
    {
        var errors = editor.Save();
        if (allowEmpty && errors.All(e => e.StartsWith("Aucune société"))) errors = editor.SaveUnchecked();
        if (errors.Count == 0) return true;
        Message = "Configuration non enregistrée :\n - " + string.Join("\n - ", errors);
        return false;
    }

    // ---- 3. Test de connexion et prérequis ---------------------------------------------------------

    private async Task TestAsync()
    {
        if (!Save()) return;
        await _main.Diagnostic.RunAsync();
    }

    /// <summary>
    /// Crée dans Sage, par les Objets métiers, le client générique et les articles de port et de frais configurés s'ils
    /// manquent (rien n'est modifié s'ils existent), après confirmation, puis relance le test.
    /// </summary>
    private async Task CreateMissingAsync()
    {
        var company = _main.SelectedCompany;
        if (company is null || !Save()) return;
        var items = new List<string>();
        if (WebCustomer.Trim() != "") items.Add($"le client {WebCustomer.Trim()} (« Clients internet »)");
        if (ShippingArticle.Trim() != "") items.Add($"l'article {ShippingArticle.Trim()} (« Frais de port », non suivi en stock)");
        var fee = _main.Editor?.GetValue(company, ConfigEditor.Orders, "FeeArticleRef") ?? "";
        if (fee.Trim() != "") items.Add($"l'article {fee.Trim()} (« Frais additionnels », non suivi en stock)");
        if (items.Count == 0) { Message = "Renseignez d'abord le client générique ou l'article des frais de port."; return; }

        var answer = System.Windows.MessageBox.Show(
            "Créer dans la société Sage, s'ils n'existent pas encore :\n - " + string.Join("\n - ", items) +
            "\n\nLes éléments déjà présents ne sont pas modifiés. Les articles prennent la première famille sans suivi de stock : vérifiez ensuite leur taux de TVA dans Sage.",
            "Forgelien", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
        if (answer != System.Windows.MessageBoxResult.Yes) return;

        Message = "Création dans Sage en cours...";
        try
        {
            var results = await _main.Host.CreatePrerequisitesAsync(company, CancellationToken.None);
            Message = string.Join("\n", results.Select(r => (r.Status == DiagnosticStatus.Ok ? "✔ " : "✖ ") + r.Check.Replace("Sage : ", "") + " : " + r.Detail
                + (DiagnosticHints.For(r) is { } h ? "\n    À faire [" + h.Code + "] : " + h.Fix : "")));
        }
        catch (Exception ex) { Message = "Création impossible : " + ex.Message; return; }
        await _main.Diagnostic.RunAsync();
    }

    // ---- 4. Synchronisation automatique ------------------------------------------------------------

    public async Task RefreshTaskAsync()
    {
        try
        {
            var state = await _task.GetStateAsync(CancellationToken.None);
            TaskState = state.Describe();
            TaskEnabled = state.Enabled;
        }
        catch (Exception ex) { TaskState = ex.Message; }
    }

    private async Task ChangeTaskAsync(Func<Task> change, string done)
    {
        try
        {
            await change();
            Message = done;
        }
        catch (InvalidOperationException ex) { Message = ex.Message; }
        await RefreshTaskAsync();
    }
}
