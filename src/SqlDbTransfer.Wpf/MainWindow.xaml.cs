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

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnMaximizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    protected override void OnStateChanged(EventArgs e)
    {
        var maximized = WindowState == WindowState.Maximized;
        // Windows makes a maximized window a little larger than the screen
        Root.Margin = maximized ? new Thickness(7) : default;
        MaximizeButton.Content = maximized ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = maximized ? "Restore" : "Maximize";
        base.OnStateChanged(e);
    }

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
