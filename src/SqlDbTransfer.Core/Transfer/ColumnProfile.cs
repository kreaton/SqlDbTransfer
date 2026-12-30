using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SqlDbTransfer.Core.Schema;

namespace SqlDbTransfer.Core;

/// <summary>
/// What a SQLite column really contains. SQLite does not enforce declared types,
/// so the MariaDB type is chosen from the data as well as the declaration.
/// </summary>
internal sealed record ColumnProfile
{
    public static readonly ColumnProfile Empty = new();

    public bool HasInteger { get; init; }
    public bool HasReal { get; init; }
    public bool HasText { get; init; }
    public bool HasBlob { get; init; }
    public long MinInteger { get; init; }
    public long MaxInteger { get; init; }
    public long MaxLength { get; init; }

    /// <summary>True when every value fits the declared date, decimal or UUID type.</summary>
    public bool FitsDeclaration { get; init; } = true;

    /// <summary>True when any text contains a dot; for dates and times that means fractional seconds.</summary>
    public bool HasFraction { get; init; }

    public bool IsEmpty => !(HasInteger || HasReal || HasText || HasBlob);
    public bool OnlyIntegers => !(HasReal || HasText || HasBlob);
    public bool OnlyNumbers => !(HasText || HasBlob);
    public bool OnlyText => !(HasInteger || HasReal || HasBlob);

    private const int ColumnsPerQuery = 100;

    public static async Task<Dictionary<string, ColumnProfile>> ReadAsync(SqliteConnection connection, TableSchema table, CancellationToken ct)
    {
        connection.CreateFunction<string, int, int, object?, bool>("sdt_fits", ValueRules.Fits, isDeterministic: true);
        var result = new Dictionary<string, ColumnProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in table.Columns.Chunk(ColumnsPerQuery))
        {
            var sql = new StringBuilder("SELECT ");
            sql.AppendJoin(", ", chunk.Select(c =>
            {
                var id = Sql.SqliteId(c.Name);
                var type = c.Type.Name == "DECIMALTEXT" ? "DECIMAL" : c.Type.Name;
                var fits = ValueRules.Applies(type)
                    ? $"MIN(CASE WHEN {id} IS NULL THEN 1 ELSE sdt_fits({Sql.SqliteText(type)}, {c.Type.Length ?? -1}, {c.Type.Scale ?? -1}, {id}) END)"
                    : "1";
                return $"MAX(typeof({id})='integer'), MAX(typeof({id})='real'), MAX(typeof({id})='text'), MAX(typeof({id})='blob'), " +
                       $"MIN(CASE WHEN typeof({id})='integer' THEN {id} END), MAX(CASE WHEN typeof({id})='integer' THEN {id} END), " +
                       $"MAX(length({id})), {fits}, MAX(typeof({id})='text' AND instr({id}, '.') > 0)";
            }));
            sql.Append(" FROM ").Append(Sql.SqliteId(table.Name));

            await using var command = connection.CreateCommand();
            command.CommandText = sql.ToString();
            await using var row = await command.ExecuteReaderAsync(ct);
            await row.ReadAsync(ct);
            for (var i = 0; i < chunk.Length; i++)
            {
                long At(int offset, long fallback = 0) => row.IsDBNull(i * 9 + offset) ? fallback : row.GetInt64(i * 9 + offset);
                result[chunk[i].Name] = new ColumnProfile
                {
                    HasInteger = At(0) != 0, HasReal = At(1) != 0, HasText = At(2) != 0, HasBlob = At(3) != 0,
                    MinInteger = At(4), MaxInteger = At(5), MaxLength = At(6), FitsDeclaration = At(7, 1) != 0,
                    HasFraction = At(8) != 0,
                };
            }
        }
        return result;
    }
}

/// <summary>Checks whether a stored SQLite value can go into a stricter MariaDB type unchanged.</summary>
internal static partial class ValueRules
{
    public static bool Applies(string type) =>
        type is "DATE" or "DATETIME" or "TIMESTAMP" or "TIME" or "DECIMAL" or "NUMERIC" or "UUID";

    public static bool Fits(string type, int length, int scale, object? value) => type switch
    {
        "DATE" => value is string s && DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
        "DATETIME" => value is string s && IsDateTime(s, FractionDigits(length), out _),
        "TIMESTAMP" => value is string s && IsDateTime(s, FractionDigits(length), out var t)
                       && t >= new DateTime(1970, 1, 1, 0, 0, 1) && t < new DateTime(2038, 1, 19, 3, 14, 7),
        "TIME" => value is string s && TimePattern().Match(s) is { Success: true } m
                  && int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) <= 838
                  && m.Groups[2].Length <= FractionDigits(length),
        "UUID" => value is string s && Guid.TryParseExact(s, "D", out _),
        "DECIMAL" or "NUMERIC" => FitsDecimal(value, length, scale),
        _ => true,
    };

    // Without a declared precision, MariaDbTypeMapper picks one from the data.
    private static int FractionDigits(int declared) => declared < 0 ? 6 : declared;

    private static bool IsDateTime(string text, int precision, out DateTime value)
    {
        value = default;
        var m = DateTimePattern().Match(text);
        return m.Success && m.Groups[1].Length <= precision
            && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    }

    private static bool FitsDecimal(object? value, int precision, int scale)
    {
        // A bare DECIMAL has no declared size, so MariaDbTypeMapper gives it a generous one.
        if (precision < 0) (precision, scale) = (MariaDbTypeMapper.BarePrecision, MariaDbTypeMapper.BareScale);
        if (scale < 0) scale = 0;
        if (value is byte[] or null) return false;
        var m = NumberPattern().Match(Text(value));
        if (!m.Success) return false;

        var exponent = m.Groups[3].Success ? int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
        var whole = m.Groups[1].Value.TrimStart('0');
        var fraction = m.Groups[2].Value.TrimEnd('0');
        // Zero fits everywhere; otherwise move the decimal point by the exponent.
        if (whole.Length == 0 && fraction.Length == 0) return true;
        var digits = whole + fraction;
        var leading = whole.Length == 0 ? digits.Length - digits.TrimStart('0').Length : 0;
        var trailing = fraction.Length == 0 ? digits.Length - digits.TrimEnd('0').Length : 0;
        return whole.Length - leading + exponent <= precision - scale && fraction.Length - trailing - exponent <= scale;
    }

    public static string Text(object value) => value switch
    {
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        byte[] b => Encoding.UTF8.GetString(b),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}(?:[ T]\d{2}:\d{2}(?::\d{2}(?:\.(\d{1,6}))?)?)?$")]
    private static partial Regex DateTimePattern();

    [GeneratedRegex(@"^-?(\d{1,3}):[0-5]\d(?::[0-5]\d(?:\.(\d{1,6}))?)?$")]
    private static partial Regex TimePattern();

    [GeneratedRegex(@"^[+-]?(\d*)\.?(\d*)(?:[eE]([+-]?\d+))?$")]
    private static partial Regex NumberPattern();
}
