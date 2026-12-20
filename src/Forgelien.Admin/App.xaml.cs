using System.Globalization;
using System.Windows;
using System.Windows.Markup;
using Forgelien.Admin.ViewModels;

namespace Forgelien.Admin;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Formats (nombres, dates) selon la culture de l'utilisateur dans les bindings WPF.
        FrameworkElement.LanguageProperty.OverrideMetadata(
            typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(CultureInfo.CurrentCulture.IetfLanguageTag)));

        try
        {
            var viewModel = new MainViewModel(AppSettings.Load());
            new MainWindow { DataContext = viewModel }.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Forgelien", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
