using SqlDbTransfer.Core.Schema;

namespace SqlDbTransfer.Core;

/// <summary>A problem the user can act on; the message is meant to be shown as is.</summary>
public sealed class TransferException(string message, Exception? inner = null) : Exception(message, inner);

public enum TransferDirection { MariaDbToSqlite, SqliteToMariaDb }

public enum Severity { Info, Warning }

public sealed record TransferMessage(Severity Severity, string? Table, string Text)
{
    public override string ToString() => Table is null ? Text : $"{Table}: {Text}";
}

public sealed record TransferOptions
{
    /// <summary>Tables to transfer, or null for all of them.</summary>
    public IReadOnlyCollection<string>? Tables { get; init; }

    /// <summary>Drop same-named tables in the target. When false, the transfer stops if any exist.</summary>
    public bool ReplaceExisting { get; init; }

    public bool IncludeData { get; init; } = true;
    public bool IncludeIndexes { get; init; } = true;
    public bool IncludeForeignKeys { get; init; } = true;
    public bool IncludeViews { get; init; }
}

public sealed record TransferProgress
{
    public string Stage { get; init; } = "";
    public string? Table { get; init; }
    public long RowsDone { get; init; }
    public long RowsTotal { get; init; }

    /// <summary>Set when this update carries a log message rather than a position.</summary>
    public TransferMessage? Message { get; init; }
}

public sealed record TableResult(string Table, long SourceRows, long TargetRows);

public sealed record TransferReport(
    IReadOnlyList<TableResult> Tables, IReadOnlyList<TransferMessage> Messages, TimeSpan Elapsed)
{
    public long TotalRows => Tables.Sum(t => t.TargetRows);
    public int WarningCount => Messages.Count(m => m.Severity == Severity.Warning);
}

public interface IDatabaseTransfer
{
    /// <summary>Lists the tables in the source database.</summary>
    Task<IReadOnlyList<TableInfo>> ListTablesAsync(CancellationToken ct = default);

    /// <summary>Copies the selected tables. The target is left unchanged if copying the data fails or is cancelled.</summary>
    Task<TransferReport> RunAsync(TransferOptions options, IProgress<TransferProgress>? progress = null, CancellationToken ct = default);
}

public static class DatabaseTransfer
{
    public static IDatabaseTransfer Create(TransferDirection direction, MariaDbSettings mariaDb, string sqlitePath) =>
        direction == TransferDirection.MariaDbToSqlite
            ? new MariaDbToSqliteTransfer(mariaDb, sqlitePath)
            : new SqliteToMariaDbTransfer(sqlitePath, mariaDb);
}
