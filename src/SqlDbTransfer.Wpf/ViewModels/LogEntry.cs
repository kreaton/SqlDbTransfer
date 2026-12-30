namespace SqlDbTransfer.Wpf.ViewModels;

public enum LogLevel { Info, Success, Warning, Error }

public sealed record LogEntry(LogLevel Level, string Text)
{
    public string Icon => Level switch
    {
        LogLevel.Success => "\u2714",
        LogLevel.Warning => "\u26A0",
        LogLevel.Error => "\u2716",
        _ => "\u2022",
    };
}
