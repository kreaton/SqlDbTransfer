using System.Diagnostics;
using MySqlConnector;
using SqlDbTransfer.Core.Schema;

namespace SqlDbTransfer.Core;

/// <summary>Collects messages and results for one run and forwards progress.</summary>
internal sealed class TransferSession(IProgress<TransferProgress>? progress)
{
    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(100);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<TransferMessage> _messages = [];
    private TimeSpan _lastReport;
    private string _stage = "";
    private string? _table;

    public List<TableResult> Results { get; } = [];
    public long RowsTotal { get; set; }
    public long RowsDone { get; private set; }

    public void Stage(string stage, string? table = null)
    {
        (_stage, _table) = (stage, table);
        Report();
    }

    public void AddRow()
    {
        RowsDone++;
        if (_clock.Elapsed - _lastReport >= ReportInterval) Report();
    }

    public void Info(string? table, string text) => Log(new TransferMessage(Severity.Info, table, text));
    public void Warn(string? table, string text) => Log(new TransferMessage(Severity.Warning, table, text));

    public TransferReport Finish() => new(Results, _messages, _clock.Elapsed);

    /// <summary>Records a finished table, failing if the target does not hold every source row.</summary>
    public void Verify(string table, long expected, long actual)
    {
        if (expected != actual)
            throw new TransferException($"Row count mismatch in '{table}': {expected} in the source, {actual} in the target.");
        Results.Add(new TableResult(table, expected, actual));
    }

    private void Log(TransferMessage message)
    {
        _messages.Add(message);
        progress?.Report(Snapshot() with { Message = message });
    }

    private void Report()
    {
        _lastReport = _clock.Elapsed;
        progress?.Report(Snapshot());
    }

    private TransferProgress Snapshot() => new() { Stage = _stage, Table = _table, RowsDone = RowsDone, RowsTotal = RowsTotal };

    public static List<string> SelectTables(IEnumerable<TableInfo> available, TransferOptions options)
    {
        var all = available.Select(t => t.Name).ToList();
        if (options.Tables is null) return all;
        var missing = options.Tables.Except(all, StringComparer.Ordinal).ToList();
        if (missing.Count > 0) throw new TransferException($"Not found in the source: {string.Join(", ", missing)}.");
        return [.. all.Where(options.Tables.Contains)];
    }

    public static async Task<MySqlConnection> OpenMariaDbAsync(MariaDbSettings settings, CancellationToken ct)
    {
        var connection = new MySqlConnection(settings.ToConnectionString());
        try
        {
            await connection.OpenAsync(ct);
            // TIMESTAMP values are converted to the session time zone, so pin it to UTC on both sides.
            await connection.ExecuteAsync("SET time_zone = '+00:00'", ct);
            return connection;
        }
        catch (MySqlException ex)
        {
            await connection.DisposeAsync();
            throw new TransferException($"Could not connect to {settings.Host}:{settings.Port}: {ex.Message}", ex);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
