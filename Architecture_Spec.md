# Technical Specification: MeetingRecorder (.NET 10/WPF)

## 1. Project Overview
MeetingRecorder is a lightweight WPF desktop app that runs primarily from the system tray, detects active meetings by monitoring Windows audio sessions, and automatically records mixed audio (system loopback + microphone) into a single output file.

### Tech Stack
- **Framework:** .NET 10
- **Language:** C# 14
- **UI Framework:** WPF + MVVM (CommunityToolkit.Mvvm)
- **Audio Library:** NAudio (WASAPI + LAME)
- **Gemini Notebook Sync:** Official Google Gemini Notebook REST API (`notebook.googleapis.com/v1`) over `HttpClient` + OAuth 2.0
- **DI Container:** Microsoft.Extensions.DependencyInjection
- **Target OS:** Windows 10/11

## 2. Architecture and Design Approach
The implementation follows an **MVVM + service-layer** design with event-driven coordination.

- **UI Layer:** `MainWindow` + `MainViewModel`, `SettingsWindow` + `SettingsViewModel`, `LogWindow` + `LogViewModel`, and `UpdateWindow` + `UpdateViewModel` expose status and commands.
- **Coordination Layer:** `SessionCoordinator` manages app session state transitions.
- **Infrastructure Layer:** Audio session monitoring, recording, filesystem, cloud sync, and platform services are injected as interfaces.
- **Composition Root:** `App.xaml.cs` wires all dependencies as singletons/transients, enforces single-instance via a named `Mutex`, applies theme and startup settings, and initialises tray behaviour.
- **Autostart support:** When launched with `--autostart` (e.g. from the Windows startup registry key), the main window is suppressed and the app runs silently from the tray.

## 3. Runtime Components

1. **AudioSessionDetector (`IAudioSessionMonitor`)**
   - Polls active communication audio sessions every ~3 seconds.
   - Checks process names against `AppSettings.WhitelistedProcesses` (e.g. handles `ms-teams_modulehost` for new Teams audio sessions).
   - Resolves window titles from sibling/parent processes if the active session process has no main window (e.g. gets the main `ms-teams` window title for `ms-teams_modulehost` sessions).
   - Guarantees full disposal of all retrieved audio session COM wrappers to prevent memory/handle leaks.
   - Raises `MeetingStarted` when a whitelisted process has an active session.
   - Raises `MeetingEnded` after inactivity exceeds debounce configuration.

2. **SessionCoordinator**
   - Maintains `SessionState` (`Idle`, `Detecting`, `Recording`, `Saving`).
   - Subscribes to detector events, applies file-naming (sanitizes window title into filename), and triggers cloud sync.
   - **Recording discard logic:** after stopping, recordings with < 10 s active duration or file size below `AppSettings.MinFileSizeMb` are automatically deleted.
   - Emits:
     - `RecordingRequested(RecordingRequestedEventArgs)`
     - `RecordingStopped`
     - `StateChanged(SessionStateChangedEventArgs)`
   - Applies debounce and supports manual stop behaviour while continuing monitoring.
   - Optionally accepts an `ICloudSyncService` for Gemini Notebook uploads (injected as `NotebookLmSyncService`).

3. **WasapiRecorder (`IAudioRecorder`)**
   - Captures system audio via `WasapiLoopbackCapture`.
   - Captures microphone via `WasapiCapture` using the active selected device (or `AppSettings.MicrophoneDeviceId`), falling back to `IAudioDeviceService.GetDefaultMicrophoneId()` and Windows default capture roles (`Role.Console`, `Role.Multimedia`, `Role.Communications`) when using System Default.
   - Tracks the active microphone separately from persisted `AppSettings.MicrophoneDeviceId` when `RememberMicrophoneDevice` is disabled.
   - Resamples streams to a common format and mixes in real time.
   - Writes output as MP3 (`LameMP3FileWriter`) or WAV (`WaveFileWriter`).

4. **AudioDeviceService (`IAudioDeviceService`)**
   - Enumerates active capture (microphone) endpoints via `MMDeviceEnumerator`.
   - Implements `IMMNotificationClient` to raise `DevicesChanged` and `DefaultDeviceChanged` events when the OS audio device topology changes (device added/removed/renamed, default changed).
   - Tracks the preferred default capture role (`Role.Console` by default to match Windows Sound Settings, following standalone `Role.Communications` updates such as Bluetooth HFP headset connections) so default device changes consistently resolve to the newly active device.
   - Exposes `GetAvailableMicrophones()` returning a list of `AudioDeviceItem` (name + device ID), always prepending the localised "System Default" entry.

5. **MainViewModel**
   - Bridges coordinator, recorder, and cloud sync services.
   - Starts monitoring on app startup (outside design mode).
   - Synchronizes `AvailableMicrophones` in place and binds `SelectedMicrophone` (`SelectedItem`) so device refreshes (e.g. connecting/disconnecting a Bluetooth headset) preserve or update the ComboBox selection reliably without losing selection.
   - Tracks cloud sync status (showing `Disabled` when Google Drive or Gemini Notebook upload is not enabled, and `Ready` when enabled), Google Drive organise progress, and mic-warning transient messages.
   - Exposes commands: start/stop monitoring, stop recording, open folder/settings/log, exit.

6. **AppLogger / LogViewModel / LogWindow**
    - `AppLogger`: Thread-safe singleton that maintains a rolling in-memory buffer of up to 100 `LogEntry` objects (Info / Success / Warning / Error), marshalled to the UI thread automatically.
    - `LogViewModel`: Wraps `AppLogger.Entries` for data binding.
    - `LogWindow`: Standalone, auto-scrolling activity log window with a **Clear** button; accessible from the main window.

7. **Tray and App Host (`App.xaml.cs`)**
   - Enforces single-instance launch via a named `Mutex`.
   - Configures culture, DI services (including `IGoogleAuthService`, `IAudioDeviceService`, `GoogleDriveSyncService`, `NotebookLmSyncService`), and theme.
   - Initializes `H.NotifyIcon.TaskbarIcon` as the tray entry point.
   - Suppresses the main window when launched with `--autostart`.

8. **Dynamic UI Localizer**
   - Manages localized text strings (`Resources.resx` and `Resources.zh-CN.resx`) for UI controls.
   - Binds UI headers, buttons, and status labels to dynamic properties in `MainViewModel` that raise `PropertyChanged` events when the UI culture changes, enabling instant runtime translation updates without application restarts.

9. **GoogleAuthService (`IGoogleAuthService`) & GoogleDriveSyncService (`ICloudSyncService`, `IGoogleDriveAccountService`)**
   - `GoogleAuthService` provides unified Google OAuth 2.0 authentication requesting both `drive.file` and `https://www.googleapis.com/auth/notebook` scopes, storing tokens encrypted locally using Windows DPAPI (`DpapiFileDataStore`) under `%LocalAppData%\MeetingRecorder\token.json`.
   - Detects pre-refactor Drive-only tokens via `HasNotebookScopeAsync()` so the UI can prompt users to re-sign in for Gemini Notebook access.
   - `GoogleDriveSyncService` implements a thread-safe, non-blocking background queue using `System.Threading.Channels.Channel<string>`, finds or creates the configured target folder, and caches the resolved Drive folder ID in `AppSettings.GoogleDriveFolderId`.

10. **NotebookLmSyncService (`INotebookLmSyncService`, `ICloudSyncService`)**
    - Uploads audio recordings (`.mp3`/`.wav`, up to 200 MiB) to Google Gemini Notebook via the official REST API (`https://notebook.googleapis.com/v1` and `https://notebook.googleapis.com/upload/v1/{parent}/sources:upload`).
    - Uses `IGoogleAuthService` for OAuth 2.0 Bearer tokens and a `System.Threading.Channels.Channel<string>` background queue with 3-attempt exponential backoff.
    - Resolves or creates a target notebook using a date-based pattern (`{Year}`, `{Month}`, `{Day}`), paginating `GET /v1/notebooks` and caching `displayName -> notebooks/{id}` in `AppSettings.NotebookLmNotebookCache` (auto-invalidated on `404` or sign-out).
    - Uses resumable upload (`uploadType=resumable`) for larger files (`> 5 MiB`) and simple media upload (`uploadType=media`) for small files.

11. **FileIOService (`IFileIOService`)**
    - Thin abstraction for file-system operations (`EnsureDirectory`, `AppendAllTextAsync`, `DeleteFile`, `GetFileSize`).
    - Injected into `SessionCoordinator` to keep it testable.

12. **SystemDateTimeProvider (`IDateTimeProvider`)**
    - Wraps `DateTime.Now` so session timing logic in `SessionCoordinator` can be tested with fake timestamps.

13. **SettingsViewModel**
    - Bridges settings configuration state with `SettingsWindow`.
    - Provides controls for directory browsing, microphone device selection, theme selection, unified Google OAuth sign-in/sign-out, and Google Drive & Gemini Notebook sync configuration.
    - Saves settings on request and handles language transitions at runtime.

14. **GitHubUpdateService (`IUpdateService`)**
    - Checks for updates from GitHub releases, compares versions, and downloads/extracts updates.
    - Spawns a background self-replacing batch script to perform file copying and app restart upon update completion.
    - Resolves application version via `GetCurrentVersion()` checking `InformationalVersion`, `FileVersionInfo`, and `AssemblyVersion` to ensure full 4-digit version accuracy (e.g. revision/build updates).

## 4. State and Event Flow
1. App startup enforces single-instance mutex, configures DI, applies culture/theme/startup-key, and creates `MainViewModel`.
2. `MainViewModel` starts `SessionCoordinator`, moving state to `Detecting`.
3. `AudioSessionDetector` finds active whitelisted meeting audio and raises `MeetingStarted`.
4. `SessionCoordinator` raises `RecordingRequested` (with the sanitized window-title filename) and transitions to `Recording`.
5. `MainViewModel` starts `IAudioRecorder` with the generated output path and format.
6. On meeting inactivity beyond debounce, `AudioSessionDetector` triggers `MeetingEnded`.
7. `SessionCoordinator` transitions to `Saving`, raises `RecordingStopped` (flushing recorder files), evaluates discard conditions (duration < 10 s or file too small), and — if kept — enqueues the recording for Google Drive and/or Gemini Notebook sync, then returns to `Detecting` (or `Idle` if monitoring stopped).

## 5. Configuration Model
`AppSettings` controls:
- `WhitelistedProcesses` (default: wemeetapp, Zoom, ms-teams, ms-teams_modulehost, Teams, Feishu, DingTalk, Webex)
- `OutputDirectory` (default under `Documents\MeetingRecordings`)
- `DebounceSeconds` (default: 20)
- `MinFileSizeMb` (default: 1.0 MB — recordings below this threshold are discarded)
- `OutputFormat` (`Mp3` or `Wav`)
- `MicrophoneDeviceId` (specific capture device ID; empty string means System Default)
- `RememberMicrophoneDevice` (boolean flag to remember selected microphone input device across application restarts; default `true`)
- `UiLanguage` (UI translation language)
- `Theme` (`"Light"`, `"Dark"`, or `"System"`)
- `GoogleDriveEnabled` (enable/disable sync; defaults to false)
- `GoogleClientId` & `GoogleClientSecret` (optional custom API keys)
- `GoogleDriveFolderPath` (remote upload directory, default: `"Meeting_Auto_Sync"`)
- `GoogleDriveFolderId` (cached Drive folder ID to avoid re-querying on restart)
- `StartWithWindows` (enable/disable auto-start with Windows via HKCU Registry Run key)
- `AutoCheckUpdates` (enable/disable automatic checking for updates on startup)
- `SkippedVersion` (version string the user decided to skip prompting)
- `NotebookLmEnabled` (enable/disable Gemini Notebook sync)
- `NotebookLmNotebookPattern` (notebook name pattern with case-insensitive `{Year}`, `{Month}`, `{Day}` tokens; default: `"Meetings {Year}{Month}"`)
- `NotebookLmNotebookCache` (cached `displayName -> notebooks/{id}` map, auto-invalidated on 404 or sign-out)

### Persistence
Settings are automatically saved as JSON in the local application data directory (`%LocalAppData%\MeetingRecorder\settings.json`) whenever they are updated from the UI or Settings Window. On application startup, settings are loaded from this file or default settings are created if it does not exist.

### Google Drive Path Resolution
Folder existence checks are case-insensitive. If a user specifies a target folder path like `work/meetings` but the folders exist on Google Drive as `Work/Meetings`, the upload service resolves the path to the correct existing folders using their actual casing, and the local settings are automatically updated to match the correct casing found on Google Drive.

## 6. Current Project Structure (Implemented)

    MeetingRecorder/
    ├── Models/
    │   ├── AppSettings.cs
    │   ├── AudioDeviceItem.cs
    │   └── MeetingDetectedEventArgs.cs
    ├── Services/
    │   ├── AppLogger.cs
    │   ├── AudioDeviceService.cs
    │   ├── AudioSessionDetector.cs
    │   ├── DpapiFileDataStore.cs
    │   ├── FileIOService.cs
    │   ├── GitHubUpdateService.cs
    │   ├── GoogleAuthService.cs
    │   ├── GoogleDriveSyncService.cs
    │   ├── IAudioDeviceService.cs
    │   ├── IAudioRecorder.cs
    │   ├── IAudioSessionMonitor.cs
    │   ├── ICloudSyncService.cs
    │   ├── IDateTimeProvider.cs
    │   ├── IFileIOService.cs
    │   ├── IGoogleAuthService.cs
    │   ├── IGoogleDriveAccountService.cs
    │   ├── IUpdateService.cs
    │   ├── NotebookLmSyncService.cs
    │   ├── RecordingRequestedEventArgs.cs
    │   ├── SessionCoordinator.cs
    │   ├── SessionState.cs
    │   ├── SessionStateChangedEventArgs.cs
    │   ├── SystemDateTimeProvider.cs
    │   ├── UpdateInfo.cs
    │   └── WasapiRecorder.cs
    ├── ViewModels/
    │   ├── LogViewModel.cs
    │   ├── MainViewModel.cs
    │   ├── SettingsViewModel.cs
    │   └── UpdateViewModel.cs
    ├── LogWindow.xaml
    ├── MainWindow.xaml
    ├── SettingsWindow.xaml
    ├── UpdateWindow.xaml
    ├── App.xaml.cs
    └── credentials.json (Embedded Resource)

## 7. Engineering Constraints and Goals
- Keep monitoring overhead low (polling loop + debounce).
- Ensure deterministic cleanup for capture/writer resources on stop/exit.
- Preserve reliable unattended tray-first operation (including `--autostart` mode).
- Keep boundaries testable through service abstractions and `IDateTimeProvider` / `IFileIOService` injection (`MeetingRecorder.Tests` covers coordinator, note writer, and service behaviour).

## 8. Specification Maintenance Guideline (CRITICAL)
- **Developer and AI Agent Responsibility:** Every developer and AI agent working on this codebase must update this technical specification (`Architecture_Spec.md`) whenever architectural changes, configuration options, process whitelists, UI behaviours, or component responsibilities are modified. This maintains the integrity and correctness of the design documentation as a single source of truth.
