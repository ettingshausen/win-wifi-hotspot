namespace WiFiHotspot.Core.Diagnostics;

public record LogEntry(DateTime Timestamp, LogLevel Level, string Category, string Message)
{
    public string FormattedMessage => $"[{Timestamp:HH:mm:ss}] [{Category}] {Message}";
}

public enum LogLevel
{
    Debug,
    Info,
    Warning,
    Error,
    Fatal
}
