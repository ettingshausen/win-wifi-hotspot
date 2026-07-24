using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WiFiHotspot.Core.Diagnostics;

namespace WiFiHotspot.ViewModels;

public partial class LogViewModel : ObservableObject
{
    private readonly AppLogger _logger;

    public ObservableCollection<LogDisplayItem> LogEntries { get; } = new();

    public LogViewModel(AppLogger logger)
    {
        _logger = logger;
        _logger.LogAdded += OnLogAdded;
    }

    [RelayCommand]
    private void Clear()
    {
        LogEntries.Clear();
        _logger.Clear();
    }

    private void OnLogAdded(LogEntry entry)
    {
        System.Windows.Application.Current?.Dispatcher.Invoke(() =>
        {
            if (LogEntries.Count >= 500)
                LogEntries.RemoveAt(0);

            LogEntries.Add(new LogDisplayItem
            {
                FormattedMessage = entry.FormattedMessage,
            });
        });
    }

    public void AddEntry(string message)
    {
        var entry = new LogEntry(DateTime.Now, LogLevel.Info, "UI", message);
        OnLogAdded(entry);
    }

    public class LogDisplayItem
    {
        public string FormattedMessage { get; init; } = "";
    }
}
