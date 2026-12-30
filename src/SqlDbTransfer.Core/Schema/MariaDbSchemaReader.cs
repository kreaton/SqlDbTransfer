using System.Globalization;
using System.Text.RegularExpressions;
using MySqlConnector;

namespace SqlDbTransfer.Core.Schema;

/// <summary>Reads table definitions from a MariaDB or MySQL database.</summary>
internal sealed partial class MariaDbSchemaReader(MySqlConnection connection)
{
    private (string, object) Db => ("@db", connection.Database);

    public bool IsMariaDb { get; } = connection.ServerVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase);

    public Version Version { get; } = ParseVersion(connection.ServerVersion);

    /// <summary>MariaDB 10.2.7+ reports defaults as SQL literals; older servers and MySQL report bare text.</summary>
    private bool DefaultsAreQuoted => IsMariaDb && Version >= new Version(10, 2, 7);

    internal static Version ParseVersion(string text)
    {
        // Older MariaDB servers prefix the version with "5.5.5-" for replication compatibility.
        var m = VersionPattern().Match(text.StartsWith("5.5.5-", StringComparison.Ordinal) ? text[6..] : text);
        return m.Success ? Version.Parse(m.Value) : new Version(0, 0, 0);
    }

    public Task<List<TableInfo>> ListTablesAsync(CancellationToken ct) => connection.QueryAsync(
        """
        SELECT TABLE_NAME AS n, COALESCE(TABLE_ROWS, 0) AS c FROM information_schema.TABLES
        WHERE TABLE_SCHEMA = @db AND TABLE_TYPE IN ('BASE TABLE', 'SYSTEM VERSIONED') ORDER BY TABLE_NAME
        """, r => new TableInfo(r.Str("n")!, r.Long("c"), true), ct, Db);

    public Task<List<ViewSchema>> ReadViewsAsync(CancellationToken ct) => connection.QueryAsync(
        "SELECT TABLE_NAME AS n, VIEW_DEFINITION AS d FROM information_schema.VIEWS WHERE TABLE_SCHEMA = @db ORDER BY TABLE_NAME",
        r => new ViewSchema(r.Str("n")!, r.Str("d") ?? ""), ct, Db);

    public async Task<List<string>> ReadUnsupportedObjectsAsync(CancellationToken ct)
    {
        var found = await connection.QueryAsync(
            """
            SELECT 'trigger' AS kind, COUNT(*) AS c FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = @db
            UNION ALL
            SELECT 'stored procedure or function', COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = @db
            """, r => (Kind: r.Str("kind")!, Count: r.Long("c")), ct, Db);
        return [.. found.Where(f => f.Count > 0).Select(f => $"Not transferred: {f.Count} x {f.Kind}.")];
    }

    public async Task<TableSchema> ReadTableAsync(string table, CancellationToken ct)
    {
        var t = ("@t", (object)table);
        var warnings = new List<string>();

        var columns = await connection.QueryAsync(
            """
            SELECT COLUMN_NAME AS n, DATA_TYPE AS dt, COLUMN_TYPE AS ct, IS_NULLABLE AS nul, COLUMN_DEFAULT AS def,
                   EXTRA AS ex, COLLATION_NAME AS coll, CHARACTER_MAXIMUM_LENGTH AS len
            FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = @db AND TABLE_NAME = @t ORDER BY ORDINAL_POSITION
            """,
            r =>
            {
                var extra = r.Str("ex") ?? "";
                var dataType = r.Str("dt")!.ToUpperInvariant();
                var type = dataType is "ENUM" or "SET"
                    ? new TypeSpec(dataType, (int)Math.Min(r.Long("len"), int.MaxValue))
                    : TypeSpec.Parse(r.Str("ct")) with { Name = dataType };
                return new ColumnSchema
                {
                    Name = r.Str("n")!,
                    Type = type,
                    IsNullable = r.Str("nul") == "YES",
                    Default = ParseDefault(r.Str("def"), type, extra, DefaultsAreQuoted),
                    IsAutoIncrement = extra.Contains("auto_increment", StringComparison.OrdinalIgnoreCase),
                    IsGenerated = extra.Contains("STORED", StringComparison.OrdinalIgnoreCase)
                               || extra.Contains("VIRTUAL", StringComparison.OrdinalIgnoreCase)
                               || extra.Contains("PERSISTENT", StringComparison.OrdinalIgnoreCase),
                    UpdatesTimestamp = extra.Contains("on update", StringComparison.OrdinalIgnoreCase),
                    IgnoresCase = r.Str("coll")?.EndsWith("_ci", StringComparison.OrdinalIgnoreCase) == true,
                };
            }, ct, Db, t);

        if (columns.Count == 0) throw new TransferException($"Table '{table}' was not found in '{connection.Database}'.");

        var stats = await connection.QueryAsync(
            """
            SELECT INDEX_NAME AS i, NON_UNIQUE AS nu, COLUMN_NAME AS c, COLLATION AS o, SUB_PART AS p, INDEX_TYPE AS ty
            FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = @db AND TABLE_NAME = @t ORDER BY INDEX_NAME, SEQ_IN_INDEX
            """,
            r => (Index: r.Str("i")!, Unique: r.Long("nu") == 0, Column: r.Str("c"), Desc: r.Str("o") == "D",
                  Prefix: r.Str("p"), Kind: r.Str("ty") ?? ""), ct, Db, t);

        var primaryKey = new List<string>();
        var indexes = new List<IndexSchema>();
        foreach (var g in stats.GroupBy(s => s.Index))
        {
            var first = g.First();
            if (first.Index == "PRIMARY")
            {
                primaryKey.AddRange(g.Select(s => s.Column!));
            }
            else if (first.Kind is "FULLTEXT" or "SPATIAL" || g.Any(s => s.Column is null))
            {
                warnings.Add($"Index '{first.Index}' was skipped: {(first.Column is null ? "expression" : first.Kind)} indexes have no direct SQLite equivalent.");
            }
            else
            {
                if (first.Unique && g.Any(s => s.Prefix is not null))
                    warnings.Add($"Unique index '{first.Index}' covered only a prefix; in SQLite it covers the whole value.");
                indexes.Add(new IndexSchema(first.Index, first.Unique, [.. g.Select(s => new IndexColumn(s.Column!, s.Desc))]));
            }
        }

        var keyRows = await connection.QueryAsync(
            """
            SELECT k.CONSTRAINT_NAME AS n, k.COLUMN_NAME AS c, k.REFERENCED_TABLE_SCHEMA AS rs, k.REFERENCED_TABLE_NAME AS rt,
                   k.REFERENCED_COLUMN_NAME AS rc, r.UPDATE_RULE AS u, r.DELETE_RULE AS d
            FROM information_schema.KEY_COLUMN_USAGE k
            JOIN information_schema.REFERENTIAL_CONSTRAINTS r
              ON r.CONSTRAINT_SCHEMA = k.CONSTRAINT_SCHEMA AND r.CONSTRAINT_NAME = k.CONSTRAINT_NAME AND r.TABLE_NAME = k.TABLE_NAME
            WHERE k.TABLE_SCHEMA = @db AND k.TABLE_NAME = @t AND k.REFERENCED_TABLE_NAME IS NOT NULL
            ORDER BY k.CONSTRAINT_NAME, k.ORDINAL_POSITION
            """,
            r => (Name: r.Str("n")!, Column: r.Str("c")!, Schema: r.Str("rs")!, Table: r.Str("rt")!, RefColumn: r.Str("rc")!,
                  Update: r.Str("u")!, Delete: r.Str("d")!), ct, Db, t);

        var foreignKeys = new List<ForeignKeySchema>();
        foreach (var g in keyRows.GroupBy(k => k.Name))
        {
            var f = g.First();
            if (!f.Schema.Equals(connection.Database, StringComparison.OrdinalIgnoreCase))
                warnings.Add($"Foreign key '{f.Name}' was skipped: it points to another database ({f.Schema}).");
            else
                foreignKeys.Add(new ForeignKeySchema(f.Name, [.. g.Select(k => k.Column)], f.Table,
                    [.. g.Select(k => k.RefColumn)], f.Update, f.Delete));
        }

        var create = await connection.QueryAsync($"SHOW CREATE TABLE {Sql.MariaId(table)}", r => r.GetString(1), ct);
        // json_valid() checks are added automatically by MariaDB for JSON columns, so they are not worth a warning.
        if (CheckClause().Count(create[0]) > JsonCheck().Count(create[0]))
            warnings.Add("CHECK constraints were not transferred.");

        return new TableSchema
        {
            Name = table, Columns = columns, PrimaryKey = primaryKey, Indexes = indexes, ForeignKeys = foreignKeys, Warnings = warnings,
        };
    }

    internal static ColumnDefault? ParseDefault(string? raw, TypeSpec type, string extra, bool quoted)
    {
        if (raw is null) return null;
        if (quoted && raw.Equals("NULL", StringComparison.OrdinalIgnoreCase)) return null;
        if (raw.StartsWith("current_timestamp", StringComparison.OrdinalIgnoreCase))
            return new ColumnDefault(DefaultKind.CurrentTimestamp, raw);
        if (BitLiteral().Match(raw) is { Success: true } bits)
            return new ColumnDefault(DefaultKind.Number, Convert.ToUInt64(bits.Groups[1].Value, 2).ToString(CultureInfo.InvariantCulture));

        if (quoted)
        {
            if (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'')
                return new ColumnDefault(DefaultKind.Text, Sql.Unquote(raw, backslashEscapes: true));
            return new ColumnDefault(Sql.IsNumber(raw) ? DefaultKind.Number : DefaultKind.Expression, raw);
        }

        if (extra.Contains("DEFAULT_GENERATED", StringComparison.OrdinalIgnoreCase))
            return new ColumnDefault(DefaultKind.Expression, raw);
        var numeric = type.Name.EndsWith("INT", StringComparison.Ordinal) || type.Name is "DECIMAL" or "FLOAT" or "DOUBLE" or "YEAR";
        return new ColumnDefault(numeric && Sql.IsNumber(raw) ? DefaultKind.Number : DefaultKind.Text, raw);
    }

    [GeneratedRegex(@"^\d+\.\d+(\.\d+)?")]
    private static partial Regex VersionPattern();

    [GeneratedRegex("^b'([01]+)'$", RegexOptions.IgnoreCase)]
    private static partial Regex BitLiteral();

    [GeneratedRegex(@"\bCHECK \(")]
    private static partial Regex CheckClause();

    [GeneratedRegex(@"\bCHECK \(json_valid\(")]
    private static partial Regex JsonCheck();
}
