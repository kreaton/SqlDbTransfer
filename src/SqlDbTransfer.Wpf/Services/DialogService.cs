using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace SqlDbTransfer.Wpf.Services;

public interface IDialogService
{
    string? PickSqliteFile(string current, bool mustExist);
    bool Confirm(string text, string title);
}

public sealed class DialogService(Window owner) : IDialogService
{
    private const string Filter = "SQLite databases|*.db;*.sqlite;*.sqlite3;*.db3|All files|*.*";

    public string? PickSqliteFile(string current, bool mustExist)
    {
        FileDialog dialog = mustExist
            ? new OpenFileDialog()
            // Existing files are fine: tables are added to them, and replacing is confirmed separately.
            : new SaveFileDialog { OverwritePrompt = false, DefaultExt = ".db" };
        dialog.Filter = Filter;
        if (Path.GetDirectoryName(current) is { Length: > 0 } folder && Directory.Exists(folder))
        {
            dialog.InitialDirectory = folder;
            dialog.FileName = Path.GetFileName(current);
        }
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }

    public bool Confirm(string text, string title) =>
        MessageBox.Show(owner, text, title, MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;
}
