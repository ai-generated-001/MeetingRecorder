using System.Collections.ObjectModel;
using MeetingRecorder.Services;

namespace MeetingRecorder.ViewModels;

/// <summary>
/// ViewModel for the standalone Activity Log window.
/// Wraps the shared <see cref="AppLogger"/> so the window can bind to its entries.
/// </summary>
public sealed class LogViewModel
{
    private readonly AppLogger _appLogger;

    public ObservableCollection<LogEntry> LogEntries => _appLogger.Entries;

    public string EntryCountText => LogEntries.Count == 0
        ? "No entries yet."
        : $"{LogEntries.Count} of {AppLogger.MaxEntries} entries shown.";

    public LogViewModel(AppLogger appLogger)
    {
        _appLogger = appLogger;
    }
}
