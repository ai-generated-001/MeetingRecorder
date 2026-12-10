using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MeetingRecorder.Models;
using MeetingRecorder.Services;
using MeetingRecorder.ViewModels;
using Moq;
using Xunit;

namespace MeetingRecorder.Tests;

[Collection("Sequential")]
public class SettingsViewModelTests : IDisposable
{
    private readonly AppSettings _settings;
    private readonly Mock<ICloudSyncService> _cloudSyncMock;
    private readonly Mock<IServiceProvider> _serviceProviderMock;
    private readonly Mock<IUpdateService> _updateServiceMock;
    private readonly Mock<ITranscriptionService> _transcriptionServiceMock;
    private readonly Mock<IInsightService> _insightServiceMock;
    private readonly Mock<IDashScopePhraseService> _phraseServiceMock;
    private readonly Mock<IGoogleAuthService> _googleAuthMock;
    private readonly string _tempSettingsPath;
    private readonly string _tempTokenPath;

    public SettingsViewModelTests()
    {
        _tempSettingsPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        App.SettingsFilePath = _tempSettingsPath;
        _tempTokenPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + "_token");
        App.TokenFolderPath = _tempTokenPath;

        _settings = new AppSettings
        {
            OutputDirectory = "Initial/Directory",
            UiLanguage = "zh-CN",
            GoogleDriveEnabled = true,
            GoogleClientId = "ClientId",
            GoogleClientSecret = "ClientSecret",
            GoogleDriveFolderPath = "DriveFolder",
            GoogleDriveFolderId = "FolderId",
            StartWithWindows = true,
            MinFileSizeMb = 2.5,
            AutoCheckUpdates = true,
            Theme = "Dark",
            TranscriptionEnabled = true,
            DashScopeApiKey = "sk-test-key",
            DashScopeBaseUrl = "https://dashscope.aliyuncs.com",
            TranscriptionLanguage = "zh",
            ShowTranscriptionOverlay = false,
            VocabularyId = "voc-12345",
            Hotwords = "张伟:5, Alex:5",
            InsightsEnabled = true,
            MentionNames = new List<string> { "Alex", "张伟" },
            InsightContextSeconds = 45,
            QwenModel = "qwen-turbo"
        };
        _cloudSyncMock = new Mock<ICloudSyncService>();
        _serviceProviderMock = new Mock<IServiceProvider>();
        _updateServiceMock = new Mock<IUpdateService>();
        _transcriptionServiceMock = new Mock<ITranscriptionService>();
        _insightServiceMock = new Mock<IInsightService>();
        _phraseServiceMock = new Mock<IDashScopePhraseService>();
        _googleAuthMock = new Mock<IGoogleAuthService>();
        _googleAuthMock.Setup(x => x.GetAccountStatusStringAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Resources.GoogleDriveNotSignedIn);
    }

    private SettingsViewModel CreateViewModel()
    {
        return new SettingsViewModel(
            _settings,
            _cloudSyncMock.Object,
            _serviceProviderMock.Object,
            _updateServiceMock.Object,
            _transcriptionServiceMock.Object,
            _insightServiceMock.Object,
            _phraseServiceMock.Object,
            googleAuthService: _googleAuthMock.Object);
    }

    public void Dispose()
    {
        try
        {
            if (File.Exists(_tempSettingsPath))
            {
                File.Delete(_tempSettingsPath);
            }
            if (Directory.Exists(_tempTokenPath))
            {
                Directory.Delete(_tempTokenPath, true);
            }
        }
        catch { /* best effort */ }
    }

    [Fact]
    public void Constructor_ShouldInitializePropertiesFromSettings()
    {
        // Act
        var vm = CreateViewModel();

        // Assert
        vm.OutputDirectory.Should().Be("Initial/Directory");
        vm.UiLanguage.Should().Be("zh-CN");
        vm.GoogleDriveEnabled.Should().BeTrue();
        vm.GoogleClientId.Should().Be("ClientId");
        vm.GoogleClientSecret.Should().Be("ClientSecret");
        vm.GoogleDriveFolderPath.Should().Be("DriveFolder");
        vm.StartWithWindows.Should().BeTrue();
        vm.MinFileSizeMb.Should().Be(2.5);
        vm.TranscriptionEnabled.Should().BeTrue();
        vm.DashScopeApiKey.Should().Be("sk-test-key");
        vm.DashScopeBaseUrl.Should().Be("https://dashscope.aliyuncs.com");
        vm.VocabularyId.Should().Be("voc-12345");
        vm.HotwordsText.Should().Be("张伟:5, Alex:5");
        vm.InsightsEnabled.Should().BeTrue();
        vm.MentionNamesText.Should().Be("Alex, 张伟");
        vm.InsightContextSeconds.Should().Be(45);
        vm.QwenModel.Should().Be("qwen-turbo");
        vm.RememberMicrophoneDevice.Should().BeTrue();
    }

    [Fact]
    public void SaveCommand_ShouldUpdateSettingsAndRaiseRequestClose()
    {
        // Arrange
        var vm = CreateViewModel();
        vm.OutputDirectory = "New/Directory";
        vm.UiLanguage = "en-US";
        vm.GoogleDriveEnabled = false;
        vm.StartWithWindows = false;
        vm.MinFileSizeMb = 5.0;
        vm.SelectedMicrophoneDeviceId = "custom-mic-id";
        vm.RememberMicrophoneDevice = true;
        vm.DashScopeApiKey = "sk-new-key";
        vm.MentionNamesText = "Alice, Bob, 王五";
        vm.InsightContextSeconds = 60;
        vm.QwenModel = "qwen-max";

        bool? requestCloseResult = null;
        vm.RequestClose += (sender, result) => requestCloseResult = result;

        // Act
        vm.SaveCommand.Execute(null);

        // Assert
        _settings.OutputDirectory.Should().Be("New/Directory");
        _settings.UiLanguage.Should().Be("en-US");
        _settings.GoogleDriveEnabled.Should().BeFalse();
        _settings.StartWithWindows.Should().BeFalse();
        _settings.MinFileSizeMb.Should().Be(5.0);
        _settings.RememberMicrophoneDevice.Should().BeTrue();
        _settings.MicrophoneDeviceId.Should().Be("custom-mic-id");
        _settings.DashScopeApiKey.Should().Be("sk-new-key");
        _settings.MentionNames.Should().ContainInOrder("Alice", "Bob", "王五");
        _settings.InsightContextSeconds.Should().Be(60);
        _settings.QwenModel.Should().Be("qwen-max");
        requestCloseResult.Should().BeTrue();
    }

    [Fact]
    public void SaveCommand_WhenRememberMicrophoneDeviceIsFalse_ResetsMicrophoneDeviceId()
    {
        var vm = CreateViewModel();
        vm.SelectedMicrophoneDeviceId = "custom-mic-id";
        vm.RememberMicrophoneDevice = false;

        vm.SaveCommand.Execute(null);

        _settings.RememberMicrophoneDevice.Should().BeFalse();
        _settings.MicrophoneDeviceId.Should().BeEmpty();
    }

    [Fact]
    public void ChangingRememberMicrophoneDevice_UpdatesSettingsImmediately()
    {
        var vm = CreateViewModel();
        vm.SelectedMicrophoneDeviceId = "test-mic-id";

        vm.RememberMicrophoneDevice = false;
        _settings.RememberMicrophoneDevice.Should().BeFalse();
        _settings.MicrophoneDeviceId.Should().BeEmpty();

        vm.RememberMicrophoneDevice = true;
        _settings.RememberMicrophoneDevice.Should().BeTrue();
        _settings.MicrophoneDeviceId.Should().Be("test-mic-id");
    }

    [Fact]
    public void SaveCommand_WithCredentialsChanged_ShouldResetPersistedFolderId()
    {
        // Arrange
        var vm = CreateViewModel();
        vm.GoogleDriveFolderPath = "ChangedFolder"; // Triggers credential change detection

        bool? requestCloseResult = null;
        vm.RequestClose += (sender, result) => requestCloseResult = result;

        // Act
        vm.SaveCommand.Execute(null);

        // Assert
        _settings.GoogleDriveFolderId.Should().BeEmpty();
        requestCloseResult.Should().BeTrue();
    }

    [Fact]
    public async Task LoadStatus_WhenSignedInWithNotebookScope_EnablesNotebookLmToggle()
    {
        _googleAuthMock.Setup(x => x.GetAccountStatusStringAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("Signed in as user@gmail.com");
        _googleAuthMock.Setup(x => x.IsSignedInAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _googleAuthMock.Setup(x => x.HasNotebookScopeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var vm = CreateViewModel();
        await Task.Delay(50);

        vm.IsGoogleSignedIn.Should().BeTrue();
        vm.HasNotebookScope.Should().BeTrue();
        vm.NeedsNotebookReauth.Should().BeFalse();
        vm.CanEnableNotebookLm.Should().BeTrue();
    }

    [Fact]
    public async Task LoadStatus_WhenSignedInWithoutNotebookScope_PromptsReauthAndDisablesNotebookLm()
    {
        _settings.NotebookLmEnabled = true;
        _googleAuthMock.Setup(x => x.GetAccountStatusStringAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("Signed in as user@gmail.com");
        _googleAuthMock.Setup(x => x.IsSignedInAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _googleAuthMock.Setup(x => x.HasNotebookScopeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var vm = CreateViewModel();
        await Task.Delay(50);

        vm.IsGoogleSignedIn.Should().BeTrue();
        vm.HasNotebookScope.Should().BeFalse();
        vm.NeedsNotebookReauth.Should().BeTrue();
        vm.CanEnableNotebookLm.Should().BeFalse();
        vm.NotebookLmEnabled.Should().BeFalse();
    }

    [Fact]
    public void Cleanup_CancelsPendingGoogleLogin()
    {
        var vm = CreateViewModel();

        vm.Cleanup();

        _googleAuthMock.Verify(x => x.CancelLogin(), Times.Once);
    }

    [Fact]
    public void LoginCommand_AllowsReClickingWhilePreviousAttemptIsPending()
    {
        var firstAttemptTcs = new TaskCompletionSource<string>();
        var secondAttemptTcs = new TaskCompletionSource<string>();
        int callCount = 0;

        _googleAuthMock
            .Setup(x => x.LoginAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                callCount++;
                if (callCount == 1) return firstAttemptTcs.Task;
                firstAttemptTcs.TrySetCanceled();
                return secondAttemptTcs.Task;
            });

        var vm = CreateViewModel();

        vm.LoginCommand.Execute(null);
        vm.IsUiEnabled.Should().BeTrue();
        vm.LoginCommand.CanExecute(null).Should().BeTrue();

        vm.LoginCommand.Execute(null);
        callCount.Should().Be(2);

        secondAttemptTcs.TrySetCanceled();
    }
}
