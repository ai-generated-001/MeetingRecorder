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
    private const int ClsCtxAll = 0x17;
    private static readonly Guid IidIAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    private readonly AppSettings _settings;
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

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject
    {
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumeratorCom
    {
        [PreserveSig]
        int EnumAudioEndpoints(DataFlow dataFlow, DeviceState stateMask, out IntPtr devices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(DataFlow dataFlow, Role role, out IMMDeviceCom? endpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCom
    {
        [PreserveSig]
        int Activate(in Guid id, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? interfacePointer);

        [PreserveSig]
        int OpenPropertyStore(int stgmAccess, out IntPtr properties);

        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string? id);

        [PreserveSig]
        int GetState(out DeviceState state);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2Com
    {
        [PreserveSig]
        int GetAudioSessionControl(IntPtr sessionId, uint streamFlags, out IntPtr sessionControl);

        [PreserveSig]
        int GetSimpleAudioVolume(IntPtr sessionId, uint streamFlags, out IntPtr audioVolume);

        [PreserveSig]
        int GetSessionEnumerator(out IAudioSessionEnumeratorCom? sessionEnum);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumeratorCom
    {
        [PreserveSig]
        int GetCount(out int sessionCount);

        [PreserveSig]
        int GetSession(int sessionIndex, [MarshalAs(UnmanagedType.Interface)] out IAudioSessionControlCom? session);
    }

    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControlCom
    {
        [PreserveSig]
        int GetState(out AudioSessionState state);

        [PreserveSig]
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string displayName);

        [PreserveSig]
        int SetDisplayName([In, MarshalAs(UnmanagedType.LPWStr)] string displayName, [In] ref Guid eventContext);

        [PreserveSig]
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string iconPath);

        [PreserveSig]
        int SetIconPath([In, MarshalAs(UnmanagedType.LPWStr)] string iconPath, [In] ref Guid eventContext);

        [PreserveSig]
        int GetGroupingParam(out Guid groupingId);

        [PreserveSig]
        int SetGroupingParam([In] ref Guid groupingId, [In] ref Guid eventContext);

        [PreserveSig]
        int RegisterAudioSessionNotification(IntPtr client);

        [PreserveSig]
        int UnregisterAudioSessionNotification(IntPtr client);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2Com
    {
        [PreserveSig]
        int GetState(out AudioSessionState state);

        [PreserveSig]
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string displayName);

        [PreserveSig]
        int SetDisplayName([In, MarshalAs(UnmanagedType.LPWStr)] string displayName, [In] ref Guid eventContext);

        [PreserveSig]
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string iconPath);

        [PreserveSig]
        int SetIconPath([In, MarshalAs(UnmanagedType.LPWStr)] string iconPath, [In] ref Guid eventContext);

        [PreserveSig]
        int GetGroupingParam(out Guid groupingId);

        [PreserveSig]
        int SetGroupingParam([In] ref Guid groupingId, [In] ref Guid eventContext);

        [PreserveSig]
        int RegisterAudioSessionNotification(IntPtr client);

        [PreserveSig]
        int UnregisterAudioSessionNotification(IntPtr client);

        [PreserveSig]
        int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string retVal);

        [PreserveSig]
        int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string retVal);

        [PreserveSig]
        int GetProcessId(out uint retVal);

        [PreserveSig]
        int IsSystemSoundsSession();

        [PreserveSig]
        int SetDuckingPreference(bool optOut);
    }

    private static void ReleaseComObject(object? comObject)
    {
        if (comObject != null && Marshal.IsComObject(comObject))
        {
            Marshal.FinalReleaseComObject(comObject);
        }
    }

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

        IMMDeviceEnumeratorCom? enumerator = null;
        try
        {
            enumerator = (IMMDeviceEnumeratorCom)new MMDeviceEnumeratorComObject();

            foreach (var role in rolesToCheck)
            {
                IMMDeviceCom? device = null;
                object? sessionManagerObj = null;
                IAudioSessionEnumeratorCom? sessionEnumerator = null;

                try
                {
                    int hr = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, role, out device);
                    if (hr != 0 || device == null)
                    {
                        continue;
                    }

                    if (device.GetId(out var deviceId) != 0 || string.IsNullOrEmpty(deviceId) || !checkedDeviceIds.Add(deviceId))
                    {
                        continue;
                    }

                    var iid = IidIAudioSessionManager2;
                    hr = device.Activate(in iid, ClsCtxAll, IntPtr.Zero, out sessionManagerObj);
                    if (hr != 0 || sessionManagerObj is not IAudioSessionManager2Com sessionManager)
                    {
                        continue;
                    }

                    hr = sessionManager.GetSessionEnumerator(out sessionEnumerator);
                    if (hr != 0 || sessionEnumerator == null)
                    {
                        continue;
                    }

                    if (sessionEnumerator.GetCount(out int sessionCount) != 0)
                    {
                        continue;
                    }

                    for (int i = 0; i < sessionCount; i++)
                    {
                        IAudioSessionControlCom? session = null;
                        try
                        {
                            if (sessionEnumerator.GetSession(i, out session) != 0 || session == null)
                            {
                                continue;
                            }

                            if (session.GetState(out var state) == 0 && state == AudioSessionState.AudioSessionStateActive)
                            {
                                if (session is IAudioSessionControl2Com session2 &&
                                    session2.GetProcessId(out uint processId) == 0 &&
                                    processId != 0)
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
                            ReleaseComObject(session);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Error finding active audio meeting for role {role}: {ex.Message}");
                }
                finally
                {
                    ReleaseComObject(sessionEnumerator);
                    ReleaseComObject(sessionManagerObj);
                    ReleaseComObject(device);
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Error creating audio device enumerator: {ex.Message}");
        }
        finally
        {
            ReleaseComObject(enumerator);
        }

        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        StopMonitoring();
    }
}
