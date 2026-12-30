using System.IO;
using System.Text.Json;
using SqlDbTransfer.Core;

namespace SqlDbTransfer.Wpf.Services;

/// <summary>What the window remembers between runs. The password is deliberately not part of it.</summary>
public sealed record AppSettings
{
    public TransferDirection Direction { get; init; }
    public string Host { get; init; } = "localhost";
    public int Port { get; init; } = 3306;
    public string Database { get; init; } = "";
    public string User { get; init; } = "";
    public TlsMode Tls { get; init; } = TlsMode.Preferred;
    public string SqlitePath { get; init; } = "";
}

public sealed class SettingsStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SqlDbTransfer", "settings.json");

    public AppSettings Load()
    {
        try
        {
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(settings));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Remembering the form is a convenience; a transfer should not fail over it.
        }
    }
}
