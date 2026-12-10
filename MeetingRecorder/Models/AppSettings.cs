using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;

namespace MeetingRecorder.Models;

public class AppSettings
{
    private readonly object _syncRoot = new();

    /// <summary>
    /// Thread synchronization lock for safe access and mutation across threads.
    /// </summary>
    [JsonIgnore]
    public object SyncRoot => _syncRoot;

    public List<string> WhitelistedProcesses { get; set; } = new()
    {
        "wemeetapp", "Zoom", "ms-teams", "ms-teams_modulehost", "Teams", "Feishu", "DingTalk", "Webex"
    };

    public string OutputDirectory { get; set; } = Path.Combine(
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyDocuments),
        "MeetingRecordings");

    public int DebounceSeconds { get; set; } = 20;

    public double MinFileSizeMb { get; set; } = 1.0;

    public OutputFormat OutputFormat { get; set; } = OutputFormat.Mp3;

    /// <summary>
    /// Optional specific microphone/capture device ID. Empty string means System Default.
    /// </summary>
    public string MicrophoneDeviceId { get; set; } = "";

    /// <summary>
    /// When true, the selected microphone input device is remembered across application restarts.
    /// When false, the application resets the microphone input device to the system default on startup.
    /// </summary>
    public bool RememberMicrophoneDevice { get; set; } = true;

    public string UiLanguage { get; set; } = "";

    /// <summary>
    /// When false, recording files are not uploaded to Google Drive.
    /// Defaults to false so sync must be explicitly opted in.
    /// </summary>
    public bool GoogleDriveEnabled { get; set; } = false;

    /// <summary>
    /// Optional user-supplied OAuth 2.0 Client ID ("Bring Your Own Key").
    /// When set, overrides the build-time injected credentials.
    /// </summary>
    public string GoogleClientId { get; set; } = "";

    /// <summary>
    /// Optional user-supplied OAuth 2.0 Client Secret ("Bring Your Own Key").
    /// When set, overrides the build-time injected credentials.
    /// </summary>
    public string GoogleClientSecret { get; set; } = "";

    /// <summary>
    /// Target folder path inside Google Drive where recordings are uploaded.
    /// Use forward-slashes for nested folders, e.g. "Work/Meetings".
    /// Defaults to "Meeting_Auto_Sync" (root-level folder).
    /// </summary>
    public string GoogleDriveFolderPath { get; set; } = "Meeting_Auto_Sync";

    /// <summary>
    /// Cached Google Drive folder ID for the resolved <see cref="GoogleDriveFolderPath"/>.
    /// Persisted to avoid re-querying on every app restart, which can cause
    /// duplicate folders due to Drive API eventual consistency.
    /// Automatically cleared when the folder path changes.
    /// </summary>
    public string GoogleDriveFolderId { get; set; } = "";

    /// <summary>
    /// UI theme mode: "Light", "Dark", or "System".
    /// </summary>
    public string Theme { get; set; } = "System";

    /// <summary>
    /// When true, the application is configured to start automatically on Windows startup.
    /// </summary>
    public bool StartWithWindows { get; set; } = false;

    /// <summary>
    /// When true, the app automatically checks for updates from GitHub releases on startup.
    /// </summary>
    public bool AutoCheckUpdates { get; set; } = true;

    /// <summary>
    /// The tag version that the user has chosen to skip prompting.
    /// </summary>
    public string SkippedVersion { get; set; } = "";

    // Transcription Settings (DashScope Paraformer Real-time)
    public bool TranscriptionEnabled { get; set; } = false;
    
    [JsonIgnore]
    public string DashScopeApiKey { get; set; } = "";

    /// <summary>
    /// DPAPI-encrypted ciphertext for DashScopeApiKey in Base64.
    /// Persisted in settings.json instead of plaintext key.
    /// </summary>
    public string? EncryptedDashScopeApiKey { get; set; }

    public string DashScopeBaseUrl { get; set; } = "https://dashscope.aliyuncs.com";
    public string TranscriptionLanguage { get; set; } = "auto";
    public bool ShowTranscriptionOverlay { get; set; } = true;
    public string VocabularyId { get; set; } = "";
    public string Hotwords { get; set; } = "";

    // AI Insights Settings (Qwen LLM)
    public bool InsightsEnabled { get; set; } = true;
    public List<string> MentionNames { get; set; } = new();
    public int InsightContextSeconds { get; set; } = 30;
    public string QwenModel { get; set; } = "qwen-turbo";

    // NotebookLM (Gemini Notebook) Settings
    /// <summary>
    /// When true, recordings are uploaded to Google Gemini Notebook (NotebookLM)
    /// using the official Gemini Notebook REST API.
    /// Requires Google OAuth sign-in with the notebook scope.
    /// </summary>
    public bool NotebookLmEnabled { get; set; } = false;

    /// <summary>
    /// Pattern used to name the target notebook. Supports {Year}, {Month}, and {Day} tokens (case-insensitive).
    /// Example: "Meetings {Year}{Month}" -> "Meetings 202609"
    /// </summary>
    public string NotebookLmNotebookPattern { get; set; } = "Meetings {Year}{Month}";

    /// <summary>
    /// Cached mapping of resolved notebook display names to Gemini Notebook API resource names
    /// (e.g., "Meetings 202609" -> "notebooks/abc123"). Auto-invalidated on 404 or account sign-out.
    /// </summary>
    public Dictionary<string, string> NotebookLmNotebookCache { get; set; } = new();
}


public enum OutputFormat
{
    Wav,
    Mp3
}
