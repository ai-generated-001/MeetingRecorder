using System;
using System.Threading;
using System.Threading.Tasks;
using Google.Apis.Auth.OAuth2;

namespace MeetingRecorder.Services;

/// <summary>
/// Unified Google OAuth 2.0 authentication service shared by Google Drive and NotebookLM.
/// </summary>
public interface IGoogleAuthService
{
    /// <summary>
    /// Raised whenever credentials are reset, signed out, or re-authenticated so
    /// dependent services can clear cached clients or resource IDs.
    /// </summary>
    event EventHandler? CredentialsReset;

    /// <summary>
    /// Returns true if OAuth Client ID and Secret are configured (BYOK or build-time injected).
    /// </summary>
    bool HasOAuthCredentials();

    /// <summary>
    /// Non-interactively loads and refreshes (if stale) the stored DPAPI-encrypted user credential.
    /// Throws <see cref="InvalidOperationException"/> if the user is not signed in or refresh fails.
    /// </summary>
    Task<UserCredential> GetValidCredentialAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Non-interactively retrieves a valid OAuth 2.0 Bearer access token for REST API calls.
    /// </summary>
    Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns true if a stored Google OAuth token exists on disk.
    /// </summary>
    Task<bool> IsSignedInAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns true if the stored Google OAuth token includes the Gemini Notebook (NotebookLM) scope.
    /// Used to detect pre-refactor Drive-only tokens that require re-signing in.
    /// </summary>
    Task<bool> HasNotebookScopeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks asynchronously if an authenticated token is stored on disk and retrieves user details.
    /// </summary>
    Task<string> GetAccountStatusStringAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Forces an interactive OAuth 2.0 login requesting both Google Drive and Gemini Notebook scopes.
    /// Any previously pending interactive login attempt is cancelled automatically.
    /// </summary>
    Task<string> LoginAsync(string clientId, string clientSecret, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels any currently pending interactive browser login attempt.
    /// </summary>
    void CancelLogin();

    /// <summary>
    /// Signs out by deleting stored DPAPI tokens and resetting cached credentials.
    /// </summary>
    Task LogoutAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Resets cached credentials and notifies dependent services to re-initialize on the next request.
    /// </summary>
    void ResetCredentials();
}
