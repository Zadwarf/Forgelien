using System.Collections.ObjectModel;
using Connector.BackOffice;

namespace SageConnector.Wpf.ViewModels;

/// <summary>Un réglage modifiable. Les secrets s'affichent masqués tant que « Afficher les secrets » n'est pas coché.</summary>
public sealed class EditableSetting(SettingItem item, LinksViewModel owner) : ObservableObject
{
    private const string Mask = "••••••••";

    public string Key { get; } = item.Key;
    public string Original { get; } = item.Value;
    public string Value { get; set; } = item.Value;
    public bool IsSecret { get; } = item.IsSecret;
    public bool Changed => Value != Original;

    /// <summary>Texte affiché et saisi. Un secret masqué n'est pas modifiable (cochez d'abord « Afficher les secrets »).</summary>
    public string Shown
    {
        get => IsSecret && !owner.ShowSecrets ? Mask : Value;
        set
        {
            if (IsSecret && !owner.ShowSecrets) return;
            Value = value;
            Raise();
        }
    }

    public void RefreshShown() => Raise(nameof(Shown));
}

public sealed class EditableLink : ObservableObject
{
    public string Shop { get; set; } = "";
    public string SageMode { get; set; } = "";
}

/// <summary>Écran « Liaisons » : connexion Sage, boutique, réglages de commandes et correspondance des moyens de paiement.</summary>
public sealed class LinksViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private bool _showSecrets;
    private string _shopType = "";
    private string _referentialType = "";
    private string _message = "";
    private string _newKey = "";
    private string _newValue = "";
    private string _newSection = "Sage";

    public LinksViewModel(MainViewModel main)
    {
        _main = main;
        SaveCommand = new RelayCommand(_ => Save(), _ => _main.Editor is not null && _main.SelectedCompany is not null);
        AddCommand = new RelayCommand(_ => Add(), _ => _main.Editor is not null && _main.SelectedCompany is not null);
    }

    public ObservableCollection<EditableSetting> SageSettings { get; } = new();
    public ObservableCollection<EditableSetting> ShopSettings { get; } = new();
    public ObservableCollection<EditableSetting> OrderSettings { get; } = new();
    public ObservableCollection<EditableLink> PaymentLinks { get; } = new();
    public string[] Sections { get; } = { "Sage", "Boutique", "Commandes" };

    public RelayCommand SaveCommand { get; }
    public RelayCommand AddCommand { get; }

    public string ReferentialType { get => _referentialType; set => Set(ref _referentialType, value); }
    public string ShopType { get => _shopType; set => Set(ref _shopType, value); }
    public string Message { get => _message; set => Set(ref _message, value); }
    public string NewSection { get => _newSection; set => Set(ref _newSection, value); }
    public string NewKey { get => _newKey; set => Set(ref _newKey, value); }
    public string NewValue { get => _newValue; set => Set(ref _newValue, value); }

    public bool ShowSecrets
    {
        get => _showSecrets;
        set
        {
            if (!Set(ref _showSecrets, value)) return;
            foreach (var s in SageSettings.Concat(ShopSettings).Concat(OrderSettings)) s.RefreshShown();
        }
    }

    public void Load()
    {
        SageSettings.Clear(); ShopSettings.Clear(); OrderSettings.Clear(); PaymentLinks.Clear();
        Message = "";
        var editor = _main.Editor;
        var company = _main.SelectedCompany;
        if (editor is null || company is null) return;

        ReferentialType = editor.GetPluginType(company, ConfigEditor.Referential) ?? "";
        ShopType = editor.GetPluginType(company, ConfigEditor.Shop) ?? "";
        Fill(SageSettings, editor.GetSettings(company, ConfigEditor.Referential));
        Fill(ShopSettings, editor.GetSettings(company, ConfigEditor.Shop));
        Fill(OrderSettings, editor.GetSettings(company, ConfigEditor.Orders));
        foreach (var l in editor.GetPaymentLinks(company)) PaymentLinks.Add(new EditableLink { Shop = l.Shop, SageMode = l.SageMode });
        SaveCommand.Refresh();
        AddCommand.Refresh();
    }

    private void Fill(ObservableCollection<EditableSetting> target, IEnumerable<SettingItem> items)
    {
        foreach (var item in items) target.Add(new EditableSetting(item, this));
    }

    private void Apply(ConfigEditor editor, string company, string section, IEnumerable<EditableSetting> items)
    {
        foreach (var s in items.Where(s => s.Changed))
            editor.SetSetting(company, section, s.Key, s.Value);
    }

    private void Save()
    {
        var editor = _main.Editor;
        var company = _main.SelectedCompany;
        if (editor is null || company is null) return;

        try
        {
            Apply(editor, company, ConfigEditor.Referential, SageSettings);
            Apply(editor, company, ConfigEditor.Shop, ShopSettings);
            Apply(editor, company, ConfigEditor.Orders, OrderSettings);
            if (!string.IsNullOrWhiteSpace(ShopType)) editor.SetType(company, ConfigEditor.Shop, ShopType);
            editor.SetPaymentLinks(company, PaymentLinks.Select(l => new PaymentLink(l.Shop, l.SageMode)));
        }
        catch (FormatException ex)
        {
            Message = "Valeur refusée : " + ex.Message;
            return;
        }

        var errors = editor.Save();
        if (errors.Count > 0)
        {
            Message = "Configuration non enregistrée :\n - " + string.Join("\n - ", errors);
            return;
        }

        Message = $"Enregistré à {DateTime.Now:HH:mm:ss} (le fichier précédent est conservé en .bak). Pris en compte au prochain passage.";
        var shown = ShowSecrets;
        Load();
        ShowSecrets = shown;
        Message = $"Enregistré à {DateTime.Now:HH:mm:ss} (le fichier précédent est conservé en .bak). Pris en compte au prochain passage.";
    }

    private void Add()
    {
        var editor = _main.Editor;
        var company = _main.SelectedCompany;
        if (editor is null || company is null) return;
        if (string.IsNullOrWhiteSpace(NewKey)) { Message = "Indiquez le nom du réglage à ajouter."; return; }

        var section = NewSection switch { "Sage" => ConfigEditor.Referential, "Boutique" => ConfigEditor.Shop, _ => ConfigEditor.Orders };
        try
        {
            // Les modifications déjà saisies dans les tableaux passent d'abord dans l'éditeur : le réaffichage ne les perd pas.
            Apply(editor, company, ConfigEditor.Referential, SageSettings);
            Apply(editor, company, ConfigEditor.Shop, ShopSettings);
            Apply(editor, company, ConfigEditor.Orders, OrderSettings);
            editor.SetSetting(company, section, NewKey.Trim(), NewValue);
        }
        catch (FormatException ex) { Message = "Valeur refusée : " + ex.Message; return; }

        NewKey = ""; NewValue = "";
        Message = "Réglage ajouté (en mémoire). Cliquez sur « Enregistrer » pour l'écrire dans le fichier.";
        // Rechargement de l'affichage seulement : les autres modifications non enregistrées sont déjà dans l'éditeur.
        SageSettings.Clear(); ShopSettings.Clear(); OrderSettings.Clear();
        Fill(SageSettings, editor.GetSettings(company, ConfigEditor.Referential));
        Fill(ShopSettings, editor.GetSettings(company, ConfigEditor.Shop));
        Fill(OrderSettings, editor.GetSettings(company, ConfigEditor.Orders));
    }
}
