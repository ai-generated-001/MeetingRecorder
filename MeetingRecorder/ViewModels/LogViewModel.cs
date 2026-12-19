using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using MeetingRecorder.Services;

namespace MeetingRecorder.ViewModels;

/// <summary>
/// ViewModel for the standalone Activity Log window.
/// Wraps the shared <see cref="AppLogger"/> so the window can bind to its entries.
/// </summary>
public sealed class LogViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly AppLogger _appLogger;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<LogEntry> LogEntries => _appLogger.Entries;

    public string EntryCountText => LogEntries.Count == 0
        ? "No entries yet."
        : $"{LogEntries.Count} of {AppLogger.MaxEntries} entries shown.";

    public LogViewModel(AppLogger appLogger)
    {
        _appLogger = appLogger;
        _appLogger.Entries.CollectionChanged += OnEntriesCollectionChanged;
    }

    private void OnEntriesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(EntryCountText)));
    }

    public void Dispose()
    {
        _appLogger.Entries.CollectionChanged -= OnEntriesCollectionChanged;
    }
}
