using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using SqlDbTransfer.Wpf.ViewModels;

namespace SqlDbTransfer.Wpf;

public partial class MainWindow : Window
{
    public MainWindow() => InitializeComponent();

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    // PasswordBox does not support binding, by design.
    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm) vm.Password = ((PasswordBox)sender).Password;
    }

    private void OnAbout(object sender, System.Windows.Input.ExecutedRoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (ViewModel?.IsBusy == true)
        {
            e.Cancel = true;
            MessageBox.Show(this, "A transfer is still running. Cancel it first, then close the window.", Title,
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        base.OnClosing(e);
    }
}
