using System.Data.Common;
using System.Globalization;
using System.Text;

namespace SqlDbTransfer.Core.Schema;

/// <summary>Quoting and small ADO.NET helpers.</summary>
internal static class Sql
{
    public static string SqliteId(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
    public static string MariaId(string name) => "`" + name.Replace("`", "``") + "`";
    public static string SqliteText(string value) => "'" + value.Replace("'", "''") + "'";
    public static string MariaText(string value) => "'" + value.Replace("\\", "\\\\").Replace("'", "''") + "'";

    public static bool IsNumber(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d);

    /// <summary>Decodes a quoted SQL string literal, optionally honouring backslash escapes.</summary>
    public static string Unquote(string literal, bool backslashEscapes)
    {
        var quote = literal[0];
        var body = literal[1..^1];
        var result = new StringBuilder(body.Length);
        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (c == quote && i + 1 < body.Length && body[i + 1] == quote)
            {
                i++;
            }
            else if (backslashEscapes && c == '\\' && i + 1 < body.Length)
            {
                c = body[++i] switch { 'n' => '\n', 'r' => '\r', 't' => '\t', '0' => '\0', 'Z' => '\x1a', var other => other };
            }
            result.Append(c);
        }
        return result.ToString();
    }

    public static async Task<int> ExecuteAsync(this DbConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteNonQueryAsync(ct);
    }

    public static async Task<object?> ScalarAsync(this DbConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(ct);
    }

    public static async Task<List<T>> QueryAsync<T>(
        this DbConnection connection, string sql, Func<DbDataReader, T> map, CancellationToken ct,
        params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var p = command.CreateParameter();
            p.ParameterName = name;
            p.Value = value;
            command.Parameters.Add(p);
        }
        var rows = new List<T>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(map(reader));
        return rows;
    }

    public static string? Str(this DbDataReader r, string column)
    {
        var i = r.GetOrdinal(column);
        return r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture);
    }

    public static long Long(this DbDataReader r, string column) =>
        Convert.ToInt64(r.GetValue(r.GetOrdinal(column)), CultureInfo.InvariantCulture);
}
