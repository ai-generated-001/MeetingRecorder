using System;
using System.Collections.Generic;
using System.Diagnostics;
using MeetingRecorder.Models;
using NAudio.CoreAudioApi;

namespace MeetingRecorder.Services;

public class AudioDeviceService : IAudioDeviceService
{
    private readonly MMDeviceEnumerator _enumerator;
    private readonly MMDeviceNotificationClient? _notificationClient;
    private readonly DefaultCaptureRoleTracker _roleTracker = new();
    private bool _isDisposed;

    public event EventHandler? DevicesChanged;
    public event EventHandler? DefaultDeviceChanged;

    public AudioDeviceService()
    {
        _enumerator = new MMDeviceEnumerator();
        try
        {
            _notificationClient = _enumerator.CreateNotificationClient(useSynchronizationContext: false);
            _notificationClient.DefaultDeviceChanged += OnNotificationDefaultDeviceChanged;
            _notificationClient.DeviceStateChanged += OnNotificationDeviceStateChanged;
            _notificationClient.DeviceAdded += OnNotificationDeviceAdded;
            _notificationClient.DeviceRemoved += OnNotificationDeviceRemoved;
            _notificationClient.PropertyValueChanged += OnNotificationPropertyValueChanged;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AudioDeviceService] Failed to register notification callback: {ex.Message}");
        }
    }

    public string GetDefaultMicrophoneName()
    {
        try
        {
            using var device = GetDefaultDeviceInternal();
            return device?.FriendlyName ?? "";
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AudioDeviceService] Error querying default mic name: {ex.Message}");
            return "";
        }
    }

    public string? GetDefaultMicrophoneId()
    {
        try
        {
            using var device = GetDefaultDeviceInternal();
            return device?.ID;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AudioDeviceService] Error querying default mic ID: {ex.Message}");
            return null;
        }
    }

    public IReadOnlyList<AudioDeviceItem> GetAvailableMicrophones()
    {
        var defaultName = GetDefaultMicrophoneName();
        string defaultLabel = !string.IsNullOrWhiteSpace(defaultName)
            ? string.Format(Resources.MicrophoneDefaultWithDevice, defaultName)
            : Resources.MicrophoneDefault;

        var list = new List<AudioDeviceItem>
        {
            new AudioDeviceItem(defaultLabel, "")
        };

        try
        {
            var endpoints = _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            foreach (var device in endpoints)
            {
                using (device)
                {
                    list.Add(new AudioDeviceItem(device.FriendlyName, device.ID));
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AudioDeviceService] Failed to enumerate capture devices: {ex.Message}");
        }

        return list;
    }

    internal Role[] GetDefaultRoleOrder() => _roleTracker.GetRoleOrder();

    private MMDevice? GetDefaultDeviceInternal()
    {
        foreach (var role in _roleTracker.GetRoleOrder())
        {
            try
            {
                var device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, role);
                if (device != null)
                {
                    if (device.State == DeviceState.Active)
                    {
                        return device;
                    }
                    device.Dispose();
                }
            }
            catch
            {
                // Try next role
            }
        }

        return null;
    }

    private void OnNotificationDefaultDeviceChanged(object? sender, DefaultDeviceChangedEventArgs e) =>
        OnDefaultDeviceChanged(e.Flow, e.Role, e.DeviceId ?? "");

    private void OnNotificationDeviceStateChanged(object? sender, DeviceStateChangedEventArgs e) =>
        OnDeviceStateChanged(e.DeviceId ?? "", e.NewState);

    private void OnNotificationDeviceAdded(object? sender, DeviceNotificationEventArgs e) =>
        OnDeviceAdded(e.DeviceId ?? "");

    private void OnNotificationDeviceRemoved(object? sender, DeviceNotificationEventArgs e) =>
        OnDeviceRemoved(e.DeviceId ?? "");

    private void OnNotificationPropertyValueChanged(object? sender, DevicePropertyChangedEventArgs e) =>
        OnPropertyValueChanged(e.DeviceId ?? "", e.PropertyKey);

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Capture && (role == Role.Communications || role == Role.Console || role == Role.Multimedia))
        {
            _roleTracker.RecordDefaultDeviceChange(role, Environment.TickCount64);
            DefaultDeviceChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState)
    {
        DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void OnDeviceAdded(string pwstrDeviceId)
    {
        DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void OnDeviceRemoved(string pwstrDeviceId)
    {
        DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
    {
        // Only refresh if the friendly name changed (PKEY_Device_FriendlyName: {a45c254e-df1c-4efd-8020-67d146a850e0}, 14)
        // Ignore volume/mute/session property changes
        if (key.formatId == new Guid("a45c254e-df1c-4efd-8020-67d146a850e0") && key.propertyId == 14)
        {
            DevicesChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        if (!_isDisposed)
        {
            try
            {
                if (_notificationClient != null)
                {
                    _notificationClient.DefaultDeviceChanged -= OnNotificationDefaultDeviceChanged;
                    _notificationClient.DeviceStateChanged -= OnNotificationDeviceStateChanged;
                    _notificationClient.DeviceAdded -= OnNotificationDeviceAdded;
                    _notificationClient.DeviceRemoved -= OnNotificationDeviceRemoved;
                    _notificationClient.PropertyValueChanged -= OnNotificationPropertyValueChanged;
                    _notificationClient.Dispose();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[AudioDeviceService] Failed to unregister notification callback: {ex.Message}");
            }
            _enumerator.Dispose();
            _isDisposed = true;
        }
    }
}

internal sealed class DefaultCaptureRoleTracker
{
    private readonly object _lock = new();
    private Role _preferredRole = Role.Console;
    private long _lastConsoleChangeTicks;

    public void RecordDefaultDeviceChange(Role role, long timestampMs)
    {
        lock (_lock)
        {
            if (role == Role.Console || role == Role.Multimedia)
            {
                _preferredRole = Role.Console;
                _lastConsoleChangeTicks = timestampMs;
            }
            else if (role == Role.Communications)
            {
                // If Windows did not just change Console/Multimedia together (e.g. a Bluetooth HFP headset
                // was auto-assigned only as the Communications default), follow the Communications role.
                if (_lastConsoleChangeTicks == 0 || timestampMs - _lastConsoleChangeTicks > 500)
                {
                    _preferredRole = Role.Communications;
                }
            }
        }
    }

    public Role[] GetRoleOrder()
    {
        Role primaryRole;
        lock (_lock)
        {
            primaryRole = _preferredRole;
        }

        return primaryRole == Role.Communications
            ? new[] { Role.Communications, Role.Console, Role.Multimedia }
            : new[] { Role.Console, Role.Multimedia, Role.Communications };
    }
}
