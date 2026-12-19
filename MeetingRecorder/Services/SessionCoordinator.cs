using System;
using System.IO;
using System.Linq;
using System.Text;
using MeetingRecorder.Models;

namespace MeetingRecorder.Services;

public sealed class SessionCoordinator : IDisposable
{
    private readonly IAudioSessionMonitor _audioSessionMonitor;
    private readonly IDateTimeProvider _dateTimeProvider;
    private readonly AppSettings _settings;
    private readonly IFileIOService _fileIOService;
    private readonly ICloudSyncService _cloudSyncService;
    private readonly ICloudSyncService? _notebookLmSyncService;

    private readonly object _sync = new();
    private string? _currentAudioPath;
    private DateTime _recordingStartTime;
    private MeetingDetectedEventArgs? _currentMeeting;
    private SessionState _state = SessionState.Idle;

    public SessionState State
    {
        get
        {
            lock (_sync)
            {
                return _state;
            }
        }
    }

    public event EventHandler<RecordingRequestedEventArgs>? RecordingRequested;
    public event EventHandler? RecordingStopped;
    public event EventHandler<SessionStateChangedEventArgs>? StateChanged;

    public SessionCoordinator(
        IAudioSessionMonitor audioSessionMonitor,
        IDateTimeProvider dateTimeProvider,
        TimeSpan debounceDuration,
        AppSettings settings,
        IFileIOService fileIOService,
        ICloudSyncService cloudSyncService,
        ICloudSyncService? notebookLmSyncService = null)
    {
        _audioSessionMonitor = audioSessionMonitor;
        _dateTimeProvider = dateTimeProvider;
        _ = debounceDuration;
        _settings = settings;
        _fileIOService = fileIOService;
        _cloudSyncService = cloudSyncService;
        _notebookLmSyncService = notebookLmSyncService;

        _audioSessionMonitor.MeetingStarted += OnMeetingStarted;
        _audioSessionMonitor.MeetingEnded += OnMeetingEnded;
    }

    public void Start()
    {
        if (_audioSessionMonitor.IsMonitoring)
        {
            return;
        }

        _audioSessionMonitor.StartMonitoring();
        TransitionTo(SessionState.Detecting);
    }

    public void Stop()
    {
        if (_audioSessionMonitor.IsMonitoring)
        {
            _audioSessionMonitor.StopMonitoring();
        }

        // Also handle Saving: if OnMeetingEnded is already in-flight on the
        // background thread, its guard (State != Recording) will reject the call,
        // but we still need to ensure we land on Idle when done.
        var state = State;
        if (state is SessionState.Recording or SessionState.Saving)
        {
            OnMeetingEnded(this, EventArgs.Empty);
        }
        else
        {
            TransitionTo(SessionState.Idle);
        }
    }

    public void StopRecordingManually()
    {
        if (State != SessionState.Recording)
        {
            return;
        }

        OnMeetingEnded(this, EventArgs.Empty);

        if (!_audioSessionMonitor.IsMonitoring)
        {
            return;
        }

        var currentMeeting = _audioSessionMonitor.GetCurrentActiveMeeting();
        if (currentMeeting is not null)
        {
            OnMeetingStarted(this, currentMeeting);
        }
    }

    private void OnMeetingStarted(object? sender, MeetingDetectedEventArgs e)
    {
        string audioPath;
        lock (_sync)
        {
            if (_state == SessionState.Recording || _state == SessionState.Saving)
            {
                return;
            }

            _currentMeeting = e;
            _recordingStartTime = _dateTimeProvider.Now;

            string ext = _settings.OutputFormat == OutputFormat.Mp3 ? "mp3" : "wav";
            string baseName = $"{_recordingStartTime:yyyyMMdd_HHmmss}_Meeting";
            string? titlePrefix = SanitizeFileNameSegment(e.WindowTitle);

            string fileName = string.IsNullOrWhiteSpace(titlePrefix)
                ? $"{baseName}.{ext}"
                : $"{baseName}_{titlePrefix}.{ext}";
            audioPath = Path.Combine(_settings.OutputDirectory, fileName);
            _currentAudioPath = audioPath;
        }

        // Guarantee the output directory exists before the recorder opens the audio file.
        // This handles paths typed manually in Settings that may not yet exist on disk.
        _fileIOService.EnsureDirectory(_settings.OutputDirectory);

        RecordingRequested?.Invoke(this, new RecordingRequestedEventArgs(e, audioPath));
        TransitionTo(SessionState.Recording);
    }

    private void OnMeetingEnded(object? sender, EventArgs e)
    {
        string? audioPath;
        DateTime recordingStartTime;
        SessionStateChangedEventArgs? savingTransition;

        lock (_sync)
        {
            if (_state != SessionState.Recording)
            {
                return;
            }

            savingTransition = new SessionStateChangedEventArgs(_state, SessionState.Saving);
            _state = SessionState.Saving;
            audioPath = _currentAudioPath;
            recordingStartTime = _recordingStartTime;
            _currentAudioPath = null;
            _currentMeeting = null;
        }

        StateChanged?.Invoke(this, savingTransition);
        RecordingStopped?.Invoke(this, EventArgs.Empty);

        var duration = _dateTimeProvider.Now - recordingStartTime;
        var activeDuration = duration;
        if (sender != this)
        {
            activeDuration -= TimeSpan.FromSeconds(_settings.DebounceSeconds);
        }

        bool discard = false;
        string? discardReason = null;

        if (activeDuration < TimeSpan.FromSeconds(10))
        {
            discard = true;
            discardReason = $"active duration: {activeDuration.TotalSeconds:F1}s";
        }
        else if (audioPath != null)
        {
            long fileSize = _fileIOService.GetFileSize(audioPath);
            double minSizeBytes = _settings.MinFileSizeMb * 1024 * 1024;
            if (fileSize < minSizeBytes)
            {
                discard = true;
                discardReason = $"file size: {fileSize / (1024.0 * 1024.0):F2}MB (threshold: {_settings.MinFileSizeMb}MB)";
            }
        }

        if (discard)
        {
            if (audioPath != null)
            {
                try
                {
                    _fileIOService.DeleteFile(audioPath);
                    System.Diagnostics.Debug.WriteLine($"Discarded recording ({discardReason}): {audioPath}");
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Failed to delete discarded recording file '{audioPath}': {ex.Message}");
                }
            }
        }
        else
        {
            if (_settings.GoogleDriveEnabled && audioPath != null)
            {
                _cloudSyncService.EnqueueUpload(audioPath);
            }

            if (_settings.NotebookLmEnabled && _notebookLmSyncService != null && audioPath != null)
            {
                _notebookLmSyncService.EnqueueUpload(audioPath);
            }
        }

        TransitionTo(_audioSessionMonitor.IsMonitoring ? SessionState.Detecting : SessionState.Idle);
    }

    private void TransitionTo(SessionState nextState)
    {
        SessionStateChangedEventArgs? transition;
        lock (_sync)
        {
            if (_state == nextState)
            {
                return;
            }

            transition = new SessionStateChangedEventArgs(_state, nextState);
            _state = nextState;
        }

        StateChanged?.Invoke(this, transition);
    }

    private static string? SanitizeFileNameSegment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        var cleaned = new string(value
            .Trim()
            .Select(c => invalidChars.Contains(c) ? '_' : c)
            .ToArray());

        cleaned = cleaned.Replace(' ', '_');
        while (cleaned.Contains("__", StringComparison.Ordinal))
        {
            cleaned = cleaned.Replace("__", "_", StringComparison.Ordinal);
        }

        return cleaned.Trim('_') switch
        {
            "" => null,
            var s when s.Length > 60 => s[..60],
            var s => s
        };
    }

    public void Dispose()
    {
        _audioSessionMonitor.MeetingStarted -= OnMeetingStarted;
        _audioSessionMonitor.MeetingEnded -= OnMeetingEnded;
    }
}
