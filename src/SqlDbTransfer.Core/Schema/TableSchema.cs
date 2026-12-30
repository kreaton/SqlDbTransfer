namespace SqlDbTransfer.Core.Schema;

public enum DefaultKind { Text, Number, CurrentTimestamp, Expression }

/// <summary>A column default. <see cref="Value"/> is unquoted for <see cref="DefaultKind.Text"/>.</summary>
public sealed record ColumnDefault(DefaultKind Kind, string Value);

public sealed record ColumnSchema
{
    public required string Name { get; init; }
    public required TypeSpec Type { get; init; }
    public bool IsNullable { get; init; } = true;
    public ColumnDefault? Default { get; init; }
    public bool IsAutoIncrement { get; init; }
    public bool IsGenerated { get; init; }
    public bool UpdatesTimestamp { get; init; }

    /// <summary>True when the source compares this column's text without regard to case.</summary>
    public bool IgnoresCase { get; init; }
}

public sealed record IndexColumn(string Name, bool Descending = false);

public sealed record IndexSchema(string Name, bool IsUnique, IReadOnlyList<IndexColumn> Columns);

public sealed record ForeignKeySchema(
    string Name,
    IReadOnlyList<string> Columns,
    string ReferencedTable,
    IReadOnlyList<string> ReferencedColumns,
    string OnUpdate,
    string OnDelete);

public sealed record TableSchema
{
    public required string Name { get; init; }
    public required IReadOnlyList<ColumnSchema> Columns { get; init; }
    public IReadOnlyList<string> PrimaryKey { get; init; } = [];
    public IReadOnlyList<IndexSchema> Indexes { get; init; } = [];
    public IReadOnlyList<ForeignKeySchema> ForeignKeys { get; init; } = [];

    /// <summary>Features found in the source that cannot be carried over.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public ColumnSchema Column(string name) =>
        Columns.First(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
}

public sealed record ViewSchema(string Name, string Sql);

/// <summary>A table as listed for selection. The row count may be an estimate.</summary>
public sealed record TableInfo(string Name, long RowCount, bool IsEstimate);
