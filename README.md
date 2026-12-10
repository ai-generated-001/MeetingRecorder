# MeetingRecorder

MeetingRecorder is a modern Windows application built with .NET 10 and WPF designed to automatically record your online meetings by detecting active audio sessions from popular meeting applications.

## Key Features

- **Automatic Detection**: Automatically starts recording when a supported meeting application (like Zoom, Microsoft Teams, Webex, etc.) begins an active audio session.
- **Dual-Channel Recording**: Captures both system audio (loopback) and your microphone, mixing them into a single high-quality stream.
- **Microphone Selection**: Choose any active capture device from the Settings window, or use the System Default.
- **Real-Time AI Transcription**: Streams real-time speech-to-text recognition via Alibaba Cloud DashScope (`paraformer-realtime-v2`) over WebSockets.
- **AI Contextual Mention Insights**: Powered by Qwen LLM (`qwen-turbo` / `qwen-plus` / `qwen-max`), detects when you or your team are mentioned in the meeting, analyzes the surrounding context, and surfaces real-time actionable insights in the overlay window.
- **Floating Subtitle & Insight Overlay**: A lightweight, always-on-top, draggable overlay window that shows live transcripts and mention alerts.
- **Multiple Formats**: Supports saving recordings in both **MP3** (using LAME) and high-fidelity **WAV** formats.
- **Smart Discard**: Short recordings (under 10 seconds active duration) or recordings below the minimum file-size threshold are automatically discarded.
- **Tray Integration**: Runs quietly in the system tray with notifications for recording status. Supports `--autostart` flag for silent startup from the Windows registry.
- **Activity Log**: A dedicated log window shows a real-time, color-coded activity feed of recording events, uploads, and errors.
- **Light / Dark / System Theme**: Follows your Windows theme or can be pinned to light or dark mode in Settings.
- **Secure Credential Storage**: DashScope API keys are stored encrypted on disk using Windows DPAPI; OAuth tokens are similarly protected.
- **Google Drive Sync**: Automatically uploads recordings and transcripts to Google Drive after each meeting.
- **NotebookLM Sync**: Optionally uploads recordings and transcripts to Google Gemini Notebook (NotebookLM) via the official Gemini Notebook REST API, organized by month.
- **Auto-Update**: Checks for new releases on GitHub at startup and prompts you to update.
- **Process Whitelisting**: Pre-configured to recognize common meeting software including:
  - Zoom
  - Microsoft Teams
  - WeChat (wemeetapp)
  - Feishu / Lark
  - DingTalk
  - Webex

## Technical Stack

- **Framework**: .NET 10.0 (Windows)
- **UI**: WPF (Windows Presentation Foundation) + MVVM (CommunityToolkit.Mvvm)
- **Audio Engine**: [NAudio](https://github.com/naudio/NAudio) for WASAPI loopback and microphone capture.
- **MP3 Encoding**: [NAudio.Lame](https://github.com/corey84/NAudio.Lame) for LAME MP3 conversion.
- **AI & Transcription**: Alibaba Cloud DashScope WebSocket API (Paraformer-realtime ASR) + Qwen LLM API (Text Generation).
- **Google Integration**: Google APIs (Drive v3, Auth, and Gemini Notebook REST API v1) for unified OAuth cloud sync.
- **Tray Icon**: [H.NotifyIcon](https://github.com/HavenDV/H.NotifyIcon) for system tray management.

## Project Structure

- **MeetingRecorder/Services**: Core logic — audio detection (`AudioSessionDetector`), recording (`WasapiRecorder`), transcription (`DashScopeTranscriptionService`), mention/insight coordination (`TranscriptionCoordinator`), unified Google OAuth (`GoogleAuthService`), cloud sync (`GoogleDriveSyncService`, `NotebookLmSyncService`), audio device enumeration (`AudioDeviceService`), and more.
- **MeetingRecorder/ViewModels**: MVVM implementation including `MainViewModel` for state management, `SettingsViewModel`, `LogViewModel`, `TranscriptionOverlayViewModel`, and `UpdateViewModel`.
- **MeetingRecorder/Models**: Application configuration (`AppSettings`) and data types.
- **MeetingRecorder/App.xaml.cs**: Single-instance guard, DI composition root, tray lifecycle, theme & startup settings.

## Getting Started

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Windows 10 or 11 (required for WASAPI loopback capture)

### Installation & Run

1. Clone the repository:
   ```powershell
   git clone https://github.com/ai-generated-001/MeetingRecorder
   ```
2. Build and run the project:
   ```powershell
   dotnet run --project MeetingRecorder\MeetingRecorder.csproj
   ```

## Configuration

Recording settings and the process whitelist can be found in `MeetingRecorder/Models/AppSettings.cs`. By default, recordings are saved to your `Documents\MeetingRecordings` folder. All user settings are persisted as JSON at `%LocalAppData%\MeetingRecorder\settings.json`.

## AI & Real-Time Transcription Setup

MeetingRecorder provides real-time transcription and contextual AI mention insights powered by Alibaba Cloud DashScope.

### Configuration in Settings
1. Open the application and click **Settings** (or right-click the tray icon and select **Settings**).
2. Go to the **AI & Transcription** tab:
   - **Enable Real-Time Transcription**: Turn on live speech-to-text.
   - **DashScope API Key**: Enter your Alibaba Cloud DashScope API Key (e.g. `sk-...`). The key is stored encrypted on disk using Windows DPAPI.
   - **API Base URL (Optional)**: Defaults to `https://dashscope.aliyuncs.com`. You can specify a custom or OpenAI-compatible proxy URL if desired.
   - **Audio Language Hint**: Choose Auto Detect, Chinese, English, Japanese, Korean, French, German, or Spanish.
   - **Show Floating Subtitle Overlay**: Displays real-time subtitles and mention alerts during the meeting.
   - **ASR Hotwords & Custom Vocabulary**: Input custom hotwords with optional weights (e.g. `张伟:5, 李娜:5, Alex:5, ProjectAlpha:4`) to significantly boost ASR recognition accuracy for names and domain terminology.
   - **Compile Hotwords**: Click **Compile Hotwords** to automatically sync and compile the hotword dictionary into DashScope, generating a `Vocabulary ID` used during live transcription.
   - **Mention Names & Aliases**: Enter comma-separated names/nicknames (e.g. `Alex|Alec, 张伟|张维, 团队`) that trigger real-time AI assistance when spoken.
   - **Qwen Model**: Choose between `qwen-turbo` (fastest & cost-effective), `qwen-plus`, or `qwen-max`.
   - **Context Window**: Specify how many seconds of prior transcript context to send to the LLM (default: `30` seconds).
3. Click **Test API Connection** to verify your API credentials, then click **Save**.

### Real-Time Workflow
- When a meeting begins, speech is streamed to DashScope Paraformer in 100 ms PCM chunks.
- Subtitles appear live in the floating overlay window.
- When any configured name is mentioned in the meeting, Qwen LLM analyzes the context and presents an actionable summary card (e.g., *"You were asked to review the Q3 budget slides by Friday"*) directly inside the overlay.
- On meeting conclusion, the full transcript is automatically saved as a `.txt` file alongside the audio recording.

## Google Drive Synchronization & OAuth Setup

The application features automated Google Drive synchronization. At the end of every meeting, the audio recording and transcript file are uploaded in the background to a folder named `"Meeting_Auto_Sync"` (configurable) in the user's Google Drive.

For safety, the authentication tokens are encrypted locally on your machine using Windows Data Protection API (DPAPI) and saved under `%LocalAppData%\MeetingRecorder\token.json`.

To enable this feature, the application requires a Google Cloud project client ID and client secret. This can be configured in two ways:

1. **Build-Time Injection (GitHub Actions)**:
   Define the following repository secrets in your GitHub repository:
   - `GOOGLE_CLIENT_ID`
   - `GOOGLE_CLIENT_SECRET`
   
   The GitHub Actions workflow will automatically pass these to MSBuild during compilation via:
   ```powershell
   dotnet build -p:GoogleClientId="YOUR_CLIENT_ID" -p:GoogleClientSecret="YOUR_CLIENT_SECRET"
   ```
   
2. **User-Supplied settings ("Bring Your Own Key")**:
   Users can manually input their own Google Client ID and Client Secret directly in the application's Settings window.

### How to Create OAuth Client Credentials

Follow these steps to generate a valid OAuth client ID and client secret:

1. **Go to the Google Cloud Console**:
   Open [Google Cloud Console](https://console.cloud.google.com/).
2. **Create a New Project**:
   Click the project dropdown in the top bar, select **New Project**, name it (e.g., `MeetingRecorderSync`), and click **Create**.
3. **Enable the Google Drive & Gemini Notebook APIs**:
   - Go to **APIs & Services > Library** via the left menu.
   - Search for and enable **Google Drive API**.
   - Search for and enable **Gemini Notebook API** (`notebook.googleapis.com`).
4. **Configure the OAuth Consent Screen**:
   - Go to **APIs & Services > OAuth consent screen**.
   - Select **External** (note: Gemini Notebook API Public Preview requires a personal Google account) and click **Create**.
   - Fill in the required fields (App name: `MeetingRecorder`, User support email, Developer contact email) and click **Save and Continue**.
   - Under **Scopes**, click **Add or Remove Scopes** and add `https://www.googleapis.com/auth/drive.file` and `https://www.googleapis.com/auth/notebook`, then click **Save and Continue**.
   - Under **Test Users**, add your Google email address (the account you want to sync to) so you can authenticate during testing. Click **Save and Continue**.
   - Review the summary and click **Back to Dashboard**.
5. **Create OAuth Client Credentials**:
   - Go to **APIs & Services > Credentials**.
   - Click **Create Credentials** at the top and select **OAuth client ID**.
   - Set **Application type** to **Desktop app**.
   - Name it (e.g., `MeetingRecorder Desktop Client`).
   - Click **Create**.
6. **Obtain Client ID and Secret**:
   - A dialog will appear showing the Client ID and Client Secret. Copy these values to inject during build time, or input them directly into the application's Settings screen.

## NotebookLM (Gemini Notebook) Synchronization Setup

MeetingRecorder can automatically upload your meeting recordings and transcripts to a monthly Google Gemini Notebook (NotebookLM) using the official **Gemini Notebook REST API** (`notebook.googleapis.com/v1`) — no Python or third-party CLI required.

### Prerequisites
- A **personal Google account** (Google Workspace accounts are not yet supported during Google's Public Preview).
- The OAuth client's Google Cloud project must have `notebook.googleapis.com` enabled.

### Setup
1. Open **Settings** and navigate to the **Google Drive** (Cloud Sync) tab.
2. In the **Google Account** card, click **Sign In** to authenticate once with both Google Drive and NotebookLM permissions.
3. In the **NotebookLM (Gemini Notebook)** card, enable **Enable NotebookLM Upload**.
4. (Optional) Customize the **Notebook Name Pattern** (default: `Meetings {Year}{Month}`). Tokens `{Year}`, `{Month}`, and `{Day}` are case-insensitive and replaced with the current date at upload time.

### How it Works
After each recording session, the audio file (`.mp3`/`.wav`, up to 200 MiB) and transcript (`.md`) are uploaded via the official `sources:upload` endpoint (using resumable upload for larger files and simple media upload for small files) into the resolved or newly created notebook. Resolved notebook resource names are cached locally and automatically re-resolved if a notebook is deleted remotely.

## License

This project is open-source and available under the MIT License.
