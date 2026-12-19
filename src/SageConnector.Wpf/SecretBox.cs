using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;

namespace SageConnector.Wpf;

/// <summary>
/// Champ de mot de passe ou de clé : masqué à la saisie, bouton « œil » pour l'afficher en clair le temps de vérifier.
/// La valeur est liée par <see cref="Value"/> (liaison bidirectionnelle) ; elle est chiffrée dans Config.json à l'enregistrement.
/// </summary>
public sealed class SecretBox : UserControl
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(string), typeof(SecretBox),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, e) => ((SecretBox)d).OnValueChanged((string?)e.NewValue)));

    private readonly PasswordBox _hidden = new() { VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBox _shown = new() { Visibility = Visibility.Collapsed, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly ToggleButton _eye = new()
    {
        Content = "👁", Width = 30, Margin = new Thickness(4, 0, 0, 0), Focusable = false,
        ToolTip = "Afficher en clair (maintenu tant que le bouton est enfoncé)"
    };
    private bool _syncing;

    public SecretBox()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(_hidden);
        grid.Children.Add(_shown);
        Grid.SetColumn(_eye, 1);
        grid.Children.Add(_eye);
        Content = grid;

        _hidden.PasswordChanged += (_, _) => { if (!_syncing) Value = _hidden.Password; };
        _shown.TextChanged += (_, _) => { if (!_syncing) Value = _shown.Text; };
        _eye.Checked += (_, _) => Toggle(true);
        _eye.Unchecked += (_, _) => Toggle(false);
        // Repasse en masqué quand on quitte l'écran ou change de société.
        IsVisibleChanged += (_, _) => { if (!IsVisible) _eye.IsChecked = false; };
    }

    public string Value
    {
        get => (string)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    private void Toggle(bool show)
    {
        _shown.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _hidden.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        _eye.ToolTip = show ? "Masquer" : "Afficher en clair";
    }

    private void OnValueChanged(string? value)
    {
        _syncing = true;
        try
        {
            value ??= "";
            if (_hidden.Password != value) _hidden.Password = value;
            if (_shown.Text != value) _shown.Text = value;
        }
        finally { _syncing = false; }
    }
}
