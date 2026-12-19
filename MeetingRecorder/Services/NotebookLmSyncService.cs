using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using MeetingRecorder.Models;

namespace MeetingRecorder.Services;

public sealed class NotebookLmSyncService : INotebookLmSyncService, IDisposable
{
    public const string ApiBaseUrl = "https://notebook.googleapis.com/v1";
    public const string UploadBaseUrl = "https://notebook.googleapis.com/upload/v1";
    public const long MaxUploadSizeBytes = 200L * 1024 * 1024; // 200 MiB API limit
    public const long ResumableUploadThresholdBytes = 5L * 1024 * 1024; // 5 MiB

    private readonly AppSettings _settings;
    private readonly IGoogleAuthService _authService;
    private readonly HttpClient _httpClient;
    private readonly IDateTimeProvider _dateTimeProvider;
    private readonly bool _ownsAuthService;
    private readonly bool _ownsHttpClient;
    private readonly bool _persistCacheToDisk;
    private readonly TimeSpan _retryBaseDelay;
    private readonly long _resumableThresholdBytes;

    private readonly Channel<string> _uploadChannel;
    private readonly CancellationTokenSource _cts;
    private readonly SemaphoreSlim _notebookSemaphore = new(1, 1);
    private readonly Dictionary<string, string> _notebookCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Task _queueTask;
    private volatile bool _disposed;

    public event EventHandler<string>? UploadFailed;
    public event EventHandler<UploadFailedEventArgs>? UploadFileFailed;
    public event EventHandler<string>? UploadCompleted;
    public event EventHandler<string>? UploadEnqueued;

    public bool IsOrganizing => false;
    public string OrganizeStatusText => string.Empty;
    public int OrganizeProgressValue => 0;
    public event EventHandler<OrganizeProgressEventArgs>? OrganizeProgressChanged
    {
        add { }
        remove { }
    }

    public NotebookLmSyncService(
        AppSettings settings,
        IGoogleAuthService? authService = null,
        HttpClient? httpClient = null,
        IDateTimeProvider? dateTimeProvider = null,
        TimeSpan? retryBaseDelay = null,
        long? resumableThresholdBytes = null,
        bool persistCacheToDisk = true)
    {
        _settings = settings;
        _dateTimeProvider = dateTimeProvider ?? new SystemDateTimeProvider();
        _retryBaseDelay = retryBaseDelay ?? TimeSpan.FromSeconds(2);
        _resumableThresholdBytes = resumableThresholdBytes ?? ResumableUploadThresholdBytes;
        _persistCacheToDisk = persistCacheToDisk;

        if (authService != null)
        {
            _authService = authService;
            _ownsAuthService = false;
        }
        else
        {
            _authService = new GoogleAuthService(settings);
            _ownsAuthService = true;
        }

        if (httpClient != null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = new HttpClient
            {
                Timeout = TimeSpan.FromMinutes(10)
            };
            _ownsHttpClient = true;
        }

        // Seed in-memory notebook cache from persisted settings
        lock (_settings.SyncRoot)
        {
            if (_settings.NotebookLmNotebookCache != null)
            {
                foreach (var kvp in _settings.NotebookLmNotebookCache)
                {
                    if (!string.IsNullOrWhiteSpace(kvp.Key) && !string.IsNullOrWhiteSpace(kvp.Value))
                    {
                        _notebookCache[kvp.Key] = kvp.Value;
                    }
                }
            }
        }

        _authService.CredentialsReset += OnCredentialsReset;

        _uploadChannel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        _cts = new CancellationTokenSource();

        _queueTask = Task.Run(() => ProcessQueueAsync(_cts.Token));
    }

    private void OnCredentialsReset(object? sender, EventArgs e)
    {
        ClearNotebookCache();
    }

    public void ClearNotebookCache()
    {
        if (_disposed) return;
        try
        {
            _notebookSemaphore.Wait();
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        try
        {
            if (_disposed) return;
            _notebookCache.Clear();
            lock (_settings.SyncRoot)
            {
                if (_settings.NotebookLmNotebookCache.Count > 0)
                {
                    _settings.NotebookLmNotebookCache.Clear();
                    if (_persistCacheToDisk)
                    {
                        App.SaveSettings(_settings);
                    }
                }
            }
        }
        finally
        {
            _notebookSemaphore.Release();
        }
    }

    public void EnqueueUpload(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        _uploadChannel.Writer.TryWrite(filePath);
        UploadEnqueued?.Invoke(this, filePath);
    }

    public void StartOrganizeExistingFiles()
    {
        // Gemini Notebook does not organize historical files like Drive
    }

    /// <summary>
    /// Resolves the notebook name using the configured pattern and date/time.
    /// Token replacement ({Year}, {Month}, {Day}) is case-insensitive.
    /// </summary>
    public static string ResolveNotebookName(string pattern, DateTime dateTime)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            pattern = "Meetings {Year}{Month}";
        }

        return pattern
            .Replace("{Year}", dateTime.ToString("yyyy"), StringComparison.OrdinalIgnoreCase)
            .Replace("{Month}", dateTime.ToString("MM"), StringComparison.OrdinalIgnoreCase)
            .Replace("{Day}", dateTime.ToString("dd"), StringComparison.OrdinalIgnoreCase)
            .Trim();
    }

    public static string GetMimeType(string filePath)
    {
        return Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".md" => "text/markdown",
            ".txt" => "text/plain",
            _ => "application/octet-stream"
        };
    }

    private async Task ProcessQueueAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await _uploadChannel.Reader.WaitToReadAsync(cancellationToken))
            {
                while (_uploadChannel.Reader.TryRead(out var filePath))
                {
                    if (cancellationToken.IsCancellationRequested) return;

                    if (!File.Exists(filePath))
                    {
                        Debug.WriteLine($"[NotebookLmSyncService] File not found: {filePath}");
                        continue;
                    }

                    try
                    {
                        await UploadFileWithRetryAsync(filePath, cancellationToken);
                        UploadCompleted?.Invoke(this, filePath);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[NotebookLmSyncService] Upload failed for '{filePath}': {ex.Message}");
                        UploadFileFailed?.Invoke(this, new UploadFailedEventArgs(filePath, ex.Message));
                        UploadFailed?.Invoke(this, ex.Message);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on app shutdown
        }
    }

    private async Task UploadFileWithRetryAsync(string filePath, CancellationToken cancellationToken)
    {
        var fileInfo = new FileInfo(filePath);
        if (fileInfo.Length > MaxUploadSizeBytes)
        {
            double sizeMb = fileInfo.Length / (1024.0 * 1024.0);
            throw new InvalidOperationException(
                $"File '{fileInfo.Name}' is {sizeMb:F1} MiB, which exceeds the Gemini Notebook API limit of 200 MiB.");
        }

        if (!await _authService.IsSignedInAsync(cancellationToken))
        {
            throw new InvalidOperationException(
                "Gemini Notebook upload skipped: not signed in to Google. Please sign in from Settings.");
        }

        const int maxAttempts = 3;
        var delay = _retryBaseDelay;
        var notebookTitle = ResolveNotebookName(_settings.NotebookLmNotebookPattern, _dateTimeProvider.Now);

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                var accessToken = await _authService.GetAccessTokenAsync(cancellationToken);
                var notebookResourceName = await GetOrCreateNotebookAsync(notebookTitle, accessToken, cancellationToken);

                try
                {
                    await UploadSourceAsync(notebookResourceName, filePath, fileInfo.Length, accessToken, cancellationToken);
                }
                catch (NotebookApiException apiEx) when (apiEx.StatusCode == HttpStatusCode.NotFound)
                {
                    // Cached notebook may have been deleted remotely; evict and retry once immediately.
                    Debug.WriteLine($"[NotebookLmSyncService] Notebook '{notebookResourceName}' returned 404. Evicting cache and re-resolving.");
                    await EvictCachedNotebookAsync(notebookTitle, cancellationToken);
                    notebookResourceName = await GetOrCreateNotebookAsync(notebookTitle, accessToken, cancellationToken);
                    await UploadSourceAsync(notebookResourceName, filePath, fileInfo.Length, accessToken, cancellationToken);
                }

                Debug.WriteLine($"[NotebookLmSyncService] Successfully uploaded '{filePath}' to '{notebookTitle}' ({notebookResourceName})");
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (NotebookApiException apiEx) when (!apiEx.IsRetryable)
            {
                throw new InvalidOperationException(apiEx.Message, apiEx);
            }
            catch (NotebookApiException apiEx)
            {
                Debug.WriteLine($"[NotebookLmSyncService] Attempt {attempt} failed for '{filePath}': {apiEx.Message}");
                if (attempt == maxAttempts)
                {
                    throw new InvalidOperationException(apiEx.Message, apiEx);
                }

                var wait = apiEx.RetryAfter ?? delay;
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, cancellationToken);
                }
                delay = TimeSpan.FromMilliseconds(delay.TotalMilliseconds * 2);
            }
            catch (HttpRequestException ex)
            {
                Debug.WriteLine($"[NotebookLmSyncService] Attempt {attempt} network error for '{filePath}': {ex.Message}");
                if (attempt == maxAttempts)
                {
                    throw;
                }

                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken);
                }
                delay = TimeSpan.FromMilliseconds(delay.TotalMilliseconds * 2);
            }
        }
    }

    internal async Task<string> GetOrCreateNotebookAsync(string notebookTitle, string accessToken, CancellationToken cancellationToken)
    {
        await _notebookSemaphore.WaitAsync(cancellationToken);
        try
        {
            if (_notebookCache.TryGetValue(notebookTitle, out var cachedName) && !string.IsNullOrWhiteSpace(cachedName))
            {
                return cachedName;
            }

            // 1. Paginate through existing notebooks via GET /v1/notebooks
            var foundNotebooks = new List<(string Name, string DisplayName)>();
            string? pageToken = null;
            do
            {
                var url = $"{ApiBaseUrl}/notebooks?pageSize=100";
                if (!string.IsNullOrWhiteSpace(pageToken))
                {
                    url += $"&pageToken={Uri.EscapeDataString(pageToken)}";
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

                using var response = await _httpClient.SendAsync(request, cancellationToken);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                EnsureSuccessResponse(response, body, "list notebooks");

                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("notebooks", out var notebooksElem) &&
                    notebooksElem.ValueKind == JsonValueKind.Array)
                {
                    foreach (var nb in notebooksElem.EnumerateArray())
                    {
                        var name = nb.TryGetProperty("name", out var nProp) ? nProp.GetString() : null;
                        var displayName = nb.TryGetProperty("displayName", out var dProp) ? dProp.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(displayName))
                        {
                            foundNotebooks.Add((name, displayName));
                        }
                    }
                }

                pageToken = doc.RootElement.TryGetProperty("nextPageToken", out var nextProp)
                    ? nextProp.GetString()
                    : null;
            } while (!string.IsNullOrWhiteSpace(pageToken));

            var match = foundNotebooks.FirstOrDefault(n => string.Equals(n.DisplayName, notebookTitle, StringComparison.Ordinal));
            if (string.IsNullOrWhiteSpace(match.Name))
            {
                match = foundNotebooks.FirstOrDefault(n => string.Equals(n.DisplayName, notebookTitle, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(match.Name))
            {
                SaveCachedNotebookLocked(notebookTitle, match.Name);
                return match.Name;
            }

            // 2. Create a new notebook via POST /v1/notebooks
            var payload = JsonSerializer.Serialize(new { displayName = notebookTitle });
            using var createRequest = new HttpRequestMessage(HttpMethod.Post, $"{ApiBaseUrl}/notebooks")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            createRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            using var createResponse = await _httpClient.SendAsync(createRequest, cancellationToken);
            var createBody = await createResponse.Content.ReadAsStringAsync(cancellationToken);
            EnsureSuccessResponse(createResponse, createBody, $"create notebook '{notebookTitle}'");

            using var createDoc = JsonDocument.Parse(createBody);
            if (createDoc.RootElement.TryGetProperty("name", out var createdNameProp) &&
                !string.IsNullOrWhiteSpace(createdNameProp.GetString()))
            {
                var createdName = createdNameProp.GetString()!;
                SaveCachedNotebookLocked(notebookTitle, createdName);
                return createdName;
            }

            throw new InvalidOperationException($"Gemini Notebook API did not return a resource name when creating '{notebookTitle}'.");
        }
        finally
        {
            _notebookSemaphore.Release();
        }
    }

    private void SaveCachedNotebookLocked(string notebookTitle, string resourceName)
    {
        _notebookCache[notebookTitle] = resourceName;
        lock (_settings.SyncRoot)
        {
            _settings.NotebookLmNotebookCache[notebookTitle] = resourceName;
            if (_persistCacheToDisk)
            {
                App.SaveSettings(_settings);
            }
        }
    }

    private async Task EvictCachedNotebookAsync(string notebookTitle, CancellationToken cancellationToken)
    {
        await _notebookSemaphore.WaitAsync(cancellationToken);
        try
        {
            _notebookCache.Remove(notebookTitle);
            lock (_settings.SyncRoot)
            {
                if (_settings.NotebookLmNotebookCache.Remove(notebookTitle) && _persistCacheToDisk)
                {
                    App.SaveSettings(_settings);
                }
            }
        }
        finally
        {
            _notebookSemaphore.Release();
        }
    }

    private async Task UploadSourceAsync(
        string notebookResourceName,
        string filePath,
        long fileLength,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var displayName = Path.GetFileName(filePath);
        var mimeType = GetMimeType(filePath);

        if (fileLength > _resumableThresholdBytes)
        {
            await UploadResumableAsync(notebookResourceName, filePath, displayName, mimeType, fileLength, accessToken, cancellationToken);
        }
        else
        {
            await UploadSimpleMediaAsync(notebookResourceName, filePath, displayName, mimeType, fileLength, accessToken, cancellationToken);
        }
    }

    private async Task UploadSimpleMediaAsync(
        string notebookResourceName,
        string filePath,
        string displayName,
        string mimeType,
        long fileLength,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var url = $"{UploadBaseUrl}/{notebookResourceName}/sources:upload?uploadType=media&source.displayName={Uri.EscapeDataString(displayName)}";

        await using var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var content = new StreamContent(fileStream);
        content.Headers.ContentType = new MediaTypeHeaderValue(mimeType);
        content.Headers.ContentLength = fileLength;

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = content
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        EnsureSuccessResponse(response, body, $"upload '{displayName}'");
    }

    private async Task UploadResumableAsync(
        string notebookResourceName,
        string filePath,
        string displayName,
        string mimeType,
        long fileLength,
        string accessToken,
        CancellationToken cancellationToken)
    {
        // Step 1: Initiate resumable upload session
        var initUrl = $"{UploadBaseUrl}/{notebookResourceName}/sources:upload?uploadType=resumable";
        var metadataJson = JsonSerializer.Serialize(new { source = new { displayName } });

        using var initRequest = new HttpRequestMessage(HttpMethod.Post, initUrl)
        {
            Content = new StringContent(metadataJson, Encoding.UTF8, "application/json")
        };
        initRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        initRequest.Headers.Add("X-Goog-Upload-Protocol", "resumable");
        initRequest.Headers.Add("X-Goog-Upload-Command", "start");
        initRequest.Headers.Add("X-Goog-Upload-Header-Content-Length", fileLength.ToString());
        initRequest.Headers.Add("X-Goog-Upload-Header-Content-Type", mimeType);

        using var initResponse = await _httpClient.SendAsync(initRequest, cancellationToken);
        var initBody = await initResponse.Content.ReadAsStringAsync(cancellationToken);
        EnsureSuccessResponse(initResponse, initBody, $"initiate resumable upload for '{displayName}'");

        string? uploadUrl = null;
        if (initResponse.Headers.TryGetValues("X-Goog-Upload-URL", out var uploadUrls))
        {
            uploadUrl = uploadUrls.FirstOrDefault();
        }
        uploadUrl ??= initResponse.Headers.Location?.ToString();

        if (string.IsNullOrWhiteSpace(uploadUrl))
        {
            throw new InvalidOperationException(
                $"Resumable upload initiation for '{displayName}' did not return an X-Goog-Upload-URL header.");
        }

        // Step 2: Upload binary payload to the session URL
        await using var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var uploadContent = new StreamContent(fileStream);
        uploadContent.Headers.ContentType = new MediaTypeHeaderValue(mimeType);
        uploadContent.Headers.ContentLength = fileLength;

        using var uploadRequest = new HttpRequestMessage(HttpMethod.Put, uploadUrl)
        {
            Content = uploadContent
        };
        uploadRequest.Headers.Add("X-Goog-Upload-Command", "upload, finalize");
        uploadRequest.Headers.Add("X-Goog-Upload-Offset", "0");

        using var uploadResponse = await _httpClient.SendAsync(uploadRequest, cancellationToken);
        var uploadBody = await uploadResponse.Content.ReadAsStringAsync(cancellationToken);
        EnsureSuccessResponse(uploadResponse, uploadBody, $"upload binary payload for '{displayName}'");
    }

    private static void EnsureSuccessResponse(HttpResponseMessage response, string responseBody, string operation)
    {
        if (response.IsSuccessStatusCode) return;

        var statusCode = response.StatusCode;
        TimeSpan? retryAfter = null;
        if (response.Headers.RetryAfter?.Delta is { } delta)
        {
            retryAfter = delta;
        }
        else if (response.Headers.RetryAfter?.Date is { } date)
        {
            var diff = date - DateTimeOffset.UtcNow;
            if (diff > TimeSpan.Zero) retryAfter = diff;
        }

        bool isRetryable = statusCode == HttpStatusCode.TooManyRequests || (int)statusCode >= 500;

        string message = statusCode switch
        {
            HttpStatusCode.Unauthorized =>
                $"Gemini Notebook API authentication failed (401) while trying to {operation}. Please re-sign in from Settings.",
            HttpStatusCode.Forbidden =>
                $"Gemini Notebook API access denied (403) while trying to {operation}. Please re-sign in from Settings to grant Gemini Notebook permissions, and ensure you are using a personal Google account (Workspace accounts are not yet supported in Public Preview). Details: {Truncate(responseBody)}",
            HttpStatusCode.TooManyRequests =>
                $"Gemini Notebook API rate limit exceeded (429) while trying to {operation}. Details: {Truncate(responseBody)}",
            _ =>
                $"Gemini Notebook API error ({(int)statusCode} {statusCode}) while trying to {operation}: {Truncate(responseBody)}"
        };

        throw new NotebookApiException(statusCode, message, isRetryable, retryAfter);
    }

    private static string Truncate(string? text, int maxLength = 300)
    {
        if (string.IsNullOrWhiteSpace(text)) return "(empty response)";
        var trimmed = text.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength] + "...";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _authService.CredentialsReset -= OnCredentialsReset;
        _uploadChannel.Writer.TryComplete();

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException) { }

        try
        {
            _queueTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch { /* best effort on shutdown */ }

        _cts.Dispose();
        _notebookSemaphore.Dispose();

        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }

        if (_ownsAuthService && _authService is IDisposable disposableAuth)
        {
            disposableAuth.Dispose();
        }
    }

    private sealed class NotebookApiException : Exception
    {
        public HttpStatusCode StatusCode { get; }
        public bool IsRetryable { get; }
        public TimeSpan? RetryAfter { get; }

        public NotebookApiException(HttpStatusCode statusCode, string message, bool isRetryable, TimeSpan? retryAfter = null)
            : base(message)
        {
            StatusCode = statusCode;
            IsRetryable = isRetryable;
            RetryAfter = retryAfter;
        }
    }
}
