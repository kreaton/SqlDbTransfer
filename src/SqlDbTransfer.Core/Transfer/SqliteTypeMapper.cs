using System.Globalization;
using SqlDbTransfer.Core.Schema;

namespace SqlDbTransfer.Core;

/// <summary>How one MariaDB column is declared in SQLite, read from the server and converted.</summary>
internal sealed record SqliteColumn(string Declaration, string Select, Func<object, object> Convert, string? Warning = null);

internal static class SqliteTypeMapper
{
    // SQLite keeps numeric columns as 8-byte floats, which hold 15 significant decimal digits exactly.
    private const int MaxExactDigits = 15;

    /// <remarks>
    /// The MariaDB type name is kept where SQLite's affinity rules treat it correctly, so that
    /// a database can be transferred back with its original types.
    /// </remarks>
    public static SqliteColumn Map(ColumnSchema c)
    {
        var id = Sql.MariaId(c.Name);
        var asText = $"CAST({id} AS CHAR)";
        var type = c.Type;
        var length = type.Length is { } n ? $"({n})" : "";

        switch (type.Name)
        {
            case "TINYINT" or "SMALLINT" or "MEDIUMINT" or "INT" or "BIGINT":
                var width = type is { Name: "TINYINT", Length: 1 } ? "(1)" : "";
                return new($"{type.Name}{width}{(type.Unsigned ? " UNSIGNED" : "")}", id, ToInt64);
            case "BIT":
                return new($"BIT{length}", $"CAST({id} AS UNSIGNED)", ToInt64);
            case "YEAR":
                return new("YEAR", $"CAST({id} AS UNSIGNED)", ToInt64);
            case "FLOAT":
                // Read as DOUBLE because the server prints FLOAT with only six digits, then
                // take the shortest text so that 0.1 is stored as 0.1 and not 0.10000000149.
                return new("FLOAT", $"({id} + 0e0)", v => double.Parse(
                    ((float)System.Convert.ToDouble(v, CultureInfo.InvariantCulture)).ToString("R", CultureInfo.InvariantCulture),
                    CultureInfo.InvariantCulture));
            case "DOUBLE":
                return new("DOUBLE", id, v => System.Convert.ToDouble(v, CultureInfo.InvariantCulture));
            case "DECIMAL":
                var args = $"({type.Length ?? 10},{type.Scale ?? 0})";
                return type.Length <= MaxExactDigits
                    ? new($"DECIMAL{args}", asText, Same)
                    : new($"DECIMALTEXT{args}", asText, Same,
                        $"'{c.Name}' has up to {type.Length} digits, more than a SQLite number can hold exactly, so it is stored as text. Cast it before sorting or comparing.");
            case "DATE" or "DATETIME" or "TIMESTAMP" or "TIME":
                return new($"{type.Name}{length}", asText, Same);
            case "UUID" or "INET4" or "INET6":
                return new(type.Name, asText, Same);
            case "CHAR" or "VARCHAR":
                return new($"{type.Name}{length}", id, Same);
            case "TINYTEXT" or "TEXT" or "MEDIUMTEXT" or "LONGTEXT":
                return new(type.Name, id, Same);
            case "JSON":
                return new("JSONTEXT", asText, Same);
            case "ENUM" or "SET":
                return new($"VARCHAR({type.Length})", asText, Same,
                    $"'{c.Name}' was {type.Name}; it is plain text in SQLite, so the list of allowed values is not enforced.");
            case "BINARY" or "VARBINARY":
                return new($"{type.Name}{length}", id, Same);
            case "TINYBLOB" or "BLOB" or "MEDIUMBLOB" or "LONGBLOB":
                return new(type.Name, id, Same);
            case "GEOMETRY" or "POINT" or "LINESTRING" or "POLYGON" or "MULTIPOINT" or "MULTILINESTRING" or "MULTIPOLYGON"
                or "GEOMETRYCOLLECTION" or "GEOMCOLLECTION" or "VECTOR":
                return new("BLOB", $"CAST({id} AS BINARY)", Same, $"'{c.Name}' ({type.Name}) is stored as raw bytes.");
            default:
                return new("TEXT", asText, Same, $"'{c.Name}' has the unknown type {type.Name} and is stored as text.");
        }
    }

    public static string? MapDefault(ColumnDefault? value, out bool unsupported)
    {
        unsupported = value?.Kind == DefaultKind.Expression;
        return value?.Kind switch
        {
            DefaultKind.CurrentTimestamp => "CURRENT_TIMESTAMP",
            DefaultKind.Number => value.Value,
            DefaultKind.Text => Sql.SqliteText(value.Value),
            _ => null,
        };
    }

    private static object Same(object v) => v;

    private static object ToInt64(object v) => v is ulong and > long.MaxValue
        ? throw new OverflowException($"{v} is larger than the biggest integer SQLite can store ({long.MaxValue})")
        : System.Convert.ToInt64(v, CultureInfo.InvariantCulture);
}
