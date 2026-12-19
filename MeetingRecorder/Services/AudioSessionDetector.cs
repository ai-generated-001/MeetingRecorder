using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using MeetingRecorder.Models;

namespace MeetingRecorder.Services;

public class AudioSessionDetector : IAudioSessionMonitor
{
    private readonly AppSettings _settings;
    private readonly MMDeviceEnumerator _deviceEnumerator;
    private readonly HashSet<string> _whitelistedProcesses;
    private readonly object _sync = new();
    private bool _isMeetingActive;
    private DateTime? _lastActiveTime;
    private DateTime? _firstActiveTime;
    private CancellationTokenSource? _cts;
    private Task? _monitoringTask;
    private MeetingDetectedEventArgs? _currentMeeting;
    private MeetingDetectedEventArgs? _tentativeMeeting;
    private bool _disposed;

    public bool IsMonitoring { get; private set; }
    public event EventHandler<MeetingDetectedEventArgs>? MeetingStarted;
    public event EventHandler? MeetingEnded;

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2)]
        public IntPtr[] Reserved2;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [DllImport("ntdll.dll", SetLastError = true)]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        ref PROCESS_BASIC_INFORMATION processInformation,
        int processInformationLength,
        out int returnLength);

    private static int GetParentProcessId(IntPtr handle)
    {
        var pbi = new PROCESS_BASIC_INFORMATION();
        int status = NtQueryInformationProcess(handle, 0, ref pbi, Marshal.SizeOf(pbi), out _);
        if (status == 0)
        {
            return pbi.InheritedFromUniqueProcessId.ToInt32();
        }
        return 0;
    }

    private bool IsProcessOrAncestorWhitelisted(int processId, out string matchedName)
    {
        matchedName = "";
        int currentPid = processId;
        int depth = 0;

        while (currentPid != 0 && depth < 5)
        {
            try
            {
                using var proc = Process.GetProcessById(currentPid);
                string procName = proc.ProcessName;
                if (_whitelistedProcesses.Contains(procName))
                {
                    matchedName = procName;
                    return true;
                }

                if (procName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                currentPid = GetParentProcessId(proc.Handle);
                depth++;
            }
            catch
            {
                break;
            }
        }

        return false;
    }

    public AudioSessionDetector(AppSettings settings)
    {
        _settings = settings;
        _deviceEnumerator = new MMDeviceEnumerator();
        _whitelistedProcesses = new HashSet<string>(_settings.WhitelistedProcesses, StringComparer.OrdinalIgnoreCase);
    }

    public void StartMonitoring()
    {
        lock (_sync)
        {
            if (IsMonitoring)
            {
                return;
            }

            _cts = new CancellationTokenSource();
            _monitoringTask = Task.Run(() => MonitorLoop(_cts.Token), _cts.Token);
            IsMonitoring = true;
        }
    }

    public void StopMonitoring()
    {
        Task? monitoringTask;
        lock (_sync)
        {
            if (!IsMonitoring)
            {
                return;
            }

            _cts?.Cancel();
            monitoringTask = _monitoringTask;
        }

        try
        {
            monitoringTask?.Wait();
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is TaskCanceledException or OperationCanceledException))
        {
        }
        finally
        {
            lock (_sync)
            {
                _cts?.Dispose();
                _cts = null;
                _monitoringTask = null;
                IsMonitoring = false;
                _isMeetingActive = false;
                _lastActiveTime = null;
                _firstActiveTime = null;
                _currentMeeting = null;
                _tentativeMeeting = null;
            }
        }
    }

    private async Task MonitorLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                CheckAudioSessions();
                await Task.Delay(3000, token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error checking audio sessions: {ex.Message}");
            }
        }
    }

    public MeetingDetectedEventArgs? GetCurrentActiveMeeting()
    {
        lock (_sync)
        {
            return FindActiveMeeting();
        }
    }

    private void CheckAudioSessions()
    {
        MeetingDetectedEventArgs? meetingToStart = null;
        bool raiseMeetingEnded = false;

        lock (_sync)
        {
            var detectedMeeting = FindActiveMeeting();
            bool anyWhitelistedActive = detectedMeeting is not null;

            if (anyWhitelistedActive)
            {
                _lastActiveTime = DateTime.UtcNow;
                if (!_isMeetingActive)
                {
                    if (!_firstActiveTime.HasValue)
                    {
                        _firstActiveTime = DateTime.UtcNow;
                        _tentativeMeeting = detectedMeeting;
                    }
                    else if ((DateTime.UtcNow - _firstActiveTime.Value).TotalSeconds >= 4)
                    {
                        _isMeetingActive = true;
                        _currentMeeting = _tentativeMeeting ?? detectedMeeting;
                        meetingToStart = _currentMeeting ?? new MeetingDetectedEventArgs("Meeting", null);
                    }
                }
            }
            else
            {
                if (!_isMeetingActive && _lastActiveTime.HasValue && (DateTime.UtcNow - _lastActiveTime.Value).TotalSeconds >= 4)
                {
                    _firstActiveTime = null;
                    _tentativeMeeting = null;
                }

                if (_isMeetingActive)
                {
                    if (_lastActiveTime.HasValue && (DateTime.UtcNow - _lastActiveTime.Value).TotalSeconds >= _settings.DebounceSeconds)
                    {
                        _isMeetingActive = false;
                        _currentMeeting = null;
                        _firstActiveTime = null;
                        _tentativeMeeting = null;
                        raiseMeetingEnded = true;
                    }
                }
            }
        }

        if (meetingToStart != null)
        {
            MeetingStarted?.Invoke(this, meetingToStart);
        }
        else if (raiseMeetingEnded)
        {
            MeetingEnded?.Invoke(this, EventArgs.Empty);
        }
    }

    private MeetingDetectedEventArgs? FindActiveMeeting()
    {
        var rolesToCheck = new[] { Role.Communications, Role.Console };
        var checkedDeviceIds = new HashSet<string>();

        foreach (var role in rolesToCheck)
        {
            try
            {
                using var device = _deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, role);
                if (device == null || !checkedDeviceIds.Add(device.ID))
                {
                    continue;
                }

                var sessionManager = device.AudioSessionManager;
                if (sessionManager == null)
                {
                    continue;
                }

                var sessions = sessionManager.Sessions;
                if (sessions == null)
                {
                    continue;
                }

                for (int i = 0; i < sessions.Count; i++)
                {
                    var session = sessions[i];
                    try
                    {
                        if (session.State == AudioSessionState.AudioSessionStateActive)
                        {
                            uint processId = session.GetProcessID;
                            if (processId != 0)
                            {
                                if (IsProcessOrAncestorWhitelisted((int)processId, out string matchedName))
                                {
                                    string? windowTitle = null;
                                    try
                                    {
                                        using var process = Process.GetProcessById((int)processId);
                                        windowTitle = process.MainWindowTitle;
                                    }
                                    catch
                                    {
                                        // Ignore process access errors
                                    }

                                    if (string.IsNullOrWhiteSpace(windowTitle) && 
                                        (matchedName.Equals("ms-teams_modulehost", StringComparison.OrdinalIgnoreCase) || 
                                         matchedName.Equals("ms-teams", StringComparison.OrdinalIgnoreCase)))
                                    {
                                        Process[]? teamsProcesses = null;
                                        try
                                        {
                                            teamsProcesses = Process.GetProcessesByName("ms-teams");
                                            foreach (var p in teamsProcesses)
                                            {
                                                try
                                                {
                                                    if (!string.IsNullOrWhiteSpace(p.MainWindowTitle))
                                                    {
                                                        windowTitle = p.MainWindowTitle;
                                                        break;
                                                    }
                                                }
                                                catch
                                                {
                                                    // Ignore process access errors
                                                }
                                            }
                                        }
                                        catch
                                        {
                                            // Ignore process access errors
                                        }
                                        finally
                                        {
                                            if (teamsProcesses != null)
                                            {
                                                foreach (var p in teamsProcesses)
                                                {
                                                    p.Dispose();
                                                }
                                            }
                                        }
                                    }

                                    return new MeetingDetectedEventArgs(matchedName, windowTitle);
                                }
                            }
                        }
                    }
                    finally
                    {
                        session.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error finding active audio meeting for role {role}: {ex.Message}");
            }
        }

        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        StopMonitoring();
        _deviceEnumerator.Dispose();
    }
}
