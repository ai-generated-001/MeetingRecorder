using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using H.NotifyIcon;
using MeetingRecorder.Models;
using MeetingRecorder.Services;
using MeetingRecorder.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Application = System.Windows.Application;

namespace MeetingRecorder;

public partial class App : Application
{
    private static Mutex? _mutex;
    private TaskbarIcon? _notifyIcon;
    private ServiceProvider? _serviceProvider;

    internal static void ApplyUiLanguage(string languageCode)
    {
        var culture = string.IsNullOrWhiteSpace(languageCode)
            ? CultureInfo.InstalledUICulture
            : new CultureInfo(languageCode);

        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentCulture = culture;
        Thread.CurrentThread.CurrentUICulture = culture;
        Thread.CurrentThread.CurrentCulture = culture;
        global::MeetingRecorder.Resources.Culture = culture;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        const string appName = "MeetingRecorderUniqueMutexName_f197da08";
        _mutex = new Mutex(true, appName, out bool createdNew);

        if (!createdNew)
        {
            System.Windows.MessageBox.Show(
                "Meeting Recorder is already running.",
                "Meeting Recorder",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        ConfigureServices();

        var settings = _serviceProvider!.GetRequiredService<AppSettings>();
        ApplyUiLanguage(settings.UiLanguage);
        ApplyTheme(settings.Theme);
        ApplyStartupSetting(settings.StartWithWindows);

        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        base.OnStartup(e);

        _notifyIcon = (TaskbarIcon)FindResource("NotifyIcon");
        _notifyIcon.DataContext = _serviceProvider!.GetRequiredService<MainViewModel>();

        using (var stream = new MemoryStream(AppResources.icon))
        {
            _notifyIcon.Icon = new Icon(stream);
        }

        _notifyIcon.ForceCreate();

        bool isAutostart = e.Args.Contains("--autostart", StringComparer.OrdinalIgnoreCase);
        if (!isAutostart)
        {
            ShowMainWindow();
        }
    }

    public static string SettingsFilePath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MeetingRecorder",
        "settings.json");

    public static string TokenFolderPath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MeetingRecorder",
        "token.json");

    public static string PythonEnvFolderPath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MeetingRecorder",
        "python_env");

    private static AppSettings LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                var json = File.ReadAllText(SettingsFilePath);
                var settings = JsonSerializer.Deserialize<AppSettings>(json);
                if (settings != null)
                {
                    if (!settings.RememberMicrophoneDevice)
                    {
                        settings.MicrophoneDeviceId = "";
                    }

                    // Decrypt DashScope API key if encrypted
                    if (!string.IsNullOrWhiteSpace(settings.EncryptedDashScopeApiKey))
                    {
                        try
                        {
                            var cipherBytes = Convert.FromBase64String(settings.EncryptedDashScopeApiKey);
                            var plainBytes = ProtectedData.Unprotect(cipherBytes, null, DataProtectionScope.CurrentUser);
                            settings.DashScopeApiKey = Encoding.UTF8.GetString(plainBytes);
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine($"Failed to decrypt DashScope API key: {ex.Message}");
                        }
                    }
                    else
                    {
                        // Check for legacy plaintext API key in raw JSON for transparent migration
                        try
                        {
                            using var doc = JsonDocument.Parse(json);
                            if (doc.RootElement.TryGetProperty("DashScopeApiKey", out var keyProp) && 
                                !string.IsNullOrWhiteSpace(keyProp.GetString()))
                            {
                                settings.DashScopeApiKey = keyProp.GetString()!;
                                // Re-save immediately so it's persisted in encrypted form
                                SaveSettings(settings);
                            }
                        }
                        catch { }
                    }

                    return settings;
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to load settings: {ex.Message}");
        }
        return new AppSettings();
    }

    internal static void SaveSettings(AppSettings settings)
    {
        try
        {
            var directory = Path.GetDirectoryName(SettingsFilePath);
            if (directory != null && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // Encrypt DashScope API key before writing to disk
            if (!string.IsNullOrWhiteSpace(settings.DashScopeApiKey))
            {
                try
                {
                    var plainBytes = Encoding.UTF8.GetBytes(settings.DashScopeApiKey);
                    var cipherBytes = ProtectedData.Protect(plainBytes, null, DataProtectionScope.CurrentUser);
                    settings.EncryptedDashScopeApiKey = Convert.ToBase64String(cipherBytes);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Failed to encrypt DashScope API key: {ex.Message}");
                }
            }
            else
            {
                settings.EncryptedDashScopeApiKey = null;
            }

            var savedMicrophoneDeviceId = settings.MicrophoneDeviceId;
            if (!settings.RememberMicrophoneDevice)
            {
                settings.MicrophoneDeviceId = "";
            }

            try
            {
                var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(SettingsFilePath, json);
            }
            finally
            {
                if (!settings.RememberMicrophoneDevice)
                {
                    settings.MicrophoneDeviceId = savedMicrophoneDeviceId;
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to save settings: {ex.Message}");
        }
    }

    private void ConfigureServices()
    {
        var services = new ServiceCollection();

        var settings = LoadSettings();
        services.AddSingleton<AppSettings>(settings);
        services.AddSingleton<IDateTimeProvider, SystemDateTimeProvider>();
        services.AddSingleton<IFileIOService, FileIOService>();
        services.AddSingleton<IScreenCaptureService, ScreenCaptureService>();
        services.AddSingleton<IGlobalHotkeyService>(_ => new GlobalHotkeyService(IntPtr.Zero));
        services.AddSingleton<IAudioSessionMonitor, AudioSessionDetector>();
        services.AddSingleton<IAudioDeviceService, AudioDeviceService>();
        services.AddSingleton<IAudioRecorder, WasapiRecorder>();
        services.AddSingleton<GoogleDriveSyncService>(sp =>
            new GoogleDriveSyncService(sp.GetRequiredService<AppSettings>()));
        services.AddSingleton<ICloudSyncService>(sp => sp.GetRequiredService<GoogleDriveSyncService>());
        services.AddSingleton<IGoogleDriveAccountService>(sp => sp.GetRequiredService<GoogleDriveSyncService>());
        services.AddSingleton<NotebookLmSyncService>(sp =>
            new NotebookLmSyncService(sp.GetRequiredService<AppSettings>()));
        services.AddSingleton<IPythonEnvSetupService, PythonEnvSetupService>();
        services.AddSingleton<SessionCoordinator>(sp =>
            new SessionCoordinator(
                sp.GetRequiredService<IAudioSessionMonitor>(),
                sp.GetRequiredService<IDateTimeProvider>(),
                TimeSpan.FromSeconds(sp.GetRequiredService<AppSettings>().DebounceSeconds),
                sp.GetRequiredService<AppSettings>(),
                sp.GetRequiredService<IFileIOService>(),
                sp.GetRequiredService<ICloudSyncService>(),
                sp.GetRequiredService<NotebookLmSyncService>()));

        services.AddSingleton<HttpClient>();
        services.AddSingleton<IDashScopePhraseService, DashScopePhraseService>();
        services.AddSingleton<IInsightService, QwenInsightService>();
        services.AddSingleton<ITranscriptionService, DashScopeTranscriptionService>();
        services.AddSingleton<TranscriptionCoordinator>();
        services.AddSingleton<TranscriptionOverlayViewModel>();
        services.AddTransient<TranscriptionOverlayWindow>();

        services.AddSingleton<AppLogger>();
        services.AddSingleton<MainViewModel>();
        services.AddTransient<MainWindow>();
        services.AddTransient<LogViewModel>();
        services.AddTransient<LogWindow>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<SettingsWindow>();

        services.AddSingleton<IUpdateService, GitHubUpdateService>();
        services.AddTransient<UpdateViewModel>();
        services.AddTransient<UpdateWindow>();

        _serviceProvider = services.BuildServiceProvider();
    }

    private void Show_Click(object sender, RoutedEventArgs e)
    {
        ShowMainWindow();
    }

    private void TrayIcon_TrayMouseDoubleClick(object sender, RoutedEventArgs e)
    {
        ShowMainWindow();
    }

    private void ShowMainWindow()
    {
        var mainWindow = MainWindow as MainWindow;
        if (mainWindow == null)
        {
            mainWindow = _serviceProvider!.GetRequiredService<MainWindow>();
            MainWindow = mainWindow;
        }

        const double margin = 16;
        var workArea = SystemParameters.WorkArea;
        mainWindow.WindowStartupLocation = WindowStartupLocation.Manual;
        mainWindow.Left = workArea.Right - mainWindow.Width - margin;
        mainWindow.Top = workArea.Bottom - mainWindow.Height - margin;

        if (mainWindow.WindowState == WindowState.Minimized)
        {
            mainWindow.WindowState = WindowState.Normal;
        }

        mainWindow.Show();
        mainWindow.Activate();
    }

    public static void ShowTrayNotification(string title, string message)
    {
        if (Application.Current is App app && app._notifyIcon != null)
        {
            app.Dispatcher.Invoke(() =>
            {
                try
                {
                    app._notifyIcon.ShowNotification(title, message);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Failed to show notification: {ex.Message}");
                }
            });
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _serviceProvider?.GetService<IPythonEnvSetupService>()?.Cancel();
        }
        catch { }

        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _notifyIcon?.Dispose();
        try
        {
            _serviceProvider?.Dispose();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error disposing service provider on exit: {ex}");
        }
        try
        {
            _mutex?.ReleaseMutex();
        }
        catch (ObjectDisposedException) { }
        catch (ApplicationException) { } // Mutex not owned by calling thread
        _mutex?.Dispose();
        base.OnExit(e);
    }

    private void OnUserPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category == Microsoft.Win32.UserPreferenceCategory.General)
        {
            var settings = _serviceProvider?.GetService<AppSettings>();
            if (settings != null && settings.Theme == "System")
            {
                Dispatcher.Invoke(() => ApplyTheme("System"));
            }
        }
    }

    private static bool IsSystemDarkTheme()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int value)
            {
                return value == 0;
            }
        }
        catch
        {
            // Fallback to light
        }
        return false;
    }

    internal static void ApplyTheme(string themeName)
    {
        string actualTheme = themeName;
        if (actualTheme == "System" || string.IsNullOrEmpty(actualTheme))
        {
            actualTheme = IsSystemDarkTheme() ? "Dark" : "Light";
        }

        var app = (App)Application.Current;
        if (app == null)
        {
            return;
        }
        var existingThemes = app.Resources.MergedDictionaries
            .Where(d => d.Source != null && (d.Source.OriginalString.Contains("LightTheme.xaml") || d.Source.OriginalString.Contains("DarkTheme.xaml")))
            .ToList();

        foreach (var dict in existingThemes)
        {
            app.Resources.MergedDictionaries.Remove(dict);
        }

        var uri = new Uri($"/Themes/{actualTheme}Theme.xaml", UriKind.Relative);
        try
        {
            var dict = new ResourceDictionary { Source = uri };
            app.Resources.MergedDictionaries.Add(dict);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to load theme {actualTheme}: {ex.Message}");
        }
    }

    internal static void ApplyStartupSetting(bool startWithWindows)
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath))
            {
                return;
            }

            const string StartupRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
            const string AppName = "MeetingRecorder";

            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(StartupRegistryKey, true);
            if (key != null)
            {
                if (startWithWindows)
                {
                    key.SetValue(AppName, $"\"{exePath}\" --autostart");
                }
                else
                {
                    key.DeleteValue(AppName, false);
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to set startup registry key: {ex.Message}");
        }
    }
}
