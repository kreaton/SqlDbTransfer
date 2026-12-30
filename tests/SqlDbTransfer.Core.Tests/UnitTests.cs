using SqlDbTransfer.Core.Schema;

namespace SqlDbTransfer.Core.Tests;

public class UnitTests
{
    [Theory]
    [InlineData("varchar(50)", "VARCHAR", 50, null, false)]
    [InlineData("int(10) unsigned zerofill", "INT", 10, null, true)]
    [InlineData("DECIMAL( 10 , 2 )", "DECIMAL", 10, 2, false)]
    [InlineData("double precision", "DOUBLE PRECISION", null, null, false)]
    [InlineData("", "", null, null, false)]
    public void Parses_declared_types(string text, string name, int? length, int? scale, bool unsigned) =>
        Assert.Equal(new TypeSpec(name, length, scale, unsigned), TypeSpec.Parse(text));

    [Theory]
    [InlineData(1.25, 10, 2, true)]
    [InlineData(1.255, 10, 2, false)]
    [InlineData(1e20, 10, 2, false)]
    [InlineData(1e-5, 10, 5, true)]
    [InlineData(1200.0, 4, 0, true)]
    [InlineData(0.0, 1, 1, true)]
    public void Detects_decimals_that_would_be_rounded(double value, int precision, int scale, bool fits) =>
        Assert.Equal(fits, ValueRules.Fits("DECIMAL", precision, scale, value));

    [Theory]
    [InlineData("DATETIME", "2024-02-29 10:00:00", true)]
    [InlineData("DATETIME", "2023-02-29 10:00:00", false)]
    [InlineData("DATETIME", "2024-01-01T10:00:00Z", false)]
    [InlineData("DATE", "0000-00-00", false)]
    [InlineData("TIMESTAMP", "2050-01-01 00:00:00", false)]
    [InlineData("TIME", "-120:30:00", true)]
    public void Validates_temporal_text(string type, string value, bool fits) =>
        Assert.Equal(fits, ValueRules.Fits(type, -1, -1, value));

    [Fact]
    public void Reads_quoted_and_bare_mariadb_defaults()
    {
        var text = new TypeSpec("VARCHAR", 20);
        Assert.Null(MariaDbSchemaReader.ParseDefault("NULL", text, "", quoted: true));
        Assert.Equal(new(DefaultKind.Text, "it's"), MariaDbSchemaReader.ParseDefault("'it''s'", text, "", quoted: true));
        Assert.Equal(new(DefaultKind.Expression, "uuid()"), MariaDbSchemaReader.ParseDefault("uuid()", text, "", quoted: true));
        Assert.Equal(new(DefaultKind.Text, "abc"), MariaDbSchemaReader.ParseDefault("abc", text, "", quoted: false));
        Assert.Equal(new(DefaultKind.Number, "5"), MariaDbSchemaReader.ParseDefault("b'101'", new("BIT", 3), "", quoted: true));
    }

    [Fact]
    public void Reads_server_versions() =>
        Assert.Equal(new Version(10, 11, 14), MariaDbSchemaReader.ParseVersion("5.5.5-10.11.14-MariaDB-log"));
}
