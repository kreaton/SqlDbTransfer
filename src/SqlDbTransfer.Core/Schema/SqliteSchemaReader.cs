using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace SqlDbTransfer.Core.Schema;

/// <summary>Reads table definitions from a SQLite database file.</summary>
internal sealed partial class SqliteSchemaReader(SqliteConnection connection)
{
    public async Task<List<TableInfo>> ListTablesAsync(CancellationToken ct)
    {
        var names = await connection.QueryAsync(
            "SELECT name FROM pragma_table_list WHERE schema = 'main' AND type = 'table' AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\' ORDER BY name",
            r => r.GetString(0), ct);
        var tables = new List<TableInfo>();
        foreach (var name in names)
            tables.Add(new TableInfo(name, (long)(await connection.ScalarAsync($"SELECT COUNT(*) FROM {Sql.SqliteId(name)}", ct))!, false));
        return tables;
    }

    public Task<List<ViewSchema>> ReadViewsAsync(CancellationToken ct) => connection.QueryAsync(
        "SELECT name, sql FROM sqlite_master WHERE type = 'view' ORDER BY rowid",
        r => new ViewSchema(r.GetString(0), r.GetString(1)), ct);

    public async Task<List<string>> ReadUnsupportedObjectsAsync(CancellationToken ct)
    {
        var result = new List<string>();
        var triggers = (long)(await connection.ScalarAsync("SELECT COUNT(*) FROM sqlite_master WHERE type = 'trigger'", ct))!;
        if (triggers > 0) result.Add($"Not transferred: {triggers} x trigger.");
        result.AddRange(await connection.QueryAsync(
            "SELECT name FROM pragma_table_list WHERE schema = 'main' AND type = 'virtual'",
            r => $"Not transferred: virtual table '{r.GetString(0)}'.", ct));
        return result;
    }

    public async Task<TableSchema> ReadTableAsync(string table, CancellationToken ct)
    {
        var t = ("$t", (object)table);
        var warnings = new List<string>();
        var createSql = (await connection.QueryAsync(
            "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = $t COLLATE NOCASE", r => r.GetString(0), ct, t))
            .FirstOrDefault() ?? throw new TransferException($"Table '{table}' was not found in the SQLite file.");
        if (CheckClause().IsMatch(createSql)) warnings.Add("CHECK constraints were not transferred.");

        var rows = await connection.QueryAsync(
            "SELECT name, type, \"notnull\" AS nn, dflt_value, pk, hidden FROM pragma_table_xinfo($t) ORDER BY cid",
            r => (Name: r.Str("name")!, Type: r.Str("type"), NotNull: r.Long("nn") != 0, Default: r.Str("dflt_value"),
                  Pk: r.Long("pk"), Hidden: r.Long("hidden")), ct, t);

        var primaryKey = rows.Where(r => r.Pk > 0).OrderBy(r => r.Pk).Select(r => r.Name).ToList();
        var indexRows = await connection.QueryAsync(
            "SELECT name, \"unique\" AS u, origin, partial FROM pragma_index_list($t) ORDER BY seq DESC",
            r => (Name: r.Str("name")!, Unique: r.Long("u") != 0, Origin: r.Str("origin")!, Partial: r.Long("partial") != 0), ct, t);

        // An INTEGER PRIMARY KEY is an alias for the rowid: it has no index of its own and numbers itself.
        var rowIdAlias = primaryKey.Count == 1
            && rows.Any(r => r.Pk > 0 && "INTEGER".Equals(r.Type, StringComparison.OrdinalIgnoreCase))
            && indexRows.All(i => i.Origin != "pk")
            && !(await connection.QueryAsync("SELECT wr FROM pragma_table_list WHERE schema = 'main' AND name = $t COLLATE NOCASE", r => r.GetInt64(0) != 0, ct, t)).First();

        var columns = rows.Where(r => r.Hidden != 1).Select(r => new ColumnSchema
        {
            Name = r.Name,
            Type = TypeSpec.Parse(r.Type),
            IsNullable = !r.NotNull && r.Pk == 0,
            Default = ParseDefault(r.Default),
            IsAutoIncrement = rowIdAlias && r.Pk > 0,
            IsGenerated = r.Hidden is 2 or 3,
            IgnoresCase = ReadCollation(table, r.Name).Equals("NOCASE", StringComparison.OrdinalIgnoreCase),
        }).ToList();

        var indexes = new List<IndexSchema>();
        foreach (var index in indexRows.Where(i => i.Origin != "pk"))
        {
            var parts = await connection.QueryAsync(
                "SELECT name, \"desc\" AS d FROM pragma_index_xinfo($t) WHERE key = 1 ORDER BY seqno",
                r => (Name: r.Str("name"), Desc: r.Long("d") != 0), ct, ("$t", index.Name));
            if (parts.Any(p => p.Name is null))
            {
                warnings.Add($"Index '{index.Name}' was skipped: it is built on an expression.");
                continue;
            }
            if (index.Partial)
                warnings.Add($"Index '{index.Name}' had a WHERE clause; it was created as a plain{(index.Unique ? ", non-unique" : "")} index over all rows.");
            var name = index.Origin == "u" ? $"uq_{table}_{string.Join('_', parts.Select(p => p.Name))}" : index.Name;
            indexes.Add(new IndexSchema(name, index.Unique && !index.Partial, [.. parts.Select(p => new IndexColumn(p.Name!, p.Desc))]));
        }

        var keyRows = await connection.QueryAsync(
            "SELECT id, \"table\" AS rt, \"from\" AS f, \"to\" AS rc, on_update AS u, on_delete AS d FROM pragma_foreign_key_list($t) ORDER BY id DESC, seq",
            r => (Id: r.Long("id"), Table: r.Str("rt")!, Column: r.Str("f")!, RefColumn: r.Str("rc"), Update: r.Str("u")!, Delete: r.Str("d")!), ct, t);

        var foreignKeys = new List<ForeignKeySchema>();
        foreach (var g in keyRows.GroupBy(k => k.Id))
        {
            var f = g.First();
            // "REFERENCES parent" without columns means the parent's primary key.
            var referenced = f.RefColumn is null
                ? await connection.QueryAsync("SELECT name FROM pragma_table_info($t) WHERE pk > 0 ORDER BY pk", r => r.GetString(0), ct, ("$t", f.Table))
                : [.. g.Select(k => k.RefColumn!)];
            foreignKeys.Add(new ForeignKeySchema($"fk_{table}_{string.Join('_', g.Select(k => k.Column))}",
                [.. g.Select(k => k.Column)], f.Table, referenced, f.Update, f.Delete));
        }

        return new TableSchema
        {
            Name = table, Columns = columns, PrimaryKey = primaryKey, Indexes = indexes, ForeignKeys = foreignKeys, Warnings = warnings,
        };
    }

    private string ReadCollation(string table, string column) =>
        raw.sqlite3_table_column_metadata(connection.Handle!, "main", table, column, out _, out var collation, out _, out _, out _) == raw.SQLITE_OK
            ? collation : "BINARY";

    internal static ColumnDefault? ParseDefault(string? raw)
    {
        if (raw is null) return null;
        var text = raw.Trim();
        while (text.Length > 2 && text[0] == '(' && text[^1] == ')') text = text[1..^1].Trim();
        var upper = text.ToUpperInvariant();
        if (upper == "NULL") return null;
        if (upper is "TRUE" or "FALSE") return new ColumnDefault(DefaultKind.Number, upper == "TRUE" ? "1" : "0");
        if (upper == "CURRENT_TIMESTAMP" || NowCall().IsMatch(text)) return new ColumnDefault(DefaultKind.CurrentTimestamp, text);
        if (Sql.IsNumber(text)) return new ColumnDefault(DefaultKind.Number, text);
        if (StringLiteral().IsMatch(text)) return new ColumnDefault(DefaultKind.Text, Sql.Unquote(text, backslashEscapes: false));
        return new ColumnDefault(DefaultKind.Expression, text);
    }

    [GeneratedRegex(@"^datetime\s*\(\s*'now'\s*\)$", RegexOptions.IgnoreCase)]
    private static partial Regex NowCall();

    [GeneratedRegex("^(?:'(?:[^']|'')*'|\"(?:[^\"]|\"\")*\")$")]
    private static partial Regex StringLiteral();

    [GeneratedRegex(@"\bCHECK\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex CheckClause();
}
