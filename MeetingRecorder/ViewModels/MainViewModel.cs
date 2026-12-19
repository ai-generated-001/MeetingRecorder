using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MeetingRecorder.Models;
using MeetingRecorder.Services;

namespace MeetingRecorder.ViewModels;

public enum AppStatus
{
    Idle,
    Detecting,
    Recording
}

public enum StatusMessageCategory
{
    Idle,
    Detecting,
    Recording,
    Uploading,
    UploadSuccess,
    UploadError
}

public partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly AppSettings _settings;
    private readonly IAudioRecorder _recorder;
    private readonly SessionCoordinator _sessionCoordinator;
    private readonly IFileIOService _fileIOService;
    private readonly IDateTimeProvider _dateTimeProvider;
    private readonly ICloudSyncService _cloudSyncService;
    private readonly INotebookLmSyncService? _notebookLmSyncService;
    private readonly IServiceProvider _serviceProvider;
    private readonly AppLogger _appLogger;

    [ObservableProperty]
    private AppStatus _status = AppStatus.Idle;

    [ObservableProperty]
    private string _statusText = Resources.Idle;

    [ObservableProperty]
    private StatusMessageCategory _statusCategory = StatusMessageCategory.Idle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOrganizeProgress))]
    private bool _isOrganizing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOrganizeProgress))]
    private string _organizeStatusText = "";

    [ObservableProperty]
    private int _organizeProgressValue;

    public bool ShowOrganizeProgress => IsOrganizing || !string.IsNullOrWhiteSpace(OrganizeStatusText);


    [ObservableProperty]
    private string _driveUploadStatusText = Resources.UploadStatusIdle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRetryDriveUpload))]
    private StatusMessageCategory _driveUploadStatusCategory = StatusMessageCategory.Idle;

    [ObservableProperty]
    private string _notebookLmUploadStatusText = Resources.UploadStatusIdle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRetryNotebookLmUpload))]
    private StatusMessageCategory _notebookLmUploadStatusCategory = StatusMessageCategory.Idle;

    private readonly Queue<string> _pendingDriveFiles = new();
    private readonly List<string> _failedDriveFiles = new();
    private bool _driveFileFailureHandled;

    private readonly Queue<string> _pendingNotebookLmFiles = new();
    private readonly List<string> _failedNotebookLmFiles = new();
    private bool _notebookLmFileFailureHandled;

    public bool CanRetryDriveUpload =>
        DriveUploadStatusCategory == StatusMessageCategory.UploadError && _failedDriveFiles.Count > 0;

    public bool CanRetryNotebookLmUpload =>
        NotebookLmUploadStatusCategory == StatusMessageCategory.UploadError && _failedNotebookLmFiles.Count > 0;

    partial void OnDriveUploadStatusCategoryChanged(StatusMessageCategory value)
    {
        RetryDriveUploadCommand.NotifyCanExecuteChanged();
    }

    partial void OnNotebookLmUploadStatusCategoryChanged(StatusMessageCategory value)
    {
        RetryNotebookLmUploadCommand.NotifyCanExecuteChanged();
    }

    private string? _micWarningText;

    partial void OnStatusChanged(AppStatus value)
    {
        _micWarningText = null;
        UpdateStatusText();
        StartMonitoringCommand.NotifyCanExecuteChanged();
        StopMonitoringCommand.NotifyCanExecuteChanged();
        StopRecordingCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ToggleMonitoringText));
    }

    public OutputFormat OutputFormat
    {
        get => _settings.OutputFormat;
        set
        {
            if (_settings.OutputFormat != value)
            {
                _settings.OutputFormat = value;
                OnPropertyChanged();
                App.SaveSettings(_settings);
            }
        }
    }

    public string SettingsButtonText => Resources.Settings;
    public string ExitButtonText => Resources.Exit;
    public string AppTitle => string.Format("{0} {1}", Resources.AppTitle, GitHubUpdateService.GetCurrentVersion());
    public string HeaderTitle => Resources.HeaderTitle;
    public string AppDescription => Resources.AppDescription;
    public string StatusLabel => Resources.StatusLabel;
    public string OutputFormatLabel => Resources.OutputFormatLabel;
    public string MicrophoneDeviceLabel => Resources.MicrophoneDeviceLabel;
    public string StartMonitoringText => Resources.StartMonitoring;
    public string StopMonitoringText => Resources.StopMonitoring;
    public string ToggleMonitoringText => Status == AppStatus.Idle ? Resources.StartMonitoring : Resources.StopMonitoring;
    public string StopRecordingText => Resources.StopRecording;
    public string OpenFolderText => Resources.OpenFolder;
    public string ShowStatusWindowText => Resources.ShowStatusWindow;
    public string UploadToCloudText => Resources.UploadToCloud;
    public string RetryUploadText => Resources.RetryUpload;
    public string DriveUploadLabel => Resources.DriveUploadLabel;
    public string NotebookLmUploadLabel => Resources.NotebookLmUploadLabel;
    public bool IsNotebookLmEnabled => _settings.NotebookLmEnabled;

    public string RememberMicrophoneDeviceLabel => Resources.RememberMicrophoneDeviceLabel;

    public bool RememberMicrophoneDevice
    {
        get => _settings.RememberMicrophoneDevice;
        set
        {
            if (_settings.RememberMicrophoneDevice != value)
            {
                _settings.RememberMicrophoneDevice = value;
                if (!value)
                {
                    _settings.MicrophoneDeviceId = "";
                }
                else
                {
                    _settings.MicrophoneDeviceId = _selectedMicrophoneDeviceId;
                }
                OnPropertyChanged();
                App.SaveSettings(_settings);

                try
                {
                    var settingsWindow = System.Windows.Application.Current?.Windows
                        .OfType<SettingsWindow>()
                        .FirstOrDefault();
                    if (settingsWindow?.DataContext is SettingsViewModel settingsVm)
                    {
                        settingsVm.SyncRememberMicrophoneDevice(value);
                    }
                }
                catch { }
            }
        }
    }

    public void SyncRememberMicrophoneDevice(bool value)
    {
        if (_settings.RememberMicrophoneDevice != value)
        {
            _settings.RememberMicrophoneDevice = value;
        }
        ExecuteOnUIThread(() =>
        {
            OnPropertyChanged(nameof(RememberMicrophoneDevice));
        });
    }

    private readonly IAudioDeviceService? _audioDeviceService;
    public ObservableCollection<AudioDeviceItem> AvailableMicrophones { get; } = new();

    private bool _isPopulatingMicrophones;
    private string _selectedMicrophoneDeviceId = "";
    private AudioDeviceItem? _selectedMicrophone;

    public AudioDeviceItem? SelectedMicrophone
    {
        get => _selectedMicrophone;
        set
        {
            if (_isPopulatingMicrophones || value == null) return;
            ApplyMicrophoneChange(value.Id);
        }
    }

    public string SelectedMicrophoneDeviceId
    {
        get => _selectedMicrophoneDeviceId;
        set
        {
            if (_isPopulatingMicrophones) return;
            ApplyMicrophoneChange(value);
        }
    }

    private void ApplyMicrophoneChange(string? deviceId)
    {
        var newVal = deviceId ?? "";
        var matchingItem = AvailableMicrophones.FirstOrDefault(m => m.Id == newVal)
            ?? AvailableMicrophones.FirstOrDefault();

        if (_selectedMicrophoneDeviceId != newVal ||
            !Equals(_selectedMicrophone, matchingItem) ||
            (_settings.RememberMicrophoneDevice && _settings.MicrophoneDeviceId != newVal))
        {
            _selectedMicrophoneDeviceId = newVal;
            _selectedMicrophone = matchingItem;
            if (_settings.RememberMicrophoneDevice)
            {
                _settings.MicrophoneDeviceId = newVal;
            }
            OnPropertyChanged(nameof(SelectedMicrophone));
            OnPropertyChanged(nameof(SelectedMicrophoneDeviceId));
            App.SaveSettings(_settings);
            _recorder.SwitchMicrophone(newVal);

            try
            {
                var settingsWindow = System.Windows.Application.Current?.Windows
                    .OfType<SettingsWindow>()
                    .FirstOrDefault();
                if (settingsWindow?.DataContext is SettingsViewModel settingsVm)
                {
                    settingsVm.SyncSelectedMicrophone(newVal);
                }
            }
            catch { }
        }
    }

    public void SyncSelectedMicrophone(string deviceId)
    {
        var newVal = deviceId ?? "";
        _selectedMicrophoneDeviceId = newVal;
        if (_settings.RememberMicrophoneDevice && _settings.MicrophoneDeviceId != newVal)
        {
            _settings.MicrophoneDeviceId = newVal;
        }
        ExecuteOnUIThread(() =>
        {
            _selectedMicrophone = AvailableMicrophones.FirstOrDefault(m => m.Id == newVal)
                ?? AvailableMicrophones.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedMicrophone));
            OnPropertyChanged(nameof(SelectedMicrophoneDeviceId));
        });
    }

    public MainViewModel(
        AppSettings settings,
        IAudioRecorder recorder,
        SessionCoordinator sessionCoordinator,
        IFileIOService fileIOService,
        IDateTimeProvider dateTimeProvider,
        ICloudSyncService cloudSyncService,
        IServiceProvider serviceProvider,
        AppLogger? appLogger = null,
        IAudioDeviceService? audioDeviceService = null,
        INotebookLmSyncService? notebookLmSyncService = null)
    {
        _settings = settings;
        _recorder = recorder;
        _sessionCoordinator = sessionCoordinator;
        _fileIOService = fileIOService;
        _dateTimeProvider = dateTimeProvider;
        _cloudSyncService = cloudSyncService;
        _notebookLmSyncService = notebookLmSyncService;
        _serviceProvider = serviceProvider;
        _appLogger = appLogger ?? new AppLogger();
        _audioDeviceService = audioDeviceService ?? serviceProvider.GetService<IAudioDeviceService>();

        _selectedMicrophoneDeviceId = _settings.MicrophoneDeviceId ?? "";
        if (_audioDeviceService != null)
        {
            _audioDeviceService.DevicesChanged += OnAudioDevicesChanged;
            _audioDeviceService.DefaultDeviceChanged += OnAudioDevicesChanged;
        }
        PopulateMicrophonesDirect();

        _sessionCoordinator.RecordingRequested += OnRecordingRequested;
        _sessionCoordinator.RecordingStopped += OnRecordingStopped;
        _sessionCoordinator.StateChanged += OnStateChanged;
        _cloudSyncService.UploadFailed += OnUploadFailed;
        _cloudSyncService.UploadFileFailed += OnUploadFileFailed;
        _cloudSyncService.UploadCompleted += OnUploadCompleted;
        _cloudSyncService.UploadEnqueued += OnUploadEnqueued;
        _cloudSyncService.OrganizeProgressChanged += OnOrganizeProgressChanged;

        if (_notebookLmSyncService != null)
        {
            _notebookLmSyncService.UploadFailed += OnNotebookLmUploadFailed;
            _notebookLmSyncService.UploadFileFailed += OnNotebookLmUploadFileFailed;
            _notebookLmSyncService.UploadCompleted += OnNotebookLmUploadCompleted;
            _notebookLmSyncService.UploadEnqueued += OnNotebookLmUploadEnqueued;
        }
        
        _recorder.MicrophoneWarning += OnMicrophoneWarning;
        _recorder.MicrophoneRestored += OnMicrophoneRestored;

        IsOrganizing = _cloudSyncService.IsOrganizing;
        OrganizeStatusText = _cloudSyncService.OrganizeStatusText;
        OrganizeProgressValue = _cloudSyncService.OrganizeProgressValue;
        UpdateUploadIdleStatuses();

        if (DesignerProperties.GetIsInDesignMode(new DependencyObject()))
        {
            Status = AppStatus.Idle;
            return;
        }

        StartMonitoring();
    }

    [RelayCommand]
    private void OpenFolder()
    {
        _fileIOService.EnsureDirectory(_settings.OutputDirectory);
        Process.Start("explorer.exe", _settings.OutputDirectory)?.Dispose();
    }

    [RelayCommand]
    private void OpenSettings()
    {
        var settingsWindow = _serviceProvider.GetRequiredService<SettingsWindow>();
        settingsWindow.Owner = System.Windows.Application.Current?.MainWindow;

        if (settingsWindow.ShowDialog() == true)
        {
            UpdateLanguage();
        }
        OnPropertyChanged(nameof(SelectedMicrophone));
        OnPropertyChanged(nameof(SelectedMicrophoneDeviceId));
        OnPropertyChanged(nameof(IsNotebookLmEnabled));
        UpdateUploadIdleStatuses();
    }

    [RelayCommand(CanExecute = nameof(CanStartMonitoring))]
    private void StartMonitoring()
    {
        _sessionCoordinator.Start();
    }

    private bool CanStartMonitoring() => Status == AppStatus.Idle;

    [RelayCommand(CanExecute = nameof(CanStopMonitoring))]
    private void StopMonitoring()
    {
        _sessionCoordinator.Stop();
    }

    private bool CanStopMonitoring() => Status != AppStatus.Idle;

    [RelayCommand]
    private void ToggleMonitoring()
    {
        if (Status == AppStatus.Idle)
        {
            _sessionCoordinator.Start();
        }
        else
        {
            _sessionCoordinator.Stop();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStopRecording))]
    private void StopRecording()
    {
        _sessionCoordinator.StopRecordingManually();
    }

    private bool CanStopRecording() => Status == AppStatus.Recording;

    [RelayCommand]
    private void Exit()
    {
        System.Windows.Application.Current.Shutdown();
    }

    public void UpdateLanguage()
    {
        OnPropertyChanged(nameof(SettingsButtonText));
        OnPropertyChanged(nameof(ExitButtonText));
        OnPropertyChanged(nameof(AppTitle));
        OnPropertyChanged(nameof(HeaderTitle));
        OnPropertyChanged(nameof(AppDescription));
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(OutputFormatLabel));
        OnPropertyChanged(nameof(MicrophoneDeviceLabel));
        OnPropertyChanged(nameof(RememberMicrophoneDeviceLabel));
        OnPropertyChanged(nameof(StartMonitoringText));
        OnPropertyChanged(nameof(StopMonitoringText));
        OnPropertyChanged(nameof(ToggleMonitoringText));
        OnPropertyChanged(nameof(StopRecordingText));
        OnPropertyChanged(nameof(OpenFolderText));
        OnPropertyChanged(nameof(ShowStatusWindowText));
        OnPropertyChanged(nameof(UploadToCloudText));
        OnPropertyChanged(nameof(RetryUploadText));
        OnPropertyChanged(nameof(DriveUploadLabel));
        OnPropertyChanged(nameof(NotebookLmUploadLabel));
        OnPropertyChanged(nameof(IsNotebookLmEnabled));
        UpdateUploadIdleStatuses();
        RefreshMicrophones();
        UpdateStatusText();
    }

    private void UpdateUploadIdleStatuses()
    {
        if (!_settings.GoogleDriveEnabled)
        {
            DriveUploadStatusCategory = StatusMessageCategory.Idle;
            DriveUploadStatusText = Resources.UploadStatusDisabled;
        }
        else if (DriveUploadStatusCategory == StatusMessageCategory.Idle)
        {
            DriveUploadStatusText = Resources.UploadStatusIdle;
        }

        if (!_settings.NotebookLmEnabled)
        {
            NotebookLmUploadStatusCategory = StatusMessageCategory.Idle;
            NotebookLmUploadStatusText = Resources.UploadStatusDisabled;
        }
        else if (NotebookLmUploadStatusCategory == StatusMessageCategory.Idle)
        {
            NotebookLmUploadStatusText = Resources.UploadStatusIdle;
        }
    }

    private string? _currentAudioFilePath;

    private void OnRecordingRequested(object? sender, RecordingRequestedEventArgs e)
    {
        _currentAudioFilePath = e.AudioFilePath;
        try
        {
            _recorder.Start(e.AudioFilePath, _settings.OutputFormat);
            _appLogger.Log(LogLevel.Info, $"Recording started: {Path.GetFileName(e.AudioFilePath)}");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to start recording '{e.AudioFilePath}': {ex}");
            _appLogger.Log(LogLevel.Error, $"Failed to start recording: {ex.Message}");
        }
    }

    private void OnRecordingStopped(object? sender, EventArgs e)
    {
        try
        {
            _recorder.Stop();
            _appLogger.Log(LogLevel.Info, $"Recording stopped: {Path.GetFileName(_currentAudioFilePath ?? string.Empty)}");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to stop recording: {ex}");
            _appLogger.Log(LogLevel.Error, $"Failed to stop recording: {ex.Message}");
        }
    }

    private void ExecuteOnUIThread(Action action)
    {
        if (System.Windows.Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(action);
        }
        else
        {
            action();
        }
    }

    [RelayCommand]
    private void OpenLogWindow()
    {
        var existing = System.Windows.Application.Current?.Windows
            .OfType<LogWindow>()
            .FirstOrDefault();

        if (existing != null)
        {
            if (existing.WindowState == System.Windows.WindowState.Minimized)
                existing.WindowState = System.Windows.WindowState.Normal;
            existing.Activate();
        }
        else
        {
            var window = _serviceProvider.GetRequiredService<LogWindow>();
            window.Owner = System.Windows.Application.Current?.MainWindow;
            window.Show();
        }
    }

    // ── Google Drive upload log handlers ─────────────────────────────────────

    private void OnUploadEnqueued(object? sender, string filePath)
    {
        ExecuteOnUIThread(() =>
        {
            if (!string.IsNullOrWhiteSpace(filePath))
            {
                _pendingDriveFiles.Enqueue(filePath);
                RemoveFailedFile(_failedDriveFiles, filePath);
                OnPropertyChanged(nameof(CanRetryDriveUpload));
                RetryDriveUploadCommand.NotifyCanExecuteChanged();
            }
            DriveUploadStatusCategory = StatusMessageCategory.Uploading;
            DriveUploadStatusText = string.Format(Resources.UploadingFile, Path.GetFileName(filePath));
        });
        _appLogger.Log(LogLevel.Info, $"Google Drive: queued {Path.GetFileName(filePath)}");
    }

    private void OnUploadFileFailed(object? sender, UploadFailedEventArgs e)
    {
        ExecuteOnUIThread(() =>
        {
            _driveFileFailureHandled = true;
            RemoveFromQueue(_pendingDriveFiles, e.FilePath);
            AddFailedFile(_failedDriveFiles, e.FilePath);
            DriveUploadStatusCategory = StatusMessageCategory.UploadError;
            DriveUploadStatusText = string.Format(Resources.UploadFailed, e.ErrorMessage);
            OnPropertyChanged(nameof(CanRetryDriveUpload));
            RetryDriveUploadCommand.NotifyCanExecuteChanged();
        });
        _appLogger.Log(LogLevel.Error, $"Google Drive upload failed: {e.ErrorMessage}");
    }

    private void OnUploadFailed(object? sender, string errorMessage)
    {
        bool alreadyLogged = false;
        ExecuteOnUIThread(() =>
        {
            if (_driveFileFailureHandled)
            {
                _driveFileFailureHandled = false;
                alreadyLogged = true;
                return;
            }

            if (_pendingDriveFiles.Count > 0)
            {
                AddFailedFile(_failedDriveFiles, _pendingDriveFiles.Dequeue());
            }
            DriveUploadStatusCategory = StatusMessageCategory.UploadError;
            DriveUploadStatusText = string.Format(Resources.UploadFailed, errorMessage);
            OnPropertyChanged(nameof(CanRetryDriveUpload));
            RetryDriveUploadCommand.NotifyCanExecuteChanged();
        });
        if (!alreadyLogged)
        {
            _appLogger.Log(LogLevel.Error, $"Google Drive upload failed: {errorMessage}");
        }
    }

    private void OnUploadCompleted(object? sender, string filePath)
    {
        ExecuteOnUIThread(() =>
        {
            RemoveFromQueue(_pendingDriveFiles, filePath);
            RemoveFailedFile(_failedDriveFiles, filePath);
            DriveUploadStatusCategory = StatusMessageCategory.UploadSuccess;
            DriveUploadStatusText = string.Format(Resources.UploadSucceeded, Path.GetFileName(filePath));
            OnPropertyChanged(nameof(CanRetryDriveUpload));
            RetryDriveUploadCommand.NotifyCanExecuteChanged();
        });
        _appLogger.Log(LogLevel.Success, $"Google Drive: uploaded {Path.GetFileName(filePath)}");
    }

    [RelayCommand(CanExecute = nameof(CanRetryDriveUpload))]
    private void RetryDriveUpload()
    {
        if (_failedDriveFiles.Count == 0) return;

        var filesToRetry = _failedDriveFiles.ToList();
        _failedDriveFiles.Clear();
        OnPropertyChanged(nameof(CanRetryDriveUpload));
        RetryDriveUploadCommand.NotifyCanExecuteChanged();

        foreach (var filePath in filesToRetry)
        {
            DriveUploadStatusCategory = StatusMessageCategory.Uploading;
            DriveUploadStatusText = string.Format(Resources.UploadingFile, Path.GetFileName(filePath));
            _cloudSyncService.EnqueueUpload(filePath);
        }
    }

    // ── Gemini Notebook upload log handlers ──────────────────────────────────

    private void OnNotebookLmUploadEnqueued(object? sender, string filePath)
    {
        ExecuteOnUIThread(() =>
        {
            if (!string.IsNullOrWhiteSpace(filePath))
            {
                _pendingNotebookLmFiles.Enqueue(filePath);
                RemoveFailedFile(_failedNotebookLmFiles, filePath);
                OnPropertyChanged(nameof(CanRetryNotebookLmUpload));
                RetryNotebookLmUploadCommand.NotifyCanExecuteChanged();
            }
            NotebookLmUploadStatusCategory = StatusMessageCategory.Uploading;
            NotebookLmUploadStatusText = string.Format(Resources.UploadingFile, Path.GetFileName(filePath));
        });
        _appLogger.Log(LogLevel.Info, $"Gemini Notebook: queued {Path.GetFileName(filePath)}");
    }

    private void OnNotebookLmUploadFileFailed(object? sender, UploadFailedEventArgs e)
    {
        ExecuteOnUIThread(() =>
        {
            _notebookLmFileFailureHandled = true;
            RemoveFromQueue(_pendingNotebookLmFiles, e.FilePath);
            AddFailedFile(_failedNotebookLmFiles, e.FilePath);
            NotebookLmUploadStatusCategory = StatusMessageCategory.UploadError;
            NotebookLmUploadStatusText = string.Format(Resources.UploadFailed, e.ErrorMessage);
            OnPropertyChanged(nameof(CanRetryNotebookLmUpload));
            RetryNotebookLmUploadCommand.NotifyCanExecuteChanged();
        });
        _appLogger.Log(LogLevel.Error, $"Gemini Notebook upload failed: {e.ErrorMessage}");
    }

    private void OnNotebookLmUploadFailed(object? sender, string errorMessage)
    {
        bool alreadyLogged = false;
        ExecuteOnUIThread(() =>
        {
            if (_notebookLmFileFailureHandled)
            {
                _notebookLmFileFailureHandled = false;
                alreadyLogged = true;
                return;
            }

            if (_pendingNotebookLmFiles.Count > 0)
            {
                AddFailedFile(_failedNotebookLmFiles, _pendingNotebookLmFiles.Dequeue());
            }
            NotebookLmUploadStatusCategory = StatusMessageCategory.UploadError;
            NotebookLmUploadStatusText = string.Format(Resources.UploadFailed, errorMessage);
            OnPropertyChanged(nameof(CanRetryNotebookLmUpload));
            RetryNotebookLmUploadCommand.NotifyCanExecuteChanged();
        });
        if (!alreadyLogged)
        {
            _appLogger.Log(LogLevel.Error, $"Gemini Notebook upload failed: {errorMessage}");
        }
    }

    private void OnNotebookLmUploadCompleted(object? sender, string filePath)
    {
        ExecuteOnUIThread(() =>
        {
            RemoveFromQueue(_pendingNotebookLmFiles, filePath);
            RemoveFailedFile(_failedNotebookLmFiles, filePath);
            NotebookLmUploadStatusCategory = StatusMessageCategory.UploadSuccess;
            NotebookLmUploadStatusText = string.Format(Resources.UploadSucceeded, Path.GetFileName(filePath));
            OnPropertyChanged(nameof(CanRetryNotebookLmUpload));
            RetryNotebookLmUploadCommand.NotifyCanExecuteChanged();
        });
        _appLogger.Log(LogLevel.Success, $"Gemini Notebook: uploaded {Path.GetFileName(filePath)}");
    }

    [RelayCommand(CanExecute = nameof(CanRetryNotebookLmUpload))]
    private void RetryNotebookLmUpload()
    {
        if (_notebookLmSyncService == null || _failedNotebookLmFiles.Count == 0) return;

        var filesToRetry = _failedNotebookLmFiles.ToList();
        _failedNotebookLmFiles.Clear();
        OnPropertyChanged(nameof(CanRetryNotebookLmUpload));
        RetryNotebookLmUploadCommand.NotifyCanExecuteChanged();

        foreach (var filePath in filesToRetry)
        {
            NotebookLmUploadStatusCategory = StatusMessageCategory.Uploading;
            NotebookLmUploadStatusText = string.Format(Resources.UploadingFile, Path.GetFileName(filePath));
            _notebookLmSyncService.EnqueueUpload(filePath);
        }
    }

    private static void RemoveFromQueue(Queue<string> queue, string filePath)
    {
        if (queue.Count == 0) return;
        int count = queue.Count;
        bool removed = false;
        for (int i = 0; i < count; i++)
        {
            var item = queue.Dequeue();
            if (!removed && string.Equals(item, filePath, StringComparison.OrdinalIgnoreCase))
            {
                removed = true;
                continue;
            }
            queue.Enqueue(item);
        }
    }

    private static void AddFailedFile(List<string> failedFiles, string filePath)
    {
        if (!string.IsNullOrWhiteSpace(filePath) &&
            !failedFiles.Any(f => string.Equals(f, filePath, StringComparison.OrdinalIgnoreCase)))
        {
            failedFiles.Add(filePath);
        }
    }

    private static void RemoveFailedFile(List<string> failedFiles, string filePath)
    {
        failedFiles.RemoveAll(f => string.Equals(f, filePath, StringComparison.OrdinalIgnoreCase));
    }

    private void OnStateChanged(object? sender, SessionStateChangedEventArgs e)
    {
        ExecuteOnUIThread(() =>
        {
            Status = e.NewState switch
            {
                SessionState.Idle => AppStatus.Idle,
                SessionState.Detecting => AppStatus.Detecting,
                SessionState.Recording => AppStatus.Recording,
                SessionState.Saving => AppStatus.Detecting,
                _ => AppStatus.Idle
            };
        });
    }

    [RelayCommand]
    private void ManualUpload()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Resources.UploadToCloud,
            InitialDirectory = Directory.Exists(_settings.OutputDirectory)
                ? _settings.OutputDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Filter = "Audio Files (*.mp3;*.wav)|*.mp3;*.wav|All Files (*.*)|*.*",
            Multiselect = false
        };

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FileName))
        {
            EnqueueManualUpload(dialog.FileName);
        }
    }

    internal void EnqueueManualUpload(string filePath)
    {
        DriveUploadStatusCategory = StatusMessageCategory.Uploading;
        DriveUploadStatusText = string.Format(Resources.UploadingFile, Path.GetFileName(filePath));
        _cloudSyncService.EnqueueUpload(filePath);

        if (_settings.NotebookLmEnabled && _notebookLmSyncService != null)
        {
            NotebookLmUploadStatusCategory = StatusMessageCategory.Uploading;
            NotebookLmUploadStatusText = string.Format(Resources.UploadingFile, Path.GetFileName(filePath));
            _notebookLmSyncService.EnqueueUpload(filePath);
        }
    }

    /// <summary>
    /// Called on the thread-pool when an upload permanently fails after all retries.
    /// Marshals to the UI thread and shows a transient error in the status area.
    /// </summary>

    private void OnMicrophoneWarning(object? sender, string message)
    {
        var warningText = string.IsNullOrWhiteSpace(message) ? Resources.MicrophoneSilentWarning : message;
        ExecuteOnUIThread(() =>
        {
            _micWarningText = warningText;
            UpdateStatusText();
        });
        _appLogger.Log(LogLevel.Warning, $"Microphone warning: {warningText}");
    }

    private void OnMicrophoneRestored(object? sender, EventArgs e)
    {
        ExecuteOnUIThread(() =>
        {
            _micWarningText = null;
            UpdateStatusText();
        });
        _appLogger.Log(LogLevel.Info, "Microphone signal restored");
    }

    private System.Threading.Timer? _deviceRefreshDebounce;
    private readonly object _deviceRefreshLock = new();
    private volatile bool _disposed;
    internal int DeviceRefreshDebounceMs { get; set; } = 150;

    internal static void SyncMicrophoneList(
        ObservableCollection<AudioDeviceItem> target,
        IReadOnlyList<AudioDeviceItem> source)
    {
        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!source.Any(s => s.Id == target[i].Id))
            {
                target.RemoveAt(i);
            }
        }

        for (int i = 0; i < source.Count; i++)
        {
            var desired = source[i];
            int existingIndex = -1;
            for (int j = i; j < target.Count; j++)
            {
                if (target[j].Id == desired.Id)
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex < 0)
            {
                target.Insert(i, desired);
            }
            else
            {
                if (existingIndex != i)
                {
                    target.Move(existingIndex, i);
                }
                if (target[i] != desired)
                {
                    target[i] = desired;
                }
            }
        }

        while (target.Count > source.Count)
        {
            target.RemoveAt(target.Count - 1);
        }
    }

    private void PopulateMicrophonesDirect()
    {
        bool fellBackToDefault = false;
        _isPopulatingMicrophones = true;
        try
        {
            var devices = _audioDeviceService?.GetAvailableMicrophones() ?? new List<AudioDeviceItem>
            {
                new AudioDeviceItem(Resources.MicrophoneDefault, "")
            };

            SyncMicrophoneList(AvailableMicrophones, devices);

            var currentTargetId = _selectedMicrophoneDeviceId ?? "";

            if (!AvailableMicrophones.Any(m => m.Id == currentTargetId))
            {
                fellBackToDefault = !string.IsNullOrEmpty(currentTargetId);
                _selectedMicrophoneDeviceId = "";
            }
            else
            {
                _selectedMicrophoneDeviceId = currentTargetId;
            }

            _selectedMicrophone = AvailableMicrophones.FirstOrDefault(m => m.Id == _selectedMicrophoneDeviceId)
                ?? AvailableMicrophones.FirstOrDefault();

            OnPropertyChanged(nameof(SelectedMicrophone));
            OnPropertyChanged(nameof(SelectedMicrophoneDeviceId));

            if (!fellBackToDefault && string.IsNullOrEmpty(_selectedMicrophoneDeviceId) && _recorder.IsRecording)
            {
                _recorder.SwitchMicrophone("");
            }
        }
        finally
        {
            _isPopulatingMicrophones = false;
        }

        if (fellBackToDefault)
        {
            if (_settings.RememberMicrophoneDevice)
            {
                _settings.MicrophoneDeviceId = "";
            }
            App.SaveSettings(_settings);
            _recorder.SwitchMicrophone("");

            try
            {
                var settingsWindow = System.Windows.Application.Current?.Windows
                    .OfType<SettingsWindow>()
                    .FirstOrDefault();
                if (settingsWindow?.DataContext is SettingsViewModel settingsVm)
                {
                    settingsVm.SyncSelectedMicrophone("");
                }
            }
            catch { }
        }
    }

    [RelayCommand]
    public void RefreshMicrophones()
    {
        ExecuteOnUIThread(PopulateMicrophonesDirect);
    }

    private void OnAudioDevicesChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;

        if (DeviceRefreshDebounceMs <= 0)
        {
            RefreshMicrophones();
            return;
        }

        lock (_deviceRefreshLock)
        {
            if (_disposed) return;
            _deviceRefreshDebounce?.Dispose();
            _deviceRefreshDebounce = new System.Threading.Timer(_ =>
            {
                if (!_disposed)
                {
                    RefreshMicrophones();
                }
            }, null, DeviceRefreshDebounceMs, Timeout.Infinite);
        }
    }

    private void UpdateStatusText()
    {
        if (Status == AppStatus.Recording)
        {
            StatusText = !string.IsNullOrWhiteSpace(_micWarningText)
                ? $"{Resources.Recording} (⚠️ {_micWarningText})"
                : Resources.Recording;
            StatusCategory = StatusMessageCategory.Recording;
            return;
        }

        StatusText = Status switch
        {
            AppStatus.Idle => Resources.Idle,
            AppStatus.Detecting => Resources.StatusDetecting,
            AppStatus.Recording => Resources.Recording,
            _ => Resources.StatusUnknown
        };

        StatusCategory = Status switch
        {
            AppStatus.Idle => StatusMessageCategory.Idle,
            AppStatus.Detecting => StatusMessageCategory.Detecting,
            AppStatus.Recording => StatusMessageCategory.Recording,
            _ => StatusMessageCategory.Idle
        };
    }

    private bool _hasCheckedUpdates;

    public void OnWindowLoaded()
    {
        if (!_hasCheckedUpdates)
        {
            _hasCheckedUpdates = true;
            if (_settings.AutoCheckUpdates)
            {
                _ = CheckForUpdatesOnStartupAsync();
            }
        }
    }

    private async Task CheckForUpdatesOnStartupAsync()
    {
        try
        {
            var updateService = _serviceProvider.GetRequiredService<IUpdateService>();
            var updateInfo = await updateService.CheckForUpdatesAsync(CancellationToken.None);
            if (updateInfo != null)
            {
                if (updateInfo.Version != _settings.SkippedVersion)
                {
                    ExecuteOnUIThread(() =>
                    {
                        var updateWindow = _serviceProvider.GetRequiredService<UpdateWindow>();
                        updateWindow.Owner = System.Windows.Application.Current.MainWindow;
                        var vm = (UpdateViewModel)updateWindow.DataContext;
                        vm.Initialize(updateInfo);
                        updateWindow.ShowDialog();
                    });
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to check for updates on startup: {ex.Message}");
        }
    }

    private void OnOrganizeProgressChanged(object? sender, OrganizeProgressEventArgs e)
    {
        ExecuteOnUIThread(() =>
        {
            IsOrganizing = e.IsOrganizing;
            OrganizeStatusText = e.StatusText;
            OrganizeProgressValue = e.ProgressValue;
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _sessionCoordinator.RecordingRequested -= OnRecordingRequested;
        _sessionCoordinator.RecordingStopped -= OnRecordingStopped;
        _sessionCoordinator.StateChanged -= OnStateChanged;
        _cloudSyncService.UploadFailed -= OnUploadFailed;
        _cloudSyncService.UploadFileFailed -= OnUploadFileFailed;
        _cloudSyncService.UploadCompleted -= OnUploadCompleted;
        _cloudSyncService.UploadEnqueued -= OnUploadEnqueued;
        _cloudSyncService.OrganizeProgressChanged -= OnOrganizeProgressChanged;

        if (_notebookLmSyncService != null)
        {
            _notebookLmSyncService.UploadFailed -= OnNotebookLmUploadFailed;
            _notebookLmSyncService.UploadFileFailed -= OnNotebookLmUploadFileFailed;
            _notebookLmSyncService.UploadCompleted -= OnNotebookLmUploadCompleted;
            _notebookLmSyncService.UploadEnqueued -= OnNotebookLmUploadEnqueued;
        }

        _recorder.MicrophoneWarning -= OnMicrophoneWarning;
        _recorder.MicrophoneRestored -= OnMicrophoneRestored;

        if (_audioDeviceService != null)
        {
            _audioDeviceService.DevicesChanged -= OnAudioDevicesChanged;
            _audioDeviceService.DefaultDeviceChanged -= OnAudioDevicesChanged;
        }

        lock (_deviceRefreshLock)
        {
            _deviceRefreshDebounce?.Dispose();
            _deviceRefreshDebounce = null;
        }
    }
}
