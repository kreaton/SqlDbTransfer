using System.Text;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using SqlDbTransfer.Core.Schema;

namespace SqlDbTransfer.Core;

/// <summary>
/// Copies a MariaDB database into a SQLite file. Everything is written in one SQLite
/// transaction, so a failed or cancelled run leaves the file as it was.
/// </summary>
public sealed class MariaDbToSqliteTransfer(MariaDbSettings source, string sqlitePath) : IDatabaseTransfer
{
    public async Task<IReadOnlyList<TableInfo>> ListTablesAsync(CancellationToken ct = default)
    {
        await using var maria = await TransferSession.OpenMariaDbAsync(source, ct);
        return await new MariaDbSchemaReader(maria).ListTablesAsync(ct);
    }

    public async Task<TransferReport> RunAsync(
        TransferOptions options, IProgress<TransferProgress>? progress = null, CancellationToken ct = default)
    {
        var session = new TransferSession(progress);
        session.Stage("Reading schema");
        await using var maria = await TransferSession.OpenMariaDbAsync(source, ct);
        var reader = new MariaDbSchemaReader(maria);

        var names = TransferSession.SelectTables(await reader.ListTablesAsync(ct), options);
        var clash = names.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (clash is not null)
            throw new TransferException($"Tables {string.Join(" and ", clash)} differ only by case, which SQLite does not allow. Transfer one at a time.");

        var tables = new List<TableSchema>();
        foreach (var name in names) tables.Add(await reader.ReadTableAsync(name, ct));

        // Read all tables as of the same moment, even while the server is in use.
        await maria.ExecuteAsync("SET SESSION TRANSACTION ISOLATION LEVEL REPEATABLE READ", ct);
        await maria.ExecuteAsync("START TRANSACTION WITH CONSISTENT SNAPSHOT", ct);
        var counts = new Dictionary<string, long>();
        if (options.IncludeData)
        {
            session.Stage("Counting rows");
            foreach (var t in tables)
                counts[t.Name] = Convert.ToInt64(await maria.ScalarAsync($"SELECT COUNT(*) FROM {Sql.MariaId(t.Name)}", ct));
            session.RowsTotal = counts.Values.Sum();
        }

        var isNewFile = !File.Exists(sqlitePath);
        var succeeded = false;
        try
        {
            await using var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = sqlitePath, Pooling = false, ForeignKeys = false,
            }.ConnectionString);
            try
            {
                await sqlite.OpenAsync(ct);
                await sqlite.ScalarAsync("SELECT COUNT(*) FROM sqlite_master", ct);
            }
            catch (SqliteException ex)
            {
                throw new TransferException($"Could not open '{sqlitePath}' as a SQLite database: {ex.Message}", ex);
            }

            await using (var transaction = sqlite.BeginTransaction())
            {
                await PrepareTargetAsync(sqlite, names, options, ct);

                foreach (var table in tables)
                {
                    session.Stage("Copying", table.Name);
                    await CopyTableAsync(maria, sqlite, transaction, table, names, options, counts, session, ct);
                }

                if (options.IncludeIndexes)
                {
                    session.Stage("Creating indexes");
                    await CreateIndexesAsync(sqlite, tables, ct);
                }
                if (options.IncludeForeignKeys)
                {
                    session.Stage("Checking foreign keys");
                    foreach (var bad in await sqlite.QueryAsync(
                        "SELECT \"table\", parent, COUNT(*) FROM pragma_foreign_key_check GROUP BY 1, 2",
                        r => (Table: r.GetString(0), Parent: r.GetString(1), Count: r.GetInt64(2)), ct))
                        session.Warn(bad.Table, $"{bad.Count} row(s) point to a missing row in '{bad.Parent}'.");
                }
                if (options.IncludeViews)
                {
                    session.Stage("Creating views");
                    await ViewCopier.CopyAsync(await reader.ReadViewsAsync(ct), session,
                        view => CreateViewAsync(maria.Database, sqlite, view, options, ct));
                }
                foreach (var text in await reader.ReadUnsupportedObjectsAsync(ct)) session.Warn(null, text);

                ct.ThrowIfCancellationRequested();
                session.Stage("Saving");
                await transaction.CommitAsync(CancellationToken.None);
            }
            succeeded = true;
        }
        finally
        {
            if (!succeeded && isNewFile && File.Exists(sqlitePath)) File.Delete(sqlitePath);
        }
        session.Stage("Done");
        return session.Finish();
    }

    private static async Task PrepareTargetAsync(SqliteConnection sqlite, List<string> names, TransferOptions options, CancellationToken ct)
    {
        var existing = (await sqlite.QueryAsync("SELECT name, type FROM sqlite_master WHERE type IN ('table', 'view')",
                r => (Name: r.GetString(0), Type: r.GetString(1)), ct))
            .Where(e => names.Contains(e.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        if (existing.Count > 0 && !options.ReplaceExisting)
            throw new TransferException($"Already in the SQLite file: {string.Join(", ", existing.Select(e => e.Name))}. Turn on replacing existing tables, or choose another file.");
        foreach (var (name, type) in existing) await sqlite.ExecuteAsync($"DROP {type} {Sql.SqliteId(name)}", ct);
    }

    internal static string BuildCreateTable(TableSchema table, List<string> selected, TransferOptions options, TransferSession session)
    {
        var lines = new List<string>();
        var autoKey = table.PrimaryKey.Count == 1 && table.Column(table.PrimaryKey[0]).IsAutoIncrement;
        foreach (var c in table.Columns)
        {
            var mapped = SqliteTypeMapper.Map(c);
            if (mapped.Warning is not null) session.Warn(table.Name, mapped.Warning);

            var line = new StringBuilder("  ").Append(Sql.SqliteId(c.Name)).Append(' ');
            if (c.IsAutoIncrement && autoKey)
            {
                lines.Add(line.Append("INTEGER PRIMARY KEY AUTOINCREMENT").ToString());
                continue;
            }
            line.Append(mapped.Declaration);
            if (!c.IsNullable) line.Append(" NOT NULL");
            if (SqliteTypeMapper.MapDefault(c.Default, out var unsupported) is { } value) line.Append(" DEFAULT ").Append(value);
            if (c.IgnoresCase) line.Append(" COLLATE NOCASE");
            lines.Add(line.ToString());

            if (unsupported) session.Warn(table.Name, $"The default of '{c.Name}' ({c.Default!.Value}) was dropped.");
            if (c.IsAutoIncrement) session.Warn(table.Name, $"'{c.Name}' no longer numbers itself: SQLite only does that for a single-column primary key.");
            if (c.IsGenerated) session.Warn(table.Name, $"'{c.Name}' was a generated column; its current values are stored as ordinary data.");
            if (c.UpdatesTimestamp) session.Warn(table.Name, $"'{c.Name}' no longer updates itself when a row changes.");
        }

        if (table.PrimaryKey.Count > 0 && !autoKey)
            lines.Add($"  PRIMARY KEY ({string.Join(", ", table.PrimaryKey.Select(Sql.SqliteId))})");

        if (options.IncludeForeignKeys)
        {
            foreach (var fk in table.ForeignKeys)
            {
                if (!selected.Contains(fk.ReferencedTable, StringComparer.OrdinalIgnoreCase))
                {
                    session.Warn(table.Name, $"Foreign key '{fk.Name}' was skipped: '{fk.ReferencedTable}' is not part of this transfer.");
                    continue;
                }
                lines.Add($"  CONSTRAINT {Sql.SqliteId(fk.Name)} FOREIGN KEY ({string.Join(", ", fk.Columns.Select(Sql.SqliteId))}) " +
                          $"REFERENCES {Sql.SqliteId(fk.ReferencedTable)} ({string.Join(", ", fk.ReferencedColumns.Select(Sql.SqliteId))}) " +
                          $"ON UPDATE {fk.OnUpdate} ON DELETE {fk.OnDelete}");
            }
        }
        return $"CREATE TABLE {Sql.SqliteId(table.Name)} (\n{string.Join(",\n", lines)}\n)";
    }

    private static async Task CopyTableAsync(
        MySqlConnection maria, SqliteConnection sqlite, SqliteTransaction transaction, TableSchema table, List<string> selected,
        TransferOptions options, Dictionary<string, long> counts, TransferSession session, CancellationToken ct)
    {
        foreach (var warning in table.Warnings) session.Warn(table.Name, warning);
        await sqlite.ExecuteAsync(BuildCreateTable(table, selected, options, session), ct);
        if (!options.IncludeData)
        {
            session.Results.Add(new TableResult(table.Name, 0, 0));
            return;
        }

        var mapped = table.Columns.Select(SqliteTypeMapper.Map).ToArray();
        await using var insert = sqlite.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = $"INSERT INTO {Sql.SqliteId(table.Name)} ({string.Join(", ", table.Columns.Select(c => Sql.SqliteId(c.Name)))}) " +
                             $"VALUES ({string.Join(", ", mapped.Select((_, i) => $"$p{i}"))})";
        var parameters = mapped.Select((_, i) => insert.Parameters.Add(new SqliteParameter($"$p{i}", DBNull.Value))).ToArray();
        insert.Prepare();

        await using var select = maria.CreateCommand();
        select.CommandText = $"SELECT {string.Join(", ", mapped.Select(m => m.Select))} FROM {Sql.MariaId(table.Name)}";
        await using (var rows = await select.ExecuteReaderAsync(ct))
        {
            while (await rows.ReadAsync(ct))
            {
                for (var i = 0; i < mapped.Length; i++)
                {
                    try
                    {
                        parameters[i].Value = rows.IsDBNull(i) ? DBNull.Value : mapped[i].Convert(rows.GetValue(i));
                    }
                    catch (OverflowException ex)
                    {
                        throw new TransferException($"{table.Name}.{table.Columns[i].Name}: {ex.Message}.", ex);
                    }
                }
                try
                {
                    insert.ExecuteNonQuery();
                }
                catch (SqliteException ex)
                {
                    throw new TransferException($"Could not write a row to '{table.Name}': {ex.Message}", ex);
                }
                session.AddRow();
            }
        }
        session.Verify(table.Name, counts[table.Name], (long)(await sqlite.ScalarAsync($"SELECT COUNT(*) FROM {Sql.SqliteId(table.Name)}", ct))!);
    }

    private static async Task CreateIndexesAsync(SqliteConnection sqlite, List<TableSchema> tables, CancellationToken ct)
    {
        // MariaDB index names are unique per table, SQLite's across the whole file.
        var used = new HashSet<string>(await sqlite.QueryAsync("SELECT name FROM sqlite_master", r => r.GetString(0), ct), StringComparer.OrdinalIgnoreCase);
        foreach (var table in tables)
        {
            foreach (var index in table.Indexes)
            {
                var name = index.Name;
                for (var n = 1; !used.Add(name); n++) name = $"{table.Name}_{index.Name}{(n == 1 ? "" : $"_{n}")}";
                await sqlite.ExecuteAsync($"CREATE {(index.IsUnique ? "UNIQUE " : "")}INDEX {Sql.SqliteId(name)} ON {Sql.SqliteId(table.Name)} " +
                    $"({string.Join(", ", index.Columns.Select(c => Sql.SqliteId(c.Name) + (c.Descending ? " DESC" : "")))})", ct);
            }
        }
    }

    private static async Task CreateViewAsync(string database, SqliteConnection sqlite, ViewSchema view, TransferOptions options, CancellationToken ct)
    {
        var id = Sql.SqliteId(view.Name);
        // A savepoint keeps an existing view in place if the new one turns out not to work.
        await sqlite.ExecuteAsync("SAVEPOINT new_view", ct);
        try
        {
            if (options.ReplaceExisting) await sqlite.ExecuteAsync($"DROP VIEW IF EXISTS {id}", ct);
            await sqlite.ExecuteAsync($"CREATE VIEW {id} AS {view.Sql.Replace(Sql.MariaId(database) + ".", "")}", ct);
            // SQLite only checks a view's SQL when it is used.
            await sqlite.ScalarAsync($"SELECT * FROM {id} LIMIT 1", ct);
            await sqlite.ExecuteAsync("RELEASE new_view", ct);
        }
        catch
        {
            await sqlite.ExecuteAsync("ROLLBACK TO new_view; RELEASE new_view", CancellationToken.None);
            throw;
        }
    }
}
