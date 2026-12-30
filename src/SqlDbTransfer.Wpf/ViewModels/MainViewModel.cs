using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SqlDbTransfer.Core;
using SqlDbTransfer.Wpf.Services;

namespace SqlDbTransfer.Wpf.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly IDialogService _dialogs;
    private readonly SettingsStore _settings;
    private CancellationTokenSource? _cancellation;
    private bool _updatingSelection;

    public MainViewModel(IDialogService dialogs, SettingsStore settings)
    {
        _dialogs = dialogs;
        _settings = settings;
        var saved = settings.Load();
        Direction = saved.Direction;
        Host = saved.Host;
        Port = saved.Port;
        Database = saved.Database;
        User = saved.User;
        Tls = saved.Tls;
        SqlitePath = saved.SqlitePath;
    }

    public ObservableCollection<TableItem> Tables { get; } = [];
    public ObservableCollection<LogEntry> Log { get; } = [];
    public IReadOnlyList<TlsMode> TlsModes { get; } = Enum.GetValues<TlsMode>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsToSqlite), nameof(DirectionArrow), nameof(DirectionText), nameof(MariaDbRole), nameof(SqliteRole))]
    public partial TransferDirection Direction { get; set; }

    [ObservableProperty] public partial string Host { get; set; }
    [ObservableProperty] public partial int Port { get; set; }
    [ObservableProperty] public partial string Database { get; set; }
    [ObservableProperty] public partial string User { get; set; }
    [ObservableProperty] public partial string Password { get; set; } = "";
    [ObservableProperty] public partial TlsMode Tls { get; set; }
    [ObservableProperty] public partial string SqlitePath { get; set; }

    [ObservableProperty] public partial bool ReplaceExisting { get; set; }
    [ObservableProperty] public partial bool IncludeData { get; set; } = true;
    [ObservableProperty] public partial bool IncludeIndexes { get; set; } = true;
    [ObservableProperty] public partial bool IncludeForeignKeys { get; set; } = true;
    [ObservableProperty] public partial bool IncludeViews { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(LoadTablesCommand), nameof(StartCommand), nameof(CancelCommand))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty] public partial bool IsIndeterminate { get; set; }
    [ObservableProperty] public partial double ProgressPercent { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "Fill in both databases, then load the tables.";

    public bool IsIdle => !IsBusy;
    public bool IsToSqlite => Direction == TransferDirection.MariaDbToSqlite;
    public string DirectionArrow => IsToSqlite ? "\u2192" : "\u2190";
    public string DirectionText => IsToSqlite ? "MariaDB to SQLite" : "SQLite to MariaDB";
    public string MariaDbRole => IsToSqlite ? "Source" : "Target";
    public string SqliteRole => IsToSqlite ? "Target" : "Source";
    public string SelectionText => Tables.Count == 0 ? "" : $"{Tables.Count(t => t.IsSelected)} of {Tables.Count} selected";

    /// <summary>True, false, or null when only some tables are selected.</summary>
    public bool? AllSelected
    {
        get
        {
            var selected = Tables.Count(t => t.IsSelected);
            return selected == 0 ? false : selected == Tables.Count ? true : null;
        }
        set
        {
            _updatingSelection = true;
            foreach (var table in Tables) table.IsSelected = value ?? false;
            _updatingSelection = false;
            SelectionChanged();
        }
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        // The listed tables belong to the previous source once any of these change.
        var staleList = e.PropertyName switch
        {
            nameof(Direction) => true,
            nameof(Host) or nameof(Port) or nameof(Database) or nameof(User) => IsToSqlite,
            nameof(SqlitePath) => !IsToSqlite,
            _ => false,
        };
        if (staleList && Tables.Count > 0)
        {
            Tables.Clear();
            SelectionChanged();
            Status = "The source changed. Load the tables again.";
        }
    }

    [RelayCommand]
    private void SwitchDirection() =>
        Direction = IsToSqlite ? TransferDirection.SqliteToMariaDb : TransferDirection.MariaDbToSqlite;

    [RelayCommand]
    private void Browse()
    {
        if (_dialogs.PickSqliteFile(SqlitePath, mustExist: !IsToSqlite) is { } path) SqlitePath = path;
    }

    private bool CanLoad() => IsIdle;

    [RelayCommand(CanExecute = nameof(CanLoad))]
    private Task LoadTablesAsync() => RunAsync("Loading tables", async (transfer, ct) =>
    {
        var tables = await Task.Run(() => transfer.ListTablesAsync(ct), ct);
        Tables.Clear();
        foreach (var info in tables)
        {
            var item = new TableItem(info);
            item.PropertyChanged += (_, _) => { if (!_updatingSelection) SelectionChanged(); };
            Tables.Add(item);
        }
        SelectionChanged();
        Status = tables.Count == 0 ? "The source has no tables." : "Choose what to copy, then start.";
    });

    private bool CanStart() => IsIdle && Tables.Any(t => t.IsSelected);

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        var target = IsToSqlite ? SqlitePath : $"{Database} on {Host}";
        var selected = Tables.Where(t => t.IsSelected).Select(t => t.Name).ToList();
        if (ReplaceExisting && !_dialogs.Confirm(
                $"Tables in {target} with the same name as the {selected.Count} selected table(s) will be deleted and replaced. This cannot be undone.",
                "Replace existing tables?"))
            return;

        Log.Clear();
        await RunAsync(DirectionText, async (transfer, ct) =>
        {
            var options = new TransferOptions
            {
                Tables = selected, ReplaceExisting = ReplaceExisting, IncludeData = IncludeData,
                IncludeIndexes = IncludeIndexes, IncludeForeignKeys = IncludeForeignKeys, IncludeViews = IncludeViews,
            };
            var progress = new Progress<TransferProgress>(OnProgress);
            var report = await Task.Run(() => transfer.RunAsync(options, progress, ct), CancellationToken.None);

            var warnings = report.WarningCount == 0 ? "no warnings" : $"{report.WarningCount} warning(s)";
            Status = $"Done: {report.Tables.Count} table(s), {report.TotalRows:N0} rows, {warnings}, {report.Elapsed.TotalSeconds:N1} s.";
            Log.Add(new LogEntry(LogLevel.Success, Status));
            ProgressPercent = 100;
        });
    }

    private bool CanCancel() => IsBusy;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        Status = "Cancelling\u2026";
        _cancellation?.Cancel();
    }

    private async Task RunAsync(string title, Func<IDatabaseTransfer, CancellationToken, Task> action)
    {
        if (Validate() is { } problem)
        {
            Fail(problem);
            return;
        }

        SaveSettings();
        using var cancellation = _cancellation = new CancellationTokenSource();
        IsBusy = true;
        IsIndeterminate = true;
        ProgressPercent = 0;
        Status = $"{title}\u2026";
        try
        {
            var mariaDb = new MariaDbSettings
            {
                Host = Host.Trim(), Port = Port, Database = Database.Trim(), User = User.Trim(), Password = Password, Tls = Tls,
            };
            await action(DatabaseTransfer.Create(Direction, mariaDb, SqlitePath.Trim()), cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            Status = "Cancelled. The target was not changed.";
            Log.Add(new LogEntry(LogLevel.Info, Status));
        }
        // Anything that goes wrong belongs in the log; the window should stay usable.
        catch (Exception ex)
        {
            Fail(ex.Message);
        }
        finally
        {
            _cancellation = null;
            IsIndeterminate = false;
            IsBusy = false;
        }
    }

    private void OnProgress(TransferProgress p)
    {
        if (p.Message is { } message)
        {
            Log.Add(new LogEntry(message.Severity == Severity.Warning ? LogLevel.Warning : LogLevel.Info, message.ToString()));
            return;
        }
        if (!IsBusy || _cancellation?.IsCancellationRequested == true) return;
        IsIndeterminate = p.RowsTotal == 0 || p.RowsDone >= p.RowsTotal;
        ProgressPercent = p.RowsTotal == 0 ? 0 : 100.0 * p.RowsDone / p.RowsTotal;
        Status = p.Stage + (p.Table is null ? "" : $" {p.Table}") + (p.RowsTotal == 0 ? "" : $" \u2013 {p.RowsDone:N0} of {p.RowsTotal:N0} rows");
    }

    private string? Validate() =>
        string.IsNullOrWhiteSpace(Host) ? "Enter the MariaDB host."
        : Port is < 1 or > 65535 ? "The port must be between 1 and 65535."
        : string.IsNullOrWhiteSpace(Database) ? "Enter the MariaDB database name."
        : string.IsNullOrWhiteSpace(User) ? "Enter the MariaDB user."
        : string.IsNullOrWhiteSpace(SqlitePath) ? "Choose a SQLite file."
        : null;

    private void Fail(string text)
    {
        Status = text;
        ProgressPercent = 0;
        Log.Add(new LogEntry(LogLevel.Error, text));
    }

    private void SelectionChanged()
    {
        OnPropertyChanged(nameof(AllSelected));
        OnPropertyChanged(nameof(SelectionText));
        StartCommand.NotifyCanExecuteChanged();
    }

    private void SaveSettings() => _settings.Save(new AppSettings
    {
        Direction = Direction, Host = Host, Port = Port, Database = Database, User = User, Tls = Tls, SqlitePath = SqlitePath,
    });
}
