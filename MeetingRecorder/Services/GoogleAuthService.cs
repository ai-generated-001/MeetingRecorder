using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using MeetingRecorder.Models;

namespace MeetingRecorder.Services;

public sealed class GoogleAuthService : IGoogleAuthService, IDisposable
{
    public const string NotebookScope = "https://www.googleapis.com/auth/notebook";

    public static readonly string[] UnifiedScopes =
    {
        DriveService.Scope.DriveFile,
        NotebookScope
    };

    private readonly AppSettings _settings;
    private readonly SemaphoreSlim _authSemaphore = new(1, 1);
    private readonly object _loginCtsLock = new();
    private CancellationTokenSource? _activeLoginCts;
    private bool _disposed;

    public event EventHandler? CredentialsReset;

    public GoogleAuthService(AppSettings settings)
    {
        _settings = settings;
    }

    public bool HasOAuthCredentials()
    {
        var (clientId, clientSecret) = ResolveCredentials(_settings);
        return !string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrWhiteSpace(clientSecret);
    }

    public static (string? ClientId, string? ClientSecret) ResolveCredentials(
        AppSettings settings,
        string? overrideClientId = null,
        string? overrideClientSecret = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideClientId) && !string.IsNullOrWhiteSpace(overrideClientSecret))
        {
            return (overrideClientId.Trim(), overrideClientSecret.Trim());
        }

        if (!string.IsNullOrWhiteSpace(settings.GoogleClientId) && !string.IsNullOrWhiteSpace(settings.GoogleClientSecret))
        {
            return (settings.GoogleClientId.Trim(), settings.GoogleClientSecret.Trim());
        }

        var assembly = Assembly.GetExecutingAssembly();
        var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>();
        var injectedClientId = metadata.FirstOrDefault(a => a.Key == "GoogleClientId")?.Value;
        var injectedClientSecret = metadata.FirstOrDefault(a => a.Key == "GoogleClientSecret")?.Value;

        if (!string.IsNullOrWhiteSpace(injectedClientId) && !string.IsNullOrWhiteSpace(injectedClientSecret))
        {
            return (injectedClientId.Trim(), injectedClientSecret.Trim());
        }

        return (null, null);
    }

    private ClientSecrets ResolveClientSecretsInternal(string? overrideClientId = null, string? overrideClientSecret = null)
    {
        var (clientId, clientSecret) = ResolveCredentials(_settings, overrideClientId, overrideClientSecret);
        if (!string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrWhiteSpace(clientSecret))
        {
            return new ClientSecrets
            {
                ClientId = clientId,
                ClientSecret = clientSecret
            };
        }

        throw new InvalidOperationException(
            "No Google OAuth credentials found. Please enter your Client ID and Secret in Settings.");
    }

    public async Task<UserCredential> GetValidCredentialAsync(CancellationToken cancellationToken = default)
    {
        await _authSemaphore.WaitAsync(cancellationToken);
        try
        {
            var secrets = ResolveClientSecretsInternal();
            var dpapiStore = new DpapiFileDataStore(App.TokenFolderPath);

            // The flow instance is intentionally not disposed here because UserCredential
            // holds a reference to it for subsequent token refreshes.
            var flow = new GoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
            {
                ClientSecrets = secrets,
                DataStore = dpapiStore,
                Scopes = UnifiedScopes
            });

            var token = await flow.LoadTokenAsync("user", cancellationToken);
            if (token == null)
            {
                throw new InvalidOperationException(
                    "Not signed in to Google. Please sign in from Settings.");
            }

            var credential = new UserCredential(flow, "user", token);
            if (credential.Token.IsStale)
            {
                bool refreshed = await credential.RefreshTokenAsync(cancellationToken);
                if (!refreshed)
                {
                    throw new InvalidOperationException(
                        "Google session expired. Please re-sign in from Settings.");
                }
            }

            return credential;
        }
        finally
        {
            _authSemaphore.Release();
        }
    }

    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        var credential = await GetValidCredentialAsync(cancellationToken);
        var token = await credential.GetAccessTokenForRequestAsync(cancellationToken: cancellationToken);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException(
                "Unable to obtain a Google OAuth access token. Please re-sign in from Settings.");
        }

        return token;
    }

    public Task<bool> IsSignedInAsync(CancellationToken cancellationToken = default)
    {
        var tokenFilePath = Path.Combine(App.TokenFolderPath, "dpapi_user.dat");
        return Task.FromResult(File.Exists(tokenFilePath));
    }

    public async Task<bool> HasNotebookScopeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var tokenFilePath = Path.Combine(App.TokenFolderPath, "dpapi_user.dat");
            if (!File.Exists(tokenFilePath))
            {
                return false;
            }

            var dpapiStore = new DpapiFileDataStore(App.TokenFolderPath);
            var token = await dpapiStore.GetAsync<TokenResponse>("user");
            return TokenHasScope(token?.Scope, NotebookScope);
        }
        catch
        {
            return false;
        }
    }

    public static bool TokenHasScope(string? grantedScopes, string requiredScope)
    {
        if (string.IsNullOrWhiteSpace(grantedScopes) || string.IsNullOrWhiteSpace(requiredScope))
        {
            return false;
        }

        return grantedScopes
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(s => string.Equals(s, requiredScope, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<string> GetAccountStatusStringAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var tokenFilePath = Path.Combine(App.TokenFolderPath, "dpapi_user.dat");
            if (!File.Exists(tokenFilePath))
            {
                return global::MeetingRecorder.Resources.GoogleDriveNotSignedIn;
            }

            ClientSecrets secrets;
            try
            {
                secrets = ResolveClientSecretsInternal();
            }
            catch
            {
                return global::MeetingRecorder.Resources.GoogleDriveSignedIn;
            }

            var dpapiStore = new DpapiFileDataStore(App.TokenFolderPath);
            using var flow = new GoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
            {
                ClientSecrets = secrets,
                DataStore = dpapiStore,
                Scopes = UnifiedScopes
            });

            var token = await flow.LoadTokenAsync("user", cancellationToken);
            if (token == null)
            {
                return global::MeetingRecorder.Resources.GoogleDriveNotSignedIn;
            }

            var credential = new UserCredential(flow, "user", token);
            if (credential.Token.IsStale)
            {
                bool refreshed = await credential.RefreshTokenAsync(cancellationToken);
                if (!refreshed)
                {
                    return global::MeetingRecorder.Resources.GoogleDriveSignedIn;
                }
            }

            using var driveService = new DriveService(new BaseClientService.Initializer
            {
                HttpClientInitializer = credential,
                ApplicationName = "MeetingRecorder"
            });

            var aboutRequest = driveService.About.Get();
            aboutRequest.Fields = "user(emailAddress)";
            var about = await aboutRequest.ExecuteAsync(cancellationToken);
            if (about?.User?.EmailAddress != null)
            {
                return string.Format(global::MeetingRecorder.Resources.GoogleDriveSignedInAs, about.User.EmailAddress);
            }

            return global::MeetingRecorder.Resources.GoogleDriveSignedIn;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to get Google account status: {ex.Message}");
            var tokenFilePath = Path.Combine(App.TokenFolderPath, "dpapi_user.dat");
            if (File.Exists(tokenFilePath))
            {
                return global::MeetingRecorder.Resources.GoogleDriveSignedIn;
            }

            return global::MeetingRecorder.Resources.GoogleDriveNotSignedIn;
        }
    }

    public void CancelLogin()
    {
        lock (_loginCtsLock)
        {
            try
            {
                _activeLoginCts?.Cancel();
            }
            catch (ObjectDisposedException) { }
        }
    }

    public async Task<string> LoginAsync(string clientId, string clientSecret, CancellationToken cancellationToken = default)
    {
        var secrets = ResolveClientSecretsInternal(clientId, clientSecret);
        var dpapiStore = new DpapiFileDataStore(App.TokenFolderPath);

        // Supersede any previously abandoned browser login attempt so clicking
        // Sign In again immediately tears down the old loopback listener and
        // opens a fresh browser window.
        var loginCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        loginCts.CancelAfter(TimeSpan.FromMinutes(5));

        CancellationTokenSource? previousCts;
        lock (_loginCtsLock)
        {
            previousCts = _activeLoginCts;
            _activeLoginCts = loginCts;
        }

        if (previousCts != null)
        {
            try { previousCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        try
        {
            // Clear any prior stored token so GoogleWebAuthorizationBroker always opens
            // interactive consent and grants all UnifiedScopes (Drive + Notebook).
            await dpapiStore.DeleteAsync<TokenResponse>("user");

            var credential = await GoogleWebAuthorizationBroker.AuthorizeAsync(
                secrets,
                UnifiedScopes,
                "user",
                loginCts.Token,
                dpapiStore);

            CredentialsReset?.Invoke(this, EventArgs.Empty);

            using var driveService = new DriveService(new BaseClientService.Initializer
            {
                HttpClientInitializer = credential,
                ApplicationName = "MeetingRecorder"
            });

            var aboutRequest = driveService.About.Get();
            aboutRequest.Fields = "user(emailAddress)";
            var about = await aboutRequest.ExecuteAsync(loginCts.Token);
            if (about?.User?.EmailAddress != null)
            {
                return string.Format(global::MeetingRecorder.Resources.GoogleDriveSignedInAs, about.User.EmailAddress);
            }

            return global::MeetingRecorder.Resources.GoogleDriveSignedIn;
        }
        finally
        {
            lock (_loginCtsLock)
            {
                if (ReferenceEquals(_activeLoginCts, loginCts))
                {
                    _activeLoginCts = null;
                }
            }
            loginCts.Dispose();
        }
    }

    public Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        var tokenDir = App.TokenFolderPath;
        if (Directory.Exists(tokenDir))
        {
            foreach (var file in Directory.GetFiles(tokenDir, "dpapi_*.dat"))
            {
                try { File.Delete(file); }
                catch { /* best-effort */ }
            }
        }

        ResetCredentials();
        return Task.CompletedTask;
    }

    public void ResetCredentials()
    {
        CredentialsReset?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelLogin();
        _authSemaphore.Dispose();
    }
}
