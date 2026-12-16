using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using FluentAssertions;
using MeetingRecorder.Models;
using MeetingRecorder.Services;
using MeetingRecorder.ViewModels;
using Moq;
using Xunit;

namespace MeetingRecorder.Tests;

[Collection("Sequential")]
public class MainViewModelTests
{
    private readonly AppSettings _settings;
    private readonly Mock<IAudioRecorder> _recorderMock;
    private readonly Mock<IAudioSessionMonitor> _monitorMock;
    private readonly SessionCoordinator _sessionCoordinator;
    private readonly Mock<IFileIOService> _fileIOServiceMock;
    private readonly Mock<IDateTimeProvider> _dateTimeProviderMock;
    private readonly Mock<ICloudSyncService> _cloudSyncMock;
    private readonly Mock<INotebookLmSyncService> _notebookLmSyncMock;
    private readonly Mock<IServiceProvider> _serviceProviderMock;

    public MainViewModelTests()
    {
        var culture = new System.Globalization.CultureInfo("en-US");
        global::MeetingRecorder.Resources.Culture = culture;
        System.Threading.Thread.CurrentThread.CurrentUICulture = culture;
        System.Threading.Thread.CurrentThread.CurrentCulture = culture;

        _settings = new AppSettings();
        _recorderMock = new Mock<IAudioRecorder>();
        _monitorMock = new Mock<IAudioSessionMonitor>();
        _fileIOServiceMock = new Mock<IFileIOService>();
        _dateTimeProviderMock = new Mock<IDateTimeProvider>();
        _cloudSyncMock = new Mock<ICloudSyncService>();
        _notebookLmSyncMock = new Mock<INotebookLmSyncService>();
        _serviceProviderMock = new Mock<IServiceProvider>();

        // Set up coordinator dependencies
        _sessionCoordinator = new SessionCoordinator(
            _monitorMock.Object,
            _dateTimeProviderMock.Object,
            TimeSpan.FromSeconds(5),
            _settings,
            _fileIOServiceMock.Object,
            _cloudSyncMock.Object);
    }

    private MainViewModel CreateMainViewModel()
    {
        return new MainViewModel(
            _settings,
            _recorderMock.Object,
            _sessionCoordinator,
            _fileIOServiceMock.Object,
            _dateTimeProviderMock.Object,
            _cloudSyncMock.Object,
            _serviceProviderMock.Object,
            notebookLmSyncService: _notebookLmSyncMock.Object);
    }

    [Fact]
    public void Constructor_ExposesUploadToCloudText()
    {
        // Act
        using var vm = CreateMainViewModel();

        // Assert
        vm.UploadToCloudText.Should().Be(Resources.UploadToCloud);
        vm.NotebookLmUploadLabel.Should().Be("Gemini Notebook");
        Resources.NotebookLmSection.Should().Be("Gemini Notebook");
    }

    [Fact]
    public void DriveUploadCompleted_EventRaised_UpdatesDriveStatusWithoutOverridingSessionStatus()
    {
        // Arrange
        using var vm = CreateMainViewModel();

        string filePath = @"C:\recordings\test_recording.mp3";
        string expectedStatus = string.Format(Resources.UploadSucceeded, "test_recording.mp3");

        if (Application.Current == null)
        {
            try { new Application(); } catch { }
        }

        // Raise the event
        _cloudSyncMock.Raise(s => s.UploadCompleted += null, _cloudSyncMock.Object, filePath);

        // Assert
        if (Application.Current != null)
        {
            vm.DriveUploadStatusText.Should().Be(expectedStatus);
            vm.DriveUploadStatusCategory.Should().Be(StatusMessageCategory.UploadSuccess);
            vm.StatusText.Should().Be(Resources.StatusDetecting);
            vm.StatusCategory.Should().Be(StatusMessageCategory.Detecting);
        }
    }

    [Fact]
    public void DriveUploadFailed_EventRaised_UpdatesDriveStatusWithoutOverridingSessionStatus()
    {
        // Arrange
        using var vm = CreateMainViewModel();

        string errorMsg = "Network timeout";
        string expectedStatus = string.Format(Resources.UploadFailed, errorMsg);

        if (Application.Current == null)
        {
            try { new Application(); } catch { }
        }

        // Act
        _cloudSyncMock.Raise(s => s.UploadFailed += null, _cloudSyncMock.Object, errorMsg);

        // Assert
        if (Application.Current != null)
        {
            vm.DriveUploadStatusText.Should().Be(expectedStatus);
            vm.DriveUploadStatusCategory.Should().Be(StatusMessageCategory.UploadError);
            vm.StatusText.Should().Be(Resources.StatusDetecting);
        }
    }

    [Fact]
    public void NotebookLmUploadEvents_UpdateNotebookLmStatusIndependently()
    {
        // Arrange
        using var vm = CreateMainViewModel();

        string filePath = @"C:\recordings\standup.mp3";
        string expectedSuccess = string.Format(Resources.UploadSucceeded, "standup.mp3");
        string expectedFailure = string.Format(Resources.UploadFailed, "400 BadRequest");

        if (Application.Current == null)
        {
            try { new Application(); } catch { }
        }

        // Act & Assert: completed
        _notebookLmSyncMock.Raise(s => s.UploadCompleted += null, _notebookLmSyncMock.Object, filePath);
        if (Application.Current != null)
        {
            vm.NotebookLmUploadStatusText.Should().Be(expectedSuccess);
            vm.NotebookLmUploadStatusCategory.Should().Be(StatusMessageCategory.UploadSuccess);
            vm.DriveUploadStatusText.Should().Be(Resources.UploadStatusDisabled);
        }

        // Act & Assert: failed
        _notebookLmSyncMock.Raise(s => s.UploadFailed += null, _notebookLmSyncMock.Object, "400 BadRequest");
        if (Application.Current != null)
        {
            vm.NotebookLmUploadStatusText.Should().Be(expectedFailure);
            vm.NotebookLmUploadStatusCategory.Should().Be(StatusMessageCategory.UploadError);
        }
    }

    [Fact]
    public void UploadStatuses_WhenDisabled_ShowDisabledInsteadOfReady()
    {
        // Arrange
        _settings.GoogleDriveEnabled = false;
        _settings.NotebookLmEnabled = false;

        // Act
        using var vm = CreateMainViewModel();

        // Assert
        vm.DriveUploadStatusText.Should().Be(Resources.UploadStatusDisabled);
        vm.DriveUploadStatusCategory.Should().Be(StatusMessageCategory.Idle);
        vm.NotebookLmUploadStatusText.Should().Be(Resources.UploadStatusDisabled);
        vm.NotebookLmUploadStatusCategory.Should().Be(StatusMessageCategory.Idle);
    }

    [Fact]
    public void UploadStatuses_WhenEnabled_ShowReady()
    {
        // Arrange
        _settings.GoogleDriveEnabled = true;
        _settings.NotebookLmEnabled = true;

        // Act
        using var vm = CreateMainViewModel();

        // Assert
        vm.DriveUploadStatusText.Should().Be(Resources.UploadStatusIdle);
        vm.DriveUploadStatusCategory.Should().Be(StatusMessageCategory.Idle);
        vm.NotebookLmUploadStatusText.Should().Be(Resources.UploadStatusIdle);
        vm.NotebookLmUploadStatusCategory.Should().Be(StatusMessageCategory.Idle);
    }

    [Fact]
    public void UpdateLanguage_UpdatesUploadStatusesBasedOnEnabledFlags()
    {
        // Arrange
        _settings.GoogleDriveEnabled = false;
        _settings.NotebookLmEnabled = false;
        using var vm = CreateMainViewModel();

        vm.DriveUploadStatusText.Should().Be(Resources.UploadStatusDisabled);
        vm.NotebookLmUploadStatusText.Should().Be(Resources.UploadStatusDisabled);

        // Act: enable both and refresh
        _settings.GoogleDriveEnabled = true;
        _settings.NotebookLmEnabled = true;
        vm.UpdateLanguage();

        // Assert
        vm.DriveUploadStatusText.Should().Be(Resources.UploadStatusIdle);
        vm.NotebookLmUploadStatusText.Should().Be(Resources.UploadStatusIdle);

        // Act: disable Drive again
        _settings.GoogleDriveEnabled = false;
        vm.UpdateLanguage();

        // Assert
        vm.DriveUploadStatusText.Should().Be(Resources.UploadStatusDisabled);
        vm.NotebookLmUploadStatusText.Should().Be(Resources.UploadStatusIdle);
    }

    [Fact]
    public void EnqueueManualUpload_WhenNotebookLmEnabled_EnqueuesDriveAndNotebookLm()
    {
        // Arrange
        _settings.NotebookLmEnabled = true;
        using var vm = CreateMainViewModel();
        string filePath = @"C:\recordings\meeting.mp3";

        // Act
        vm.EnqueueManualUpload(filePath);

        // Assert
        _cloudSyncMock.Verify(s => s.EnqueueUpload(filePath), Times.Once);
        _notebookLmSyncMock.Verify(s => s.EnqueueUpload(filePath), Times.Once);
        vm.DriveUploadStatusCategory.Should().Be(StatusMessageCategory.Uploading);
        vm.NotebookLmUploadStatusCategory.Should().Be(StatusMessageCategory.Uploading);
    }

    [Fact]
    public void EnqueueManualUpload_WhenNotebookLmDisabled_EnqueuesDriveOnly()
    {
        // Arrange
        _settings.NotebookLmEnabled = false;
        using var vm = CreateMainViewModel();
        string filePath = @"C:\recordings\meeting.mp3";

        // Act
        vm.EnqueueManualUpload(filePath);

        // Assert
        _cloudSyncMock.Verify(s => s.EnqueueUpload(filePath), Times.Once);
        _notebookLmSyncMock.Verify(s => s.EnqueueUpload(It.IsAny<string>()), Times.Never);
        vm.DriveUploadStatusCategory.Should().Be(StatusMessageCategory.Uploading);
        vm.NotebookLmUploadStatusCategory.Should().Be(StatusMessageCategory.Idle);
    }

    [Fact]
    public void StopRecordingCommand_CanExecute_UpdatesCorrectlyOnStateChanged()
    {
        // Arrange
        _monitorMock.SetupGet(m => m.IsMonitoring).Returns(true);

        using var vm = CreateMainViewModel();

        // Act & Assert 1: Initially we are idle/detecting, so can't stop recording
        vm.StopRecordingCommand.CanExecute(null).Should().BeFalse();

        // Start monitoring, then simulate a meeting started
        _sessionCoordinator.Start();
        _monitorMock.Raise(m => m.MeetingStarted += null, new MeetingDetectedEventArgs("zoom", "Sprint Review"));

        // Status should be Recording, StopRecordingCommand should be executable
        vm.Status.Should().Be(AppStatus.Recording);
        vm.StopRecordingCommand.CanExecute(null).Should().BeTrue();

        // Simulate meeting ended
        _monitorMock.Raise(m => m.MeetingEnded += null, EventArgs.Empty);

        // Status should be Detecting, StopRecordingCommand should be non-executable
        vm.Status.Should().Be(AppStatus.Detecting);
        vm.StopRecordingCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public void UploadCompleted_EventRaisedWhileRecording_DoesNotOverrideRecordingStatus()
    {
        // Arrange
        _monitorMock.SetupGet(m => m.IsMonitoring).Returns(true);

        using var vm = CreateMainViewModel();

        // Start monitoring, then simulate a meeting started so status becomes Recording
        _sessionCoordinator.Start();
        _monitorMock.Raise(m => m.MeetingStarted += null, new MeetingDetectedEventArgs("zoom", "Sprint Review"));

        vm.Status.Should().Be(AppStatus.Recording);
        vm.StatusText.Should().Be(Resources.Recording);

        string filePath = @"C:\recordings\test_recording.mp3";

        if (Application.Current == null)
        {
            try { new Application(); } catch { }
        }

        // Act
        _cloudSyncMock.Raise(s => s.UploadCompleted += null, _cloudSyncMock.Object, filePath);

        // Assert
        if (Application.Current != null)
        {
            vm.Status.Should().Be(AppStatus.Recording);
            vm.StatusText.Should().Be(Resources.Recording);
            vm.StatusCategory.Should().Be(StatusMessageCategory.Recording);
        }
    }

    [Fact]
    public void ToggleMonitoringCommand_TogglesStateCorrectly()
    {
        // Arrange
        using var vm = CreateMainViewModel();

        _sessionCoordinator.Stop();

        // Initially we are Idle, so ToggleMonitoring should start monitoring
        vm.Status.Should().Be(AppStatus.Idle);
        vm.ToggleMonitoringText.Should().Be(Resources.StartMonitoring);

        // Act & Assert 1: Toggle to Start
        vm.ToggleMonitoringCommand.Execute(null);
        vm.Status.Should().Be(AppStatus.Detecting); // Coordinator starts in Detecting
        vm.ToggleMonitoringText.Should().Be(Resources.StopMonitoring);

        // Act & Assert 2: Toggle to Stop
        vm.ToggleMonitoringCommand.Execute(null);
        vm.Status.Should().Be(AppStatus.Idle);
        vm.ToggleMonitoringText.Should().Be(Resources.StartMonitoring);
    }

    [Fact]
    public void MicrophoneWarning_DuringRecording_UpdatesStatusTextWithWarning()
    {
        // Arrange
        _monitorMock.SetupGet(m => m.IsMonitoring).Returns(true);
        using var vm = CreateMainViewModel();
        _sessionCoordinator.Start();

        _monitorMock.Raise(m => m.MeetingStarted += null, new MeetingDetectedEventArgs("zoom", "Sprint Review"));
        vm.Status.Should().Be(AppStatus.Recording);
        vm.StatusText.Should().Be(Resources.Recording);

        // Act: Raise MicrophoneWarning
        _recorderMock.Raise(r => r.MicrophoneWarning += null, _recorderMock.Object, Resources.MicrophoneSilentWarning);

        // Assert
        vm.StatusText.Should().Contain(Resources.Recording);
        vm.StatusText.Should().Contain("⚠️");

        // Act: Raise MicrophoneRestored
        _recorderMock.Raise(r => r.MicrophoneRestored += null, EventArgs.Empty);

        // Assert
        vm.StatusText.Should().Be(Resources.Recording);
    }

    [Fact]
    public void DriveUploadFileFailed_EnablesRetryAndReEnqueuesFailedFilesInOrder()
    {
        // Arrange
        using var vm = CreateMainViewModel();
        string file1 = @"C:\recordings\meeting1.mp3";
        string file2 = @"C:\recordings\meeting2.mp3";

        vm.CanRetryDriveUpload.Should().BeFalse();

        _cloudSyncMock.Raise(s => s.UploadEnqueued += null, _cloudSyncMock.Object, file1);
        _cloudSyncMock.Raise(s => s.UploadEnqueued += null, _cloudSyncMock.Object, file2);
        _cloudSyncMock.Raise(s => s.UploadFileFailed += null, _cloudSyncMock.Object, new UploadFailedEventArgs(file1, "Timeout"));
        _cloudSyncMock.Raise(s => s.UploadFileFailed += null, _cloudSyncMock.Object, new UploadFailedEventArgs(file2, "503"));

        vm.CanRetryDriveUpload.Should().BeTrue();
        vm.RetryDriveUploadCommand.CanExecute(null).Should().BeTrue();

        var enqueuedOrder = new List<string>();
        _cloudSyncMock.Setup(s => s.EnqueueUpload(It.IsAny<string>()))
            .Callback<string>(p => enqueuedOrder.Add(p));

        // Act
        vm.RetryDriveUploadCommand.Execute(null);

        // Assert
        enqueuedOrder.Should().Equal(file1, file2);
        vm.CanRetryDriveUpload.Should().BeFalse();
        vm.DriveUploadStatusCategory.Should().Be(StatusMessageCategory.Uploading);
    }

    [Fact]
    public void NotebookLmUploadFileFailed_EnablesRetryAndReEnqueuesFailedFile()
    {
        // Arrange
        using var vm = CreateMainViewModel();
        string filePath = @"C:\recordings\standup.mp3";

        vm.CanRetryNotebookLmUpload.Should().BeFalse();

        _notebookLmSyncMock.Raise(s => s.UploadEnqueued += null, _notebookLmSyncMock.Object, filePath);
        _notebookLmSyncMock.Raise(s => s.UploadFileFailed += null, _notebookLmSyncMock.Object, new UploadFailedEventArgs(filePath, "400 BadRequest"));

        vm.CanRetryNotebookLmUpload.Should().BeTrue();
        vm.CanRetryDriveUpload.Should().BeFalse();

        // Act
        vm.RetryNotebookLmUploadCommand.Execute(null);

        // Assert
        _notebookLmSyncMock.Verify(s => s.EnqueueUpload(filePath), Times.Once);
        _cloudSyncMock.Verify(s => s.EnqueueUpload(It.IsAny<string>()), Times.Never);
        vm.CanRetryNotebookLmUpload.Should().BeFalse();
        vm.NotebookLmUploadStatusCategory.Should().Be(StatusMessageCategory.Uploading);
    }

    [Fact]
    public void DriveUploadCompleted_AfterFailure_ClearsFailedFileAndHidesRetry()
    {
        // Arrange
        using var vm = CreateMainViewModel();
        string filePath = @"C:\recordings\meeting1.mp3";

        _cloudSyncMock.Raise(s => s.UploadEnqueued += null, _cloudSyncMock.Object, filePath);
        _cloudSyncMock.Raise(s => s.UploadFileFailed += null, _cloudSyncMock.Object, new UploadFailedEventArgs(filePath, "Network error"));
        vm.CanRetryDriveUpload.Should().BeTrue();

        // Act
        _cloudSyncMock.Raise(s => s.UploadCompleted += null, _cloudSyncMock.Object, filePath);

        // Assert
        vm.CanRetryDriveUpload.Should().BeFalse();
        vm.DriveUploadStatusCategory.Should().Be(StatusMessageCategory.UploadSuccess);
    }
}
