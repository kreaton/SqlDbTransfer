using System.Data;
using System.Text;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using SqlDbTransfer.Core.Schema;

namespace SqlDbTransfer.Core;

/// <summary>
/// Copies a SQLite file into a MariaDB database. MariaDB cannot roll back table changes, so the
/// data is loaded into temporary-named tables that replace the real ones only once all rows are in.
/// </summary>
public sealed class SqliteToMariaDbTransfer(string sqlitePath, MariaDbSettings target) : IDatabaseTransfer
{
    private const int MaxBatchRows = 1000;
    private const int MaxBatchParameters = 20_000;

    /// <summary>Row size InnoDB accepts is 65,535 bytes; this leaves room for the other columns.</summary>
    private const int MaxTextBytesPerRow = 48_000;

    private sealed record TablePlan(TableSchema Schema, Dictionary<string, MariaColumn> Columns, string LoadName);

    public async Task<IReadOnlyList<TableInfo>> ListTablesAsync(CancellationToken ct = default)
    {
        await using var sqlite = await OpenSourceAsync(ct);
        return await new SqliteSchemaReader(sqlite).ListTablesAsync(ct);
    }

    public async Task<TransferReport> RunAsync(
        TransferOptions options, IProgress<TransferProgress>? progress = null, CancellationToken ct = default)
    {
        var session = new TransferSession(progress);
        session.Stage("Reading schema");
        await using var sqlite = await OpenSourceAsync(ct);
        // One read transaction, so other programs writing to the file cannot change what is copied.
        await using var snapshot = sqlite.BeginTransaction(deferred: true);
        var reader = new SqliteSchemaReader(sqlite);
        var available = await reader.ListTablesAsync(ct);
        var names = TransferSession.SelectTables(available, options);
        var counts = available.ToDictionary(t => t.Name, t => t.RowCount);

        await using var maria = await TransferSession.OpenMariaDbAsync(target, ct);
        await maria.ExecuteAsync("SET SESSION sql_mode = 'STRICT_ALL_TABLES,NO_AUTO_VALUE_ON_ZERO,NO_ENGINE_SUBSTITUTION'", ct);
        await maria.ExecuteAsync("SET SESSION foreign_key_checks = 0", ct);
        var server = new MariaDbSchemaReader(maria);
        var existing = await FindExistingAsync(maria, names, options, ct);

        var plans = new List<TablePlan>();
        var runId = Guid.NewGuid().ToString("N")[..8];
        foreach (var name in names)
        {
            session.Stage("Analysing", name);
            plans.Add(await PlanTableAsync(sqlite, await reader.ReadTableAsync(name, ct), names, options, server, $"sdt_{runId}_{plans.Count}", ct));
        }
        if (options.IncludeForeignKeys) AlignForeignKeyTypes(plans);

        if (options.IncludeData) session.RowsTotal = names.Sum(n => counts[n]);
        var maxPacket = Convert.ToInt64(await maria.ScalarAsync("SELECT @@max_allowed_packet", ct));
        var loaded = new List<TablePlan>();
        try
        {
            foreach (var plan in plans)
            {
                session.Stage("Copying", plan.Schema.Name);
                LogTableNotes(plan, session);
                loaded.Add(plan);
                await RunSqlAsync(maria, BuildCreateTable(plan, session, server.IsMariaDb), $"create table '{plan.Schema.Name}'", ct);
                if (options.IncludeData)
                {
                    await CopyRowsAsync(sqlite, maria, plan, maxPacket, session, ct);
                    session.Verify(plan.Schema.Name, counts[plan.Schema.Name],
                        Convert.ToInt64(await maria.ScalarAsync($"SELECT COUNT(*) FROM {Sql.MariaId(plan.LoadName)}", ct)));
                }
                else
                {
                    session.Results.Add(new TableResult(plan.Schema.Name, 0, 0));
                }
            }

            if (options.IncludeIndexes)
            {
                foreach (var plan in plans.Where(p => p.Schema.Indexes.Count > 0))
                {
                    session.Stage("Creating indexes", plan.Schema.Name);
                    await CreateIndexesAsync(maria, plan, session, ct);
                }
            }

            // Last chance to cancel: from here on the target's own tables change.
            ct.ThrowIfCancellationRequested();
            session.Stage("Switching tables");
            // The originals are about to go, so from now on the loaded copies must survive any failure.
            loaded.Clear();
            await SwitchTablesAsync(maria, plans, existing);
        }
        finally
        {
            foreach (var plan in loaded) await DropQuietlyAsync(maria, plan.LoadName);
        }

        if (options.IncludeForeignKeys)
        {
            session.Stage("Creating foreign keys");
            await maria.ExecuteAsync("SET SESSION foreign_key_checks = 1", CancellationToken.None);
            foreach (var plan in plans) await CreateForeignKeysAsync(maria, plan, names, session);
        }
        if (options.IncludeViews)
        {
            session.Stage("Creating views");
            // ANSI mode makes MariaDB read "quoted" names and the || operator the way SQLite does.
            await maria.ExecuteAsync("SET SESSION sql_mode = 'ANSI,STRICT_ALL_TABLES'", CancellationToken.None);
            await ViewCopier.CopyAsync(await reader.ReadViewsAsync(CancellationToken.None), session, async view =>
            {
                if (options.ReplaceExisting) await maria.ExecuteAsync($"DROP VIEW IF EXISTS {Sql.MariaId(view.Name)}", CancellationToken.None);
                await maria.ExecuteAsync(view.Sql, CancellationToken.None);
            });
        }
        foreach (var text in await reader.ReadUnsupportedObjectsAsync(CancellationToken.None)) session.Warn(null, text);
        session.Stage("Done");
        return session.Finish();
    }

    private async Task<SqliteConnection> OpenSourceAsync(CancellationToken ct)
    {
        if (!File.Exists(sqlitePath)) throw new TransferException($"The file '{sqlitePath}' does not exist.");
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = sqlitePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ConnectionString);
        try
        {
            await connection.OpenAsync(ct);
            await connection.ScalarAsync("SELECT COUNT(*) FROM sqlite_master", ct);
            return connection;
        }
        catch (SqliteException ex)
        {
            await connection.DisposeAsync();
            throw new TransferException($"Could not open '{sqlitePath}' as a SQLite database: {ex.Message}", ex);
        }
    }

    private static async Task<List<(string Name, bool IsView)>> FindExistingAsync(
        MySqlConnection maria, List<string> names, TransferOptions options, CancellationToken ct)
    {
        // Compare the way the server does: table names ignore case on Windows and macOS servers.
        var comparer = Convert.ToInt32(await maria.ScalarAsync("SELECT @@lower_case_table_names", ct)) == 0
            ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var existing = (await maria.QueryAsync(
                "SELECT TABLE_NAME AS n, TABLE_TYPE AS t FROM information_schema.TABLES WHERE TABLE_SCHEMA = @db",
                r => (Name: r.Str("n")!, IsView: r.Str("t") == "VIEW"), ct, ("@db", maria.Database)))
            .Where(e => names.Contains(e.Name, comparer)).ToList();
        if (existing.Count > 0 && !options.ReplaceExisting)
            throw new TransferException($"Already in '{maria.Database}': {string.Join(", ", existing.Select(e => e.Name))}. Turn on replacing existing tables, or choose another database.");
        return existing;
    }

    private static async Task<TablePlan> PlanTableAsync(SqliteConnection sqlite, TableSchema table, List<string> selected,
        TransferOptions options, MariaDbSchemaReader server, string loadName, CancellationToken ct)
    {
        var profile = await ColumnProfile.ReadAsync(sqlite, table, ct);

        var keys = new HashSet<string>(table.PrimaryKey, StringComparer.OrdinalIgnoreCase);
        if (options.IncludeIndexes) keys.UnionWith(table.Indexes.SelectMany(i => i.Columns.Select(c => c.Name)));
        if (options.IncludeForeignKeys)
            keys.UnionWith(table.ForeignKeys.Where(f => selected.Contains(f.ReferencedTable, StringComparer.OrdinalIgnoreCase)).SelectMany(f => f.Columns));

        var columns = table.Columns.ToDictionary(c => c.Name,
            c => c.IsAutoIncrement
                ? MariaDbTypeMapper.Integer("BIGINT")
                : MariaDbTypeMapper.Map(c, profile[c.Name], keys.Contains(c.Name), server.IsMariaDb, server.Version),
            StringComparer.OrdinalIgnoreCase);

        // Many wide VARCHARs can exceed the row size limit; LONGTEXT is stored outside the row.
        while (columns.Values.Where(c => c.Family == MariaFamily.Text).Sum(c => (long)c.Bytes) > MaxTextBytesPerRow)
        {
            var widest = columns.Where(c => c.Value.Family == MariaFamily.Text && !keys.Contains(c.Key)).OrderByDescending(c => c.Value.Size).FirstOrDefault();
            if (widest.Key is null) break;
            columns[widest.Key] = MariaDbTypeMapper.LongText() with { Collation = widest.Value.Collation, Warning = widest.Value.Warning };
        }
        return new TablePlan(table, columns, loadName);
    }

    /// <summary>MariaDB requires both sides of a foreign key to have matching types; SQLite does not.</summary>
    private static void AlignForeignKeyTypes(List<TablePlan> plans)
    {
        var byName = plans.ToDictionary(p => p.Schema.Name, StringComparer.OrdinalIgnoreCase);
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var plan in plans)
            foreach (var fk in plan.Schema.ForeignKeys)
            {
                if (!byName.TryGetValue(fk.ReferencedTable, out var parentPlan)) continue;
                foreach (var (childName, parentName) in fk.Columns.Zip(fk.ReferencedColumns))
                {
                    if (!parentPlan.Columns.TryGetValue(parentName, out var parent)) continue;
                    var child = plan.Columns[childName];
                    if (child.Family == MariaFamily.Integer && parent.Family == MariaFamily.Integer && child.TypeName != parent.TypeName)
                    {
                        // BIGINT holds every integer SQLite can store, so widening both sides is always safe.
                        plan.Columns[childName] = child with { TypeName = "BIGINT" };
                        parentPlan.Columns[parentName] = parent with { TypeName = "BIGINT" };
                        changed = true;
                    }
                    else if (child.Collation is not null && parent.Collation is not null && child.Collation != parent.Collation)
                    {
                        plan.Columns[childName] = child with { Collation = parent.Collation };
                        changed = true;
                    }
                }
            }
        }
    }

    private static void LogTableNotes(TablePlan plan, TransferSession session)
    {
        var name = plan.Schema.Name;
        foreach (var warning in plan.Schema.Warnings) session.Warn(name, warning);
        foreach (var column in plan.Schema.Columns)
        {
            if (plan.Columns[column.Name].Warning is { } warning) session.Warn(name, warning);
            if (column.IsGenerated) session.Warn(name, $"'{column.Name}' was a generated column; its current values are stored as ordinary data.");
        }
    }

    private static string BuildCreateTable(TablePlan plan, TransferSession session, bool isMariaDb)
    {
        var lines = new List<string>();
        foreach (var c in plan.Schema.Columns)
        {
            var target = plan.Columns[c.Name];
            var line = new StringBuilder("  ").Append(Sql.MariaId(c.Name)).Append(' ').Append(target.Sql);
            if (target.Collation is not null) line.Append(" CHARACTER SET utf8mb4 COLLATE ").Append(target.Collation);
            line.Append(c.IsNullable ? " NULL" : " NOT NULL");
            if (c.IsAutoIncrement)
            {
                line.Append(" AUTO_INCREMENT");
            }
            else if (c.Default is not null)
            {
                if (MariaDbTypeMapper.MapDefault(c.Default, target, isMariaDb) is { } value) line.Append(" DEFAULT ").Append(value);
                else session.Warn(plan.Schema.Name, $"The default of '{c.Name}' ({c.Default.Value}) was dropped.");
            }
            lines.Add(line.ToString());
        }
        if (plan.Schema.PrimaryKey.Count > 0)
            lines.Add($"  PRIMARY KEY ({string.Join(", ", plan.Schema.PrimaryKey.Select(Sql.MariaId))})");
        return $"CREATE TABLE {Sql.MariaId(plan.LoadName)} (\n{string.Join(",\n", lines)}\n) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4";
    }

    private static async Task CopyRowsAsync(
        SqliteConnection sqlite, MySqlConnection maria, TablePlan plan, long maxPacket, TransferSession session, CancellationToken ct)
    {
        var columns = plan.Schema.Columns;
        var targets = columns.Select(c => plan.Columns[c.Name]).ToArray();
        var rowsPerBatch = Math.Clamp(MaxBatchParameters / columns.Count, 1, MaxBatchRows);
        // Escaping can double the size of a value, so stay well below what the server accepts.
        var bytesPerBatch = Math.Min(maxPacket / 4, 8_000_000);
        var insertHead = $"INSERT INTO {Sql.MariaId(plan.LoadName)} ({string.Join(", ", columns.Select(c => Sql.MariaId(c.Name)))}) VALUES ";

        await using var select = sqlite.CreateCommand();
        select.CommandText = $"SELECT {string.Join(", ", columns.Select(c => Sql.SqliteId(c.Name)))} FROM {Sql.SqliteId(plan.Schema.Name)}";
        await using var rows = await select.ExecuteReaderAsync(ct);

        await using var transaction = await maria.BeginTransactionAsync(ct);
        await using var insert = maria.CreateCommand();
        insert.Transaction = transaction;
        var sql = new StringBuilder(insertHead);
        int batchRows = 0;
        long batchBytes = 0;

        async Task FlushAsync()
        {
            if (batchRows == 0) return;
            insert.CommandText = sql.ToString();
            try
            {
                await insert.ExecuteNonQueryAsync(ct);
            }
            catch (MySqlException ex) when (!ct.IsCancellationRequested)
            {
                throw new TransferException($"Could not write rows to '{plan.Schema.Name}': {ex.Message}", ex);
            }
            for (var i = 0; i < batchRows; i++) session.AddRow();
            insert.Parameters.Clear();
            sql.Clear().Append(insertHead);
            (batchRows, batchBytes) = (0, 0);
        }

        while (await rows.ReadAsync(ct))
        {
            sql.Append(batchRows == 0 ? "(" : ", (");
            for (var i = 0; i < targets.Length; i++)
            {
                var value = rows.IsDBNull(i) ? DBNull.Value : targets[i].Convert(rows.GetValue(i));
                var name = $"@p{insert.Parameters.Count}";
                insert.Parameters.AddWithValue(name, value);
                sql.Append(i == 0 ? "" : ", ").Append(name);
                batchBytes += value switch { string s => s.Length, byte[] b => b.Length, _ => 8 };
            }
            sql.Append(')');
            batchRows++;
            if (batchRows >= rowsPerBatch || batchBytes >= bytesPerBatch) await FlushAsync();
        }
        await FlushAsync();
        await transaction.CommitAsync(ct);
    }

    private static async Task CreateIndexesAsync(MySqlConnection maria, TablePlan plan, TransferSession session, CancellationToken ct)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var index in plan.Schema.Indexes)
        {
            var columns = index.Columns.Select(c => (c.Name, c.Descending, Target: plan.Columns[c.Name])).ToList();
            // Plain indexes on long values cover just the start of each one. Unique indexes must cover it all.
            var usePrefix = !index.IsUnique && (columns.Any(c => c.Target.IsLong) || columns.Sum(c => c.Target.Bytes) > MariaDbTypeMapper.MaxKeyBytes);
            var budget = MariaDbTypeMapper.MaxKeyBytes / columns.Count;

            string Part((string Name, bool Descending, MariaColumn Target) c)
            {
                var isText = c.Target.Collation is not null;
                var limit = Math.Min(isText ? budget / 4 : budget, 255);
                var sized = c.Target.IsLong || c.Target.Family is MariaFamily.Text or MariaFamily.Binary && c.Target.Size > limit;
                return Sql.MariaId(c.Name) + (usePrefix && sized ? $"({limit})" : "") + (c.Descending ? " DESC" : "");
            }

            var name = UniqueName(index.Name, used);
            try
            {
                await maria.ExecuteAsync($"CREATE {(index.IsUnique ? "UNIQUE " : "")}INDEX {Sql.MariaId(name)} ON {Sql.MariaId(plan.LoadName)} " +
                                         $"({string.Join(", ", columns.Select(Part))})", ct);
            }
            catch (MySqlException ex) when (!ct.IsCancellationRequested)
            {
                session.Warn(plan.Schema.Name, $"{(index.IsUnique ? "Unique index" : "Index")} '{index.Name}' could not be created: {ex.Message}");
            }
        }
    }

    private static async Task CreateForeignKeysAsync(MySqlConnection maria, TablePlan plan, List<string> selected, TransferSession session)
    {
        var used = new HashSet<string>(await maria.QueryAsync(
            "SELECT CONSTRAINT_NAME FROM information_schema.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = @db",
            r => r.GetString(0), CancellationToken.None, ("@db", maria.Database)), StringComparer.OrdinalIgnoreCase);
        foreach (var fk in plan.Schema.ForeignKeys)
        {
            // SQLite lets a foreign key spell the table name in a different case.
            var parent = selected.FirstOrDefault(n => n.Equals(fk.ReferencedTable, StringComparison.OrdinalIgnoreCase));
            if (parent is null)
            {
                session.Warn(plan.Schema.Name, $"Foreign key on {string.Join(", ", fk.Columns)} was skipped: '{fk.ReferencedTable}' is not part of this transfer.");
                continue;
            }
            string Rule(string rule)
            {
                if (rule != "SET DEFAULT") return rule;
                session.Warn(plan.Schema.Name, $"Foreign key on {string.Join(", ", fk.Columns)}: SET DEFAULT is not supported and became NO ACTION.");
                return "NO ACTION";
            }
            try
            {
                await maria.ExecuteAsync($"ALTER TABLE {Sql.MariaId(plan.Schema.Name)} ADD CONSTRAINT {Sql.MariaId(UniqueName(fk.Name, used))} " +
                    $"FOREIGN KEY ({string.Join(", ", fk.Columns.Select(Sql.MariaId))}) REFERENCES {Sql.MariaId(parent)} ({string.Join(", ", fk.ReferencedColumns.Select(Sql.MariaId))}) " +
                    $"ON UPDATE {Rule(fk.OnUpdate)} ON DELETE {Rule(fk.OnDelete)}", CancellationToken.None);
            }
            catch (MySqlException ex)
            {
                session.Warn(plan.Schema.Name, $"Foreign key on {string.Join(", ", fk.Columns)} could not be created: {ex.Message}");
            }
        }
    }

    private static async Task SwitchTablesAsync(MySqlConnection maria, List<TablePlan> plans, List<(string Name, bool IsView)> existing)
    {
        if (plans.Count == 0) return;
        try
        {
            foreach (var (name, isView) in existing)
                await maria.ExecuteAsync($"DROP {(isView ? "VIEW" : "TABLE")} {Sql.MariaId(name)}", CancellationToken.None);
            await maria.ExecuteAsync("RENAME TABLE " + string.Join(", ",
                plans.Select(p => $"{Sql.MariaId(p.LoadName)} TO {Sql.MariaId(p.Schema.Name)}")), CancellationToken.None);
        }
        catch (MySqlException ex)
        {
            throw new TransferException($"Could not switch to the new tables: {ex.Message} The copied data was kept in: " +
                string.Join(", ", plans.Select(p => $"{p.LoadName} (for {p.Schema.Name})")) + ".", ex);
        }
    }

    /// <summary>MariaDB names are at most 64 characters long.</summary>
    private static string UniqueName(string name, HashSet<string> used)
    {
        var candidate = name.Length <= 64 ? name : name[..64];
        for (var n = 2; !used.Add(candidate); n++) candidate = $"{name[..Math.Min(name.Length, 60)]}_{n}";
        return candidate;
    }

    private static async Task RunSqlAsync(MySqlConnection maria, string sql, string action, CancellationToken ct)
    {
        try
        {
            await maria.ExecuteAsync(sql, ct);
        }
        catch (MySqlException ex) when (!ct.IsCancellationRequested)
        {
            throw new TransferException($"Could not {action}: {ex.Message}", ex);
        }
    }

    private static async Task DropQuietlyAsync(MySqlConnection maria, string table)
    {
        try
        {
            // The connection may be broken after a failure, so clean up over a fresh one if needed.
            if (maria.State != ConnectionState.Open) await maria.OpenAsync();
            await maria.ExecuteAsync("SET SESSION foreign_key_checks = 0", CancellationToken.None);
            await maria.ExecuteAsync($"DROP TABLE IF EXISTS {Sql.MariaId(table)}", CancellationToken.None);
        }
        catch (Exception ex) when (ex is MySqlException or InvalidOperationException)
        {
            // Report the original failure rather than this one.
        }
    }
}
