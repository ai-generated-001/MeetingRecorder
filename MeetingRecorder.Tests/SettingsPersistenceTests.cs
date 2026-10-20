using System;
using System.IO;
using System.Text.Json;
using FluentAssertions;
using MeetingRecorder.Models;
using Xunit;

namespace MeetingRecorder.Tests;

public class SettingsPersistenceTests
{
    [Fact]
    public void AppSettings_CanBeSerializedAndDeserialized()
    {
        var settings = new AppSettings
        {
            GoogleDriveEnabled = true,
            GoogleClientId = "TestClientId",
            GoogleClientSecret = "TestClientSecret",
            GoogleDriveFolderPath = "Resolved/Work/Meetings",
            UiLanguage = "zh-CN",
            MicrophoneDeviceId = "{0.0.1.00000000}.{test-device-id}",
            OutputFormat = OutputFormat.Wav,
            DebounceSeconds = 12,
            StartWithWindows = true
        };

        var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
        json.Should().Contain("TestClientId");
        json.Should().Contain("Resolved/Work/Meetings");
        json.Should().Contain("StartWithWindows");
        json.Should().Contain("{0.0.1.00000000}.{test-device-id}");

        var deserialized = JsonSerializer.Deserialize<AppSettings>(json);
        deserialized.Should().NotBeNull();
        deserialized!.GoogleDriveEnabled.Should().BeTrue();
        deserialized.GoogleClientId.Should().Be("TestClientId");
        deserialized.GoogleClientSecret.Should().Be("TestClientSecret");
        deserialized.GoogleDriveFolderPath.Should().Be("Resolved/Work/Meetings");
        deserialized.UiLanguage.Should().Be("zh-CN");
        deserialized.MicrophoneDeviceId.Should().Be("{0.0.1.00000000}.{test-device-id}");
        deserialized.OutputFormat.Should().Be(OutputFormat.Wav);
        deserialized.DebounceSeconds.Should().Be(12);
        deserialized.StartWithWindows.Should().BeTrue();
        deserialized.RememberMicrophoneDevice.Should().BeTrue();
    }

    [Fact]
    public void SaveSettings_WhenRememberMicrophoneDeviceIsFalse_PersistsEmptyMicrophoneDeviceId()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        try
        {
            App.SettingsFilePath = tempFile;
            var settings = new AppSettings
            {
                RememberMicrophoneDevice = false,
                MicrophoneDeviceId = "device-test-id"
            };

            App.SaveSettings(settings);

            var json = File.ReadAllText(tempFile);
            var reloaded = JsonSerializer.Deserialize<AppSettings>(json);
            reloaded.Should().NotBeNull();
            reloaded!.RememberMicrophoneDevice.Should().BeFalse();
            reloaded.MicrophoneDeviceId.Should().BeEmpty();
            // In-memory settings object preserves its value
            settings.MicrophoneDeviceId.Should().Be("device-test-id");
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                try { File.Delete(tempFile); } catch { }
            }
        }
    }

    [Fact]
    public void SaveSettings_WhenRememberMicrophoneDeviceIsTrue_PersistsMicrophoneDeviceId()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        try
        {
            App.SettingsFilePath = tempFile;
            var settings = new AppSettings
            {
                RememberMicrophoneDevice = true,
                MicrophoneDeviceId = "device-test-id"
            };

            App.SaveSettings(settings);

            var json = File.ReadAllText(tempFile);
            var reloaded = JsonSerializer.Deserialize<AppSettings>(json);
            reloaded.Should().NotBeNull();
            reloaded!.RememberMicrophoneDevice.Should().BeTrue();
            reloaded.MicrophoneDeviceId.Should().Be("device-test-id");
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                try { File.Delete(tempFile); } catch { }
            }
        }
    }
}
