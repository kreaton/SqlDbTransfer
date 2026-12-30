using System.Windows;
using SqlDbTransfer.Wpf.Services;
using SqlDbTransfer.Wpf.ViewModels;

namespace SqlDbTransfer.Wpf;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var window = new MainWindow();
        window.DataContext = new MainViewModel(new DialogService(window), new SettingsStore());
        window.Show();
    }
}
