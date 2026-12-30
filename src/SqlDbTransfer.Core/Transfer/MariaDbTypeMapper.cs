using System.Text;
using SqlDbTransfer.Core.Schema;

namespace SqlDbTransfer.Core;

internal enum MariaFamily { Integer, Text, LongText, Binary, LongBinary, DateTime, Other }

/// <summary>The MariaDB type chosen for one SQLite column.</summary>
internal sealed record MariaColumn(MariaFamily Family, string TypeName, int Size, Func<object, object> Convert)
{
    /// <summary>Set for text columns; null for everything else.</summary>
    public string? Collation { get; init; }
    public string? Warning { get; init; }

    public string Sql => Family is MariaFamily.Text or MariaFamily.Binary ? $"{TypeName}({Size})" : TypeName;
    public bool IsLong => Family is MariaFamily.LongText or MariaFamily.LongBinary;

    /// <summary>Bytes this column needs in a row or an index.</summary>
    public int Bytes => Family switch
    {
        MariaFamily.Text => Size * 4,
        MariaFamily.Binary => Size,
        _ => 8,
    };
}

internal static class MariaDbTypeMapper
{
    public const int BarePrecision = 38;
    public const int BareScale = 10;

    /// <summary>InnoDB's limit for one index, in bytes.</summary>
    public const int MaxKeyBytes = 3072;

    private const int MaxVarchar = 16383;
    private const int DefaultKeyLength = 255;

    /// <param name="isKey">The column is part of a primary key, index or foreign key, so it needs a bounded length.</param>
    public static MariaColumn Map(ColumnSchema c, ColumnProfile p, bool isKey, bool isMariaDb, Version version)
    {
        // Match how SQLite compares: byte by byte, with trailing spaces counting as different.
        var exact = isMariaDb ? "utf8mb4_nopad_bin" : version >= new Version(8, 0) ? "utf8mb4_0900_bin" : "utf8mb4_bin";
        var collation = c.IgnoresCase ? "utf8mb4_general_ci" : exact;

        var chosen = FromDeclaration(c, p, isKey, isMariaDb, version);
        if (chosen is null)
        {
            var fallback = FromContents(p, isKey);
            // A column without a declared type has nothing to disagree with.
            chosen = c.Type.Name.Length == 0 ? fallback : fallback with
            {
                Warning = $"'{c.Name}' is declared {Describe(c.Type)} but holds values that do not fit, so it became {fallback.Sql}.",
            };
        }
        return chosen.Family is MariaFamily.Text or MariaFamily.LongText ? chosen with { Collation = collation } : chosen;
    }

    /// <summary>Returns null when the stored values do not fit the declared type.</summary>
    private static MariaColumn? FromDeclaration(ColumnSchema c, ColumnProfile p, bool isKey, bool isMariaDb, Version version)
    {
        var t = c.Type;
        MariaColumn? When(bool fits, MariaColumn column) => p.IsEmpty || fits ? column : null;
        MariaColumn? Int(string name, long min, long max, long unsignedMax) => t.Unsigned
            ? When(p.OnlyIntegers && p.MinInteger >= 0 && p.MaxInteger <= unsignedMax, Integer(name + " UNSIGNED"))
            : When(p.OnlyIntegers && p.MinInteger >= min && p.MaxInteger <= max, Integer(name));

        switch (t.Name)
        {
            case "INTEGER" or "BIGINT" or "BIG INT" or "INT8":
                return Int("BIGINT", long.MinValue, long.MaxValue, long.MaxValue);
            case "INT" or "INT4":
                return Int("INT", int.MinValue, int.MaxValue, uint.MaxValue);
            case "MEDIUMINT":
                return Int("MEDIUMINT", -8388608, 8388607, 16777215);
            case "SMALLINT" or "INT2":
                return Int("SMALLINT", short.MinValue, short.MaxValue, ushort.MaxValue);
            case "TINYINT":
                return Int(t.Length == 1 ? "TINYINT(1)" : "TINYINT", sbyte.MinValue, sbyte.MaxValue, byte.MaxValue);
            case "BOOLEAN" or "BOOL":
                return When(p.OnlyIntegers && p.MinInteger >= sbyte.MinValue && p.MaxInteger <= sbyte.MaxValue, Integer("TINYINT(1)"));
            case "BIT":
                var bits = Math.Clamp(t.Length ?? 1, 1, 64);
                return When(p.OnlyIntegers && p.MinInteger >= 0 && (bits >= 63 || p.MaxInteger < 1L << bits), Other($"BIT({bits})"));
            case "YEAR":
                return When(p.OnlyIntegers && (p.MinInteger is 0 or >= 1901) && (p.MaxInteger is 0 or >= 1901 and <= 2155), Other("YEAR"));

            case "REAL" or "DOUBLE" or "DOUBLE PRECISION" or "FLOAT":
                return When(p.OnlyNumbers, Other("DOUBLE"));
            case "DECIMAL" or "NUMERIC" or "DECIMALTEXT":
                var (precision, scale) = t.Length is { } d ? (d, t.Scale ?? 0) : (BarePrecision, BareScale);
                if (precision is < 1 or > 65 || scale > Math.Min(precision, isMariaDb ? 38 : 30)) return When(p.OnlyNumbers, Other("DOUBLE"));
                // DECIMALTEXT is this tool's own name for decimals kept as text, which ValueRules checks as DECIMAL.
                return When(p.FitsDeclaration, Other($"DECIMAL({precision},{scale})", ValueRules.Text))
                    ?? (p.OnlyNumbers ? Other("DOUBLE") with { Warning = $"'{c.Name}' is declared {Describe(t)} but holds values that do not fit, so it became DOUBLE." } : null);

            case "DATE":
                return When(p.OnlyText && p.FitsDeclaration, new(MariaFamily.DateTime, "DATE", 0, Same));
            case "DATETIME" or "TIMESTAMP" or "TIME":
                var fractions = Math.Min(t.Length ?? (p.HasFraction ? 6 : 0), 6);
                var suffix = fractions > 0 ? $"({fractions})" : "";
                return When(p.OnlyText && p.FitsDeclaration, new(MariaFamily.DateTime, t.Name + suffix, 0, Same));
            case "UUID" when isMariaDb && version >= new Version(10, 7):
                return When(p.OnlyText && p.FitsDeclaration, Other("UUID"));
            case "UUID" or "INET4" or "INET6":
                return When(p.OnlyText, Text(p, isKey, 45));

            case "BINARY" or "VARBINARY" when t.Length is > 0 and <= 65535 && !(t.Name == "BINARY" && t.Length > 255):
                return When(p is { HasInteger: false, HasReal: false, HasText: false } && p.MaxLength <= t.Length,
                    t.Length > 8000 ? LongBlob() : new(MariaFamily.Binary, t.Name, t.Length.Value, Same));
        }

        if (t.Name.Contains("CHAR", StringComparison.Ordinal) || t.Name.Contains("TEXT", StringComparison.Ordinal)
            || t.Name.Contains("CLOB", StringComparison.Ordinal))
        {
            if (p.HasBlob) return null;
            if (t.Length is not ({ } n and > 0)) return Text(p, isKey, null);
            if (n > MaxVarchar) return Text(p, isKey, null);
            // SQLite ignores the declared length, so longer values are common.
            if (p.MaxLength > n)
            {
                var wider = Text(p, isKey, null);
                return wider with { Warning = $"'{c.Name}' is declared {Describe(t)} but holds up to {p.MaxLength} characters, so it became {wider.Sql}." };
            }
            // CHAR drops trailing spaces when read, so VARCHAR is used even for CHAR(n).
            return new(MariaFamily.Text, "VARCHAR", n, ValueRules.Text);
        }
        if (t.Name.Contains("BLOB", StringComparison.Ordinal)) return When(p is { HasInteger: false, HasReal: false, HasText: false }, Blob(p, isKey));
        if (t.Name.Contains("INT", StringComparison.Ordinal)) return When(p.OnlyIntegers, Integer("BIGINT"));

        // No type, or one neither database knows: go by the contents without complaint.
        return FromContents(p, isKey);
    }

    private static MariaColumn FromContents(ColumnProfile p, bool isKey)
    {
        if (p.IsEmpty) return Text(p, isKey, null);
        if (p.HasBlob) return Blob(p, isKey);
        if (p.HasText) return Text(p, isKey, null);
        return p.HasReal ? Other("DOUBLE") : Integer("BIGINT");
    }

    private static MariaColumn Text(ColumnProfile p, bool isKey, int? length)
    {
        if (length is { } n && p.MaxLength <= n) return new(MariaFamily.Text, "VARCHAR", n, ValueRules.Text);
        // Full TEXT columns cannot be indexed as a whole, so key columns become VARCHAR when they fit.
        return isKey && p.MaxLength <= MaxKeyBytes / 4
            ? new(MariaFamily.Text, "VARCHAR", (int)Math.Max(p.MaxLength, DefaultKeyLength), ValueRules.Text)
            : LongText();
    }

    private static MariaColumn Blob(ColumnProfile p, bool isKey) => isKey && p.MaxLength <= MaxKeyBytes
        ? new(MariaFamily.Binary, "VARBINARY", (int)Math.Max(p.MaxLength, DefaultKeyLength), ToBytes)
        : LongBlob();

    public static MariaColumn LongText() => new(MariaFamily.LongText, "LONGTEXT", 0, ValueRules.Text);
    private static MariaColumn LongBlob() => new(MariaFamily.LongBinary, "LONGBLOB", 0, ToBytes);
    public static MariaColumn Integer(string name) => new(MariaFamily.Integer, name, 0, Same);
    private static MariaColumn Other(string name, Func<object, object>? convert = null) => new(MariaFamily.Other, name, 0, convert ?? Same);

    /// <summary>Returns the DEFAULT expression, or null when the target type cannot take it.</summary>
    public static string? MapDefault(ColumnDefault? value, MariaColumn column, bool isMariaDb)
    {
        if (value is null) return null;
        if (value.Kind == DefaultKind.CurrentTimestamp)
        {
            var precision = column.TypeName.EndsWith(')') ? column.TypeName[^3..] : "";
            return column.TypeName.StartsWith("DATETIME", StringComparison.Ordinal) || column.TypeName.StartsWith("TIMESTAMP", StringComparison.Ordinal)
                ? $"CURRENT_TIMESTAMP{precision}" : null;
        }
        if (value.Kind == DefaultKind.Expression) return null;

        return column.Family switch
        {
            MariaFamily.Text => value.Value.Length <= column.Size ? Quote(value.Value) : null,
            MariaFamily.LongText => isMariaDb ? Quote(value.Value) : $"({Quote(value.Value)})",
            MariaFamily.Integer => long.TryParse(value.Value, out _) ? value.Value : null,
            MariaFamily.DateTime => ValueRules.Fits(column.TypeName.Split('(')[0], 6, -1, value.Value) ? Quote(value.Value) : null,
            MariaFamily.Other when column.TypeName == "UUID" => null,
            MariaFamily.Other => Schema.Sql.IsNumber(value.Value) ? value.Value : null,
            _ => null,
        };
    }

    private static string Quote(string text) => Schema.Sql.MariaText(text);

    private static string Describe(TypeSpec t) =>
        t.Name + (t.Length is null ? "" : t.Scale is null ? $"({t.Length})" : $"({t.Length},{t.Scale})");

    private static object Same(object v) => v;

    private static object ToBytes(object v) => v as byte[] ?? Encoding.UTF8.GetBytes(ValueRules.Text(v));
}
