using System.Collections.Concurrent;
using System.IO;

namespace WiFiHotspot.Core.Diagnostics;

public class AppLogger
{
    private readonly ConcurrentQueue<LogEntry> _entries = new();
    private readonly int _maxEntries;
    private int _count;
    private readonly string? _logFilePath;
    private readonly object _fileLock = new();

    public event Action<LogEntry>? LogAdded;

    public AppLogger(int maxEntries = 2000)
    {
        _maxEntries = maxEntries;

        // Write log file to app directory
        try
        {
            var directory = AppDomain.CurrentDomain.BaseDirectory;
            _logFilePath = Path.Combine(directory, "app.log");

            // Rotate to app.old.log when the file exceeds 5 MB so growth stays bounded
            // while keeping recent history available for post-mortem diagnosis.
            const long maxLogSizeBytes = 5 * 1024 * 1024;
            if (File.Exists(_logFilePath))
            {
                if (new FileInfo(_logFilePath).Length > maxLogSizeBytes)
                {
                    var archivePath = Path.Combine(directory, "app.old.log");
                    File.Delete(archivePath);
                    File.Move(_logFilePath, archivePath);
                }

                // Previous run(s) exist — note how that session ended, since an
                // abnormal exit leaves no shutdown entry in the file itself.
                File.AppendAllText(_logFilePath, "--- end of previous run ---\n");
            }

            // Append a session header; never truncate — logs from prior runs are
            // the only record of what happened before a crash or restart.
            File.AppendAllText(_logFilePath, $"=== WiFi Hotspot Log [{DateTime.Now:yyyy-MM-dd HH:mm:ss}] ===\n");
        }
        catch
        {
            _logFilePath = null;
        }
    }

    public void Debug(string category, string message) => Log(LogLevel.Debug, category, message);
    public void Info(string category, string message) => Log(LogLevel.Info, category, message);
    public void Warning(string category, string message) => Log(LogLevel.Warning, category, message);
    public void Error(string category, string message, Exception? ex = null)
        => Log(LogLevel.Error, category, ex is null ? message : $"{message}: {ex.Message}\n{ex.StackTrace}");
    public void LogFatal(string category, Exception? ex)
        => Log(LogLevel.Fatal, category, ex?.ToString() ?? "Unknown fatal error");

    public IReadOnlyList<LogEntry> GetEntries() => _entries.ToArray();

    public void Clear()
    {
        while (_entries.TryDequeue(out _))
            Interlocked.Decrement(ref _count);
    }

    private void Log(LogLevel level, string category, string message)
    {
        var entry = new LogEntry(DateTime.Now, level, category, message);
        _entries.Enqueue(entry);
        Interlocked.Increment(ref _count);

        while (_count > _maxEntries && _entries.TryDequeue(out _))
            Interlocked.Decrement(ref _count);

        // Write to file
        if (_logFilePath is not null)
        {
            try
            {
                var line = $"[{entry.Timestamp:HH:mm:ss.fff}] [{level}] [{category}] {message}\n";
                lock (_fileLock) { File.AppendAllText(_logFilePath, line); }
            }
            catch { /* ignore file errors */ }
        }

        LogAdded?.Invoke(entry);
    }
}
