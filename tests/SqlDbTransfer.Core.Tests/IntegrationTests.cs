using System.Globalization;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using SqlDbTransfer.Core.Schema;

namespace SqlDbTransfer.Core.Tests;

/// <summary>Runs only when SQLDBTRANSFER_TEST_SERVER is set to host;port;user;password.</summary>
public sealed class ServerFactAttribute : FactAttribute
{
    public static readonly string[]? Server = Environment.GetEnvironmentVariable("SQLDBTRANSFER_TEST_SERVER")?.Split(';');

    public ServerFactAttribute()
    {
        if (Server is null) Skip = "Set SQLDBTRANSFER_TEST_SERVER=host;port;user;password to run against a server.";
    }
}

public sealed class IntegrationTests : IAsyncLifetime
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"sdt_{Guid.NewGuid():N}.db");
    private readonly string _source = $"sdt_test_{Guid.NewGuid():N}";
    private readonly string _target = $"sdt_test_{Guid.NewGuid():N}";

    private static MariaDbSettings Settings(string db) => new()
    {
        Host = ServerFactAttribute.Server![0], Port = int.Parse(ServerFactAttribute.Server[1], CultureInfo.InvariantCulture),
        User = ServerFactAttribute.Server[2], Password = ServerFactAttribute.Server[3], Database = db,
    };

    private static async Task<MySqlConnection> OpenAsync(string db)
    {
        var c = new MySqlConnection(Settings(db).ToConnectionString());
        await c.OpenAsync();
        await c.ExecuteAsync("SET time_zone = '+00:00'", default);
        return c;
    }

    public async Task InitializeAsync()
    {
        if (ServerFactAttribute.Server is null) return;
        await using var c = await OpenAsync("information_schema");
        await c.ExecuteAsync($"CREATE DATABASE {_source} CHARACTER SET utf8mb4; CREATE DATABASE {_target} CHARACTER SET utf8mb4", default);
    }

    public async Task DisposeAsync()
    {
        File.Delete(_file);
        if (ServerFactAttribute.Server is null) return;
        await using var c = await OpenAsync("information_schema");
        await c.ExecuteAsync($"DROP DATABASE IF EXISTS {_source}; DROP DATABASE IF EXISTS {_target}", default);
    }

    private SqliteConnection OpenSqlite()
    {
        var c = new SqliteConnection($"Data Source={_file};Pooling=False");
        c.Open();
        return c;
    }

    private async Task SqliteAsync(string sql)
    {
        await using var c = OpenSqlite();
        await c.ExecuteAsync(sql, default);
    }

    private static async Task<string> DumpAsync(System.Data.Common.DbConnection c, string sql)
    {
        var rows = await c.QueryAsync(sql, r => string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "NULL"
            : r.GetValue(i) is byte[] b ? Convert.ToHexString(b) : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture))), default);
        return string.Join("\n", rows);
    }

    private const string SourceSql = """
        CREATE TABLE users (id INT UNSIGNED AUTO_INCREMENT PRIMARY KEY, email VARCHAR(100) NOT NULL, role ENUM('admin','user') DEFAULT 'user',
          note TEXT, created DATETIME(6) DEFAULT CURRENT_TIMESTAMP(6), ts TIMESTAMP NULL, UNIQUE KEY ix (email));
        CREATE TABLE types (a INT, b SMALLINT, k VARCHAR(20) DEFAULT 'it''s', price DECIMAL(10,2) DEFAULT 1.50, big DECIMAL(30,10), f FLOAT, d DOUBLE,
          flag TINYINT(1) NOT NULL DEFAULT 1, bits BIT(5), y YEAR, dt DATE, t TIME, bin BINARY(4), vb VARBINARY(20), bl LONGBLOB, js JSON,
          bu BIGINT UNSIGNED, uid UUID, g GEOMETRY, PRIMARY KEY (a, b), KEY ix (price, d));
        CREATE TABLE posts (id BIGINT AUTO_INCREMENT PRIMARY KEY, user_id INT UNSIGNED NOT NULL, title VARCHAR(200),
          CONSTRAINT fk_user FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE);
        CREATE VIEW user_posts AS SELECT u.email, p.title FROM users u JOIN posts p ON p.user_id = u.id;
        SET time_zone='+00:00';
        INSERT INTO users VALUES (1,'a@x.dk','admin','Blåbærgrød 😀\nline ''two'' \\ end','2024-01-02 03:04:05.123456','2024-06-01 12:00:00'), (7,'b@x.dk','user',NULL,'2024-01-02 00:00:00',NULL);
        INSERT INTO types VALUES (1,-2,'x',12345678.90,12345678901234567890.0123456789,0.1,0.30000000000000004,0,b'10101',2024,'2024-02-29','-120:30:00',
          x'01020300',x'00FF',x'DEADBEEF','{"a":1}',9223372036854775807,'550e8400-e29b-41d4-a716-446655440000',ST_GeomFromText('POINT(1 2)')),
          (2,3,'',NULL,-0.0000000001,NULL,-1e300,1,NULL,NULL,NULL,NULL,NULL,'','',NULL,NULL,NULL,NULL);
        INSERT INTO posts VALUES (10,1,'Hello'),(11,7,'World');
        """;

    [ServerFact]
    public async Task Round_trip_keeps_values_types_keys_and_views()
    {
        await using var source = await OpenAsync(_source);
        await source.ExecuteAsync(SourceSql, default);
        var options = new TransferOptions { IncludeViews = true };

        var first = await new MariaDbToSqliteTransfer(Settings(_source), _file).RunAsync(options);
        Assert.Equal(6, first.TotalRows);

        await using (var sqlite = OpenSqlite())
        {
            Assert.Equal("a@x.dk|Hello\nb@x.dk|World", await DumpAsync(sqlite, "SELECT * FROM user_posts ORDER BY 1"));
            Assert.Equal("12345678901234567890.0123456789|0.1|12345678.9", await DumpAsync(sqlite, "SELECT big, f, price FROM types WHERE a=1"));
            Assert.Equal("1", await DumpAsync(sqlite, "SELECT COUNT(*) FROM users WHERE email = 'A@X.DK'"));
        }

        await new SqliteToMariaDbTransfer(_file, Settings(_target)).RunAsync(options);
        await using var target = await OpenAsync(_target);
        foreach (var sql in new[]
        {
            "SELECT id, email, CAST(role AS CHAR), note, CAST(created AS CHAR), CAST(ts AS CHAR) FROM users ORDER BY id",
            "SELECT a,b,k,CAST(price AS CHAR),CAST(big AS CHAR),d,flag,bits+0,y,CAST(dt AS CHAR),CAST(t AS CHAR),bin,vb,bl,js,bu,CAST(uid AS CHAR),CAST(g AS BINARY) FROM types ORDER BY a",
            "SELECT * FROM posts ORDER BY id",
            "SELECT * FROM user_posts ORDER BY 1",
        })
            Assert.Equal(await DumpAsync(source, sql), await DumpAsync(target, sql));

        var ddl = await DumpAsync(target, "SHOW CREATE TABLE types");
        foreach (var part in new[] { "decimal(10,2)", "decimal(30,10)", "tinyint(1) NOT NULL DEFAULT 1", "bit(5)", "`uid` uuid", "smallint", "DEFAULT 'it''s'", "`k` varchar(20)", "PRIMARY KEY (`a`,`b`)" })
            Assert.Contains(part, ddl);
        var error = await Assert.ThrowsAsync<MySqlException>(() => target.ExecuteAsync("INSERT INTO posts (user_id) VALUES (999)", default));
        Assert.Equal(MySqlErrorCode.NoReferencedRow2, error.ErrorCode);
        await target.ExecuteAsync("INSERT INTO users (email) VALUES ('new')", default);
        Assert.Equal("8", await DumpAsync(target, "SELECT id FROM users WHERE email='new'"));
    }

    [ServerFact]
    public async Task Loosely_typed_sqlite_data_is_kept_and_reported()
    {
        await SqliteAsync("""
            CREATE TABLE loose (code TEXT PRIMARY KEY, n INT, name VARCHAR(3), amount DECIMAL(5,2), at DATETIME, anything, ms DATETIME, zero INTEGER DEFAULT 0);
            INSERT INTO loose VALUES ('a', 5000000000, 'toolong', 1.234, '2024-01-01T10:00:00Z', x'00ff', '2024-01-01 10:00:00.123', 0),
                                     ('A', 1, 'x', 2, NULL, 'text', '2024-01-01 10:00:00', 1), ('a ', NULL, NULL, NULL, NULL, 1.5, NULL, 2);
            CREATE TABLE "odd ""name" ("sel`ect" INTEGER PRIMARY KEY, "a b" TEXT DEFAULT 'x\y');
            INSERT INTO "odd ""name" VALUES (0, 'zero'), (5, 'back\slash');
            CREATE TABLE child (ref INTEGER REFERENCES loose(zero));
            CREATE INDEX part ON loose(name) WHERE n > 0;
            CREATE TABLE empty_t (x TEXT, y REAL);
            """);
        var report = await new SqliteToMariaDbTransfer(_file, Settings(_target)).RunAsync(new TransferOptions());
        await using var target = await OpenAsync(_target);

        Assert.Equal("a|5000000000|toolong|1.234|2024-01-01T10:00:00Z|00FF|2024-01-01 10:00:00.123000",
            await DumpAsync(target, "SELECT code,n,name,amount,at,anything,CAST(ms AS CHAR) FROM loose WHERE code='a'"));
        Assert.Equal("3", await DumpAsync(target, "SELECT COUNT(*) FROM loose"));
        Assert.Equal("0|zero\n5|back\\slash", await DumpAsync(target, "SELECT * FROM `odd \"name` ORDER BY 1"));
        foreach (var column in new[] { "'n'", "'name'", "'amount'", "'at'", "'part'" })
            Assert.Contains(report.Messages, m => m.Severity == Severity.Warning && m.Text.Contains(column));
    }

    [ServerFact]
    public async Task Failed_transfer_leaves_existing_target_untouched()
    {
        await SqliteAsync("CREATE TABLE a (id INTEGER PRIMARY KEY); INSERT INTO a VALUES (1); CREATE TABLE z (k TEXT PRIMARY KEY); INSERT INTO z VALUES (NULL);");
        await using var target = await OpenAsync(_target);
        await target.ExecuteAsync("CREATE TABLE a (old INT); INSERT INTO a VALUES (42)", default);
        var transfer = new SqliteToMariaDbTransfer(_file, Settings(_target));

        await Assert.ThrowsAsync<TransferException>(() => transfer.RunAsync(new TransferOptions()));
        await Assert.ThrowsAsync<TransferException>(() => transfer.RunAsync(new TransferOptions { ReplaceExisting = true }));
        Assert.Equal("a", await DumpAsync(target, "SHOW TABLES"));
        Assert.Equal("42", await DumpAsync(target, "SELECT * FROM a"));

        await transfer.RunAsync(new TransferOptions { ReplaceExisting = true, Tables = ["a"] });
        Assert.Equal("1", await DumpAsync(target, "SELECT id FROM a"));
    }

    [ServerFact]
    public async Task Too_large_unsigned_value_fails_and_restores_the_file()
    {
        await SqliteAsync("CREATE TABLE big (v); INSERT INTO big VALUES ('old')");
        await using var source = await OpenAsync(_source);
        await source.ExecuteAsync("CREATE TABLE big (v BIGINT UNSIGNED); INSERT INTO big VALUES (18446744073709551615)", default);
        var ex = await Assert.ThrowsAsync<TransferException>(() =>
            new MariaDbToSqliteTransfer(Settings(_source), _file).RunAsync(new TransferOptions { ReplaceExisting = true }));
        Assert.Contains("big.v", ex.Message);
        await using var sqlite = OpenSqlite();
        Assert.Equal("old", await DumpAsync(sqlite, "SELECT v FROM big"));
    }

    [ServerFact]
    public async Task Cancelling_cleans_up_and_large_tables_copy_fully()
    {
        await SqliteAsync("""
            CREATE TABLE n (id INTEGER PRIMARY KEY, t TEXT, b BLOB);
            WITH RECURSIVE s(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM s WHERE i < 200000)
            INSERT INTO n SELECT i, 'row ''' || i, CASE WHEN i % 20000 = 0 THEN randomblob(3000000) END FROM s;
            """);
        var transfer = new SqliteToMariaDbTransfer(_file, Settings(_target));
        await using var target = await OpenAsync(_target);

        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p => { if (p.RowsDone > 20000) cts.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transfer.RunAsync(new TransferOptions(), progress, cts.Token));
        Assert.Equal("", await DumpAsync(target, "SHOW TABLES"));

        var report = await transfer.RunAsync(new TransferOptions());
        Assert.Equal(200000, report.TotalRows);
        await using (var sqlite = OpenSqlite())
            Assert.Equal(await DumpAsync(sqlite, "SELECT SUM(id), SUM(length(t)), SUM(length(b)) FROM n"),
                await DumpAsync(target, "SELECT SUM(id), SUM(length(t)), SUM(length(b)) FROM n"));

        File.Delete(_file); // Windows refuses this while a connection is open
        using var cts2 = new CancellationTokenSource();
        var back = new MariaDbToSqliteTransfer(Settings(_target), _file);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            back.RunAsync(new TransferOptions(), new SyncProgress(p => { if (p.RowsDone > 1000) cts2.Cancel(); }), cts2.Token));
        Assert.False(File.Exists(_file));
        Assert.Equal(200000, (await back.RunAsync(new TransferOptions())).TotalRows);
    }

    private sealed class SyncProgress(Action<TransferProgress> action) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => action(value);
    }
}
