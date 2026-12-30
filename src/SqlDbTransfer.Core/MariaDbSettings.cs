using MySqlConnector;

namespace SqlDbTransfer.Core;

public enum TlsMode { Disabled, Preferred, Required, VerifyFull }

/// <summary>Connection details for a MariaDB or MySQL server.</summary>
public sealed record MariaDbSettings
{
    public string Host { get; init; } = "localhost";
    public int Port { get; init; } = 3306;
    public required string Database { get; init; }
    public required string User { get; init; }
    public string Password { get; init; } = "";
    public TlsMode Tls { get; init; } = TlsMode.Preferred;

    internal string ToConnectionString() => new MySqlConnectionStringBuilder
    {
        Server = Host,
        Port = (uint)Port,
        Database = Database,
        UserID = User,
        Password = Password,
        SslMode = Tls switch
        {
            TlsMode.Disabled => MySqlSslMode.Disabled,
            TlsMode.Required => MySqlSslMode.Required,
            TlsMode.VerifyFull => MySqlSslMode.VerifyFull,
            _ => MySqlSslMode.Preferred,
        },
        // Return raw values; the transfer code does its own conversions.
        TreatTinyAsBoolean = false,
        GuidFormat = MySqlGuidFormat.None,
        AllowUserVariables = true,
        Pooling = false,
        DefaultCommandTimeout = 0,
        ConnectionTimeout = 15,
    }.ConnectionString;
}
