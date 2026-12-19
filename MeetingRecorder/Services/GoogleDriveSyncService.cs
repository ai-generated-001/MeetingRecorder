using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Collections.Generic;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using MeetingRecorder.Models;

namespace MeetingRecorder.Services;

public sealed class GoogleDriveSyncService : ICloudSyncService, IGoogleDriveAccountService, IDisposable
{
    private readonly AppSettings _settings;
    private readonly IGoogleAuthService _authService;
    private readonly bool _ownsAuthService;
    private readonly Channel<string> _uploadChannel;
    private readonly CancellationTokenSource _cts;
    private readonly SemaphoreSlim _authSemaphore = new(1, 1);
    private readonly SemaphoreSlim _folderSemaphore = new(1, 1);
    private readonly Task _queueTask;
    private volatile DriveService? _driveService;
    private string? _targetFolderId;
    private int _isOrganizingFlag;
    private volatile bool _disposed;

    /// <inheritdoc />
    public event EventHandler<string>? UploadFailed;

    /// <inheritdoc />
    public event EventHandler<UploadFailedEventArgs>? UploadFileFailed;

    /// <inheritdoc />
    public event EventHandler<string>? UploadCompleted;

    /// <inheritdoc />
    public event EventHandler<string>? UploadEnqueued;

    public GoogleDriveSyncService(AppSettings settings, IGoogleAuthService? authService = null)
    {
        _settings = settings;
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
        _authService.CredentialsReset += OnAuthCredentialsReset;

        _uploadChannel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        _cts = new CancellationTokenSource();

        // Start processing queue in background
        _queueTask = Task.Run(() => ProcessQueueAsync(_cts.Token));
    }

    private void OnAuthCredentialsReset(object? sender, EventArgs e)
    {
        ClearCachedDriveService();
    }

    private void ClearCachedDriveService()
    {
        if (_disposed) return;
        try
        {
            _authSemaphore.Wait();
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        try
        {
            if (_disposed) return;
            _driveService?.Dispose();
            _driveService = null;
            _targetFolderId = null;
        }
        finally
        {
            _authSemaphore.Release();
        }
    }

    /// <summary>
    /// Clears the cached DriveService so the next upload re-authenticates.
    /// Call this after the user changes their OAuth credentials.
    /// </summary>
    public void ResetCredentials()
    {
        ClearCachedDriveService();
    }

    public void EnqueueUpload(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        _uploadChannel.Writer.TryWrite(filePath);
        UploadEnqueued?.Invoke(this, filePath);
    }

    private async Task ProcessQueueAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await _uploadChannel.Reader.WaitToReadAsync(cancellationToken))
            {
                while (_uploadChannel.Reader.TryRead(out var filePath))
                {
                    try
                    {
                        if (cancellationToken.IsCancellationRequested) return;

                        if (!File.Exists(filePath))
                        {
                            System.Diagnostics.Debug.WriteLine($"File not found, skipping sync: {filePath}");
                            continue;
                        }

                        await UploadFileWithRetryAsync(filePath, cancellationToken);
                        UploadCompleted?.Invoke(this, filePath);
                    }
                    catch (OperationCanceledException)
                    {
                        // Cancellation is expected on app shutdown — do not report as a failure.
                        return;
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Failed to upload file '{filePath}': {ex}");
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
        int maxAttempts = 3;
        int delayMs = 2000;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                var service = await GetDriveServiceAsync(cancellationToken);
                var parentFolderId = await GetOrCreateFolderIdAsync(service, cancellationToken);

                DateTime fileTime;
                try
                {
                    fileTime = File.Exists(filePath) ? File.GetLastWriteTime(filePath) : DateTime.Now;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Failed to get file write time for '{filePath}': {ex.Message}");
                    fileTime = DateTime.Now;
                }

                string monthFolderName = fileTime.ToString("yyyyMM");
                var (targetFolderId, _) = await GetOrCreateSingleFolderAsync(service, monthFolderName, parentFolderId, cancellationToken);

                var fileMetadata = new Google.Apis.Drive.v3.Data.File
                {
                    Name = Path.GetFileName(filePath),
                    Parents = new List<string> { targetFolderId }
                };

                string mimeType = Path.GetExtension(filePath).ToLowerInvariant() switch
                {
                    ".mp3" => "audio/mpeg",
                    ".wav" => "audio/wav",
                    ".md" => "text/markdown",
                    _ => "application/octet-stream"
                };

                using (var uploadStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var uploadRequest = service.Files.Create(fileMetadata, uploadStream, mimeType);
                    uploadRequest.Fields = "id, name, webViewLink";
                    
                    var progress = await uploadRequest.UploadAsync(cancellationToken);
                    if (progress.Status == Google.Apis.Upload.UploadStatus.Failed)
                    {
                        throw progress.Exception ?? new InvalidOperationException($"Upload failed with status {progress.Status}");
                    }
                }

                System.Diagnostics.Debug.WriteLine($"Successfully uploaded to Google Drive: {filePath}");
                return;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Attempt {attempt} failed to upload '{filePath}': {ex.Message}");
                if (attempt == maxAttempts)
                {
                    throw;
                }
                await Task.Delay(delayMs, cancellationToken);
                delayMs *= 2;
            }
        }
    }

    private async Task<DriveService> GetDriveServiceAsync(CancellationToken cancellationToken)
    {
        if (_driveService != null) return _driveService;

        await _authSemaphore.WaitAsync(cancellationToken);
        try
        {
            if (_driveService != null) return _driveService;

            var credential = await _authService.GetValidCredentialAsync(cancellationToken);

            _driveService = new DriveService(new BaseClientService.Initializer
            {
                HttpClientInitializer = credential,
                ApplicationName = "MeetingRecorder"
            });

            return _driveService;
        }
        finally
        {
            _authSemaphore.Release();
        }
    }

    private async Task<string> GetOrCreateFolderIdAsync(DriveService service, CancellationToken cancellationToken)
    {
        await _folderSemaphore.WaitAsync(cancellationToken);
        try
        {
            // Try the in-memory cache first, then fall back to the persisted ID from settings.
            var candidateId = _targetFolderId
                ?? (string.IsNullOrWhiteSpace(_settings.GoogleDriveFolderId) ? null : _settings.GoogleDriveFolderId);

            if (candidateId != null)
            {
                try
                {
                    var getRequest = service.Files.Get(candidateId);
                    getRequest.Fields = "id, trashed";
                    var folderFile = await getRequest.ExecuteAsync(cancellationToken);
                    if (folderFile != null && folderFile.Trashed != true)
                    {
                        _targetFolderId = candidateId;
                        return _targetFolderId;
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Cached target folder ID {candidateId} no longer valid or trashed: {ex.Message}");
                }
                _targetFolderId = null;
            }

            // Support nested paths like "Work/Meetings" — walk or create each segment.
            var rawPath = string.IsNullOrWhiteSpace(_settings.GoogleDriveFolderPath)
                ? "Meeting_Auto_Sync"
                : _settings.GoogleDriveFolderPath.Trim();

            var segments = rawPath.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (segments.Length == 0) segments = new[] { "Meeting_Auto_Sync" };

            string? parentId = null; // null means root ("My Drive")
            var resolvedSegments = new List<string>();
            foreach (var segment in segments)
            {
                var (folderId, resolvedName) = await GetOrCreateSingleFolderAsync(service, segment, parentId, cancellationToken);
                parentId = folderId;
                resolvedSegments.Add(resolvedName);
            }

            _targetFolderId = parentId!;

            // Persist the resolved folder ID and path so subsequent app restarts
            // can skip the files.list query and avoid creating duplicates.
            bool settingsChanged = false;
            var resolvedPath = string.Join("/", resolvedSegments);
            lock (_settings.SyncRoot)
            {
                if (_settings.GoogleDriveFolderPath != resolvedPath)
                {
                    _settings.GoogleDriveFolderPath = resolvedPath;
                    settingsChanged = true;
                }
                if (_settings.GoogleDriveFolderId != _targetFolderId)
                {
                    _settings.GoogleDriveFolderId = _targetFolderId;
                    settingsChanged = true;
                }
                if (settingsChanged)
                {
                    MeetingRecorder.App.SaveSettings(_settings);
                }
            }

            return _targetFolderId;
        }
        finally
        {
            _folderSemaphore.Release();
        }
    }

    private static string EscapeQueryString(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        return value.Replace("\\", "\\\\").Replace("'", "\\'");
    }

    private async Task<(string FolderId, string FolderName)> GetOrCreateSingleFolderAsync(
        DriveService service,
        string folderName,
        string? parentId,
        CancellationToken cancellationToken)
    {
        var folders = new List<Google.Apis.Drive.v3.Data.File>();
        string? pageToken = null;
        do
        {
            var listRequest = service.Files.List();
            var parentClause = parentId == null
                ? "'root' in parents"
                : $"'{parentId}' in parents";
            listRequest.Q = $"mimeType = 'application/vnd.google-apps.folder' and {parentClause} and name = '{EscapeQueryString(folderName)}' and trashed = false";
            listRequest.Fields = "nextPageToken, files(id, name, createdTime)";
            listRequest.Spaces = "drive";
            // Return oldest first so we consistently pick the original folder
            // if duplicates were previously created.
            listRequest.OrderBy = "createdTime";
            listRequest.PageToken = pageToken;
            listRequest.PageSize = 100;

            var response = await listRequest.ExecuteAsync(cancellationToken);
            if (response.Files != null)
            {
                folders.AddRange(response.Files);
            }
            pageToken = response.NextPageToken;
        } while (pageToken != null);

        // The Drive API query is case-insensitive, so we must do an exact
        // case-sensitive match client-side to avoid picking a wrong folder.
        // Fall back to case-insensitive match if no exact match is found,
        // since the user likely intended the existing folder.
        var existingFolder = folders.FirstOrDefault(f =>
            string.Equals(f.Name, folderName, StringComparison.Ordinal))
            ?? folders.FirstOrDefault(f =>
            string.Equals(f.Name, folderName, StringComparison.OrdinalIgnoreCase));

        if (existingFolder != null)
        {
            return (existingFolder.Id, existingFolder.Name);
        }

        var folderMetadata = new Google.Apis.Drive.v3.Data.File
        {
            Name = folderName,
            MimeType = "application/vnd.google-apps.folder",
            Parents = parentId == null ? null : new List<string> { parentId }
        };

        var createRequest = service.Files.Create(folderMetadata);
        createRequest.Fields = "id";
        var createdFolder = await createRequest.ExecuteAsync(cancellationToken);
        return (createdFolder.Id, folderName);
    }

    public Task<string> GetAccountStatusStringAsync(CancellationToken cancellationToken = default)
    {
        return _authService.GetAccountStatusStringAsync(cancellationToken);
    }

    public async Task<string> LoginAsync(string clientId, string clientSecret, CancellationToken cancellationToken)
    {
        ClearCachedDriveService();
        return await _authService.LoginAsync(clientId, clientSecret, cancellationToken);
    }

    public bool IsOrganizing { get; private set; }
    public string OrganizeStatusText { get; private set; } = "";
    public int OrganizeProgressValue { get; private set; }

    public event EventHandler<OrganizeProgressEventArgs>? OrganizeProgressChanged;

    private void ReportProgress(bool isOrganizing, string statusText, int progressValue)
    {
        IsOrganizing = isOrganizing;
        Interlocked.Exchange(ref _isOrganizingFlag, isOrganizing ? 1 : 0);
        OrganizeStatusText = statusText;
        OrganizeProgressValue = progressValue;
        OrganizeProgressChanged?.Invoke(this, new OrganizeProgressEventArgs(isOrganizing, statusText, progressValue));
    }

    private void ScheduleClearOrganizeStatus(CancellationToken token)
    {
        _ = Task.Delay(5000, token).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && !_disposed && !IsOrganizing)
            {
                ReportProgress(false, "", 0);
            }
        }, TaskScheduler.Default);
    }

    /// <inheritdoc />
    public void StartOrganizeExistingFiles()
    {
        if (Interlocked.CompareExchange(ref _isOrganizingFlag, 1, 0) != 0) return;

        CancellationToken token;
        try
        {
            token = _cts.Token;
        }
        catch (ObjectDisposedException)
        {
            Interlocked.Exchange(ref _isOrganizingFlag, 0);
            return;
        }

        // Start background organization task
        _ = Task.Run(async () =>
        {
            try
            {
                ReportProgress(true, "Connecting to Google Drive...", 0);
                var service = await GetDriveServiceAsync(token);
                var parentFolderId = await GetOrCreateFolderIdAsync(service, token);

                ReportProgress(true, "Listing files...", 10);
                var filesToMove = new List<Google.Apis.Drive.v3.Data.File>();
                string? pageToken = null;
                do
                {
                    var listRequest = service.Files.List();
                    listRequest.Q = $"'{parentFolderId}' in parents and mimeType != 'application/vnd.google-apps.folder' and trashed = false";
                    listRequest.Fields = "nextPageToken, files(id, name, createdTime, parents, createdTimeDateTimeOffset)";
                    listRequest.Spaces = "drive";
                    listRequest.PageToken = pageToken;
                    listRequest.PageSize = 100;

                    var response = await listRequest.ExecuteAsync(token);
                    if (response.Files != null)
                    {
                        filesToMove.AddRange(response.Files);
                    }
                    pageToken = response.NextPageToken;
                } while (pageToken != null && !token.IsCancellationRequested);

                if (token.IsCancellationRequested)
                {
                    ReportProgress(false, "Cancelled", 0);
                    return;
                }

                int total = filesToMove.Count;
                if (total == 0)
                {
                    ReportProgress(false, "No files found directly under the sync folder to organize.", 100);
                    ScheduleClearOrganizeStatus(token);
                    return;
                }

                int movedCount = 0;
                for (int i = 0; i < total; i++)
                {
                    if (token.IsCancellationRequested)
                    {
                        ReportProgress(false, "Cancelled", 0);
                        return;
                    }

                    var file = filesToMove[i];
                    if (string.IsNullOrEmpty(file.Id)) continue;

                    DateTime fileTime = file.CreatedTimeDateTimeOffset?.DateTime ?? DateTime.Now;
                    string monthFolderName = fileTime.ToString("yyyyMM");

                    ReportProgress(true, $"Organizing '{file.Name}' ({movedCount + 1}/{total})...", (int)(10 + (double)i / total * 90));

                    // Get or create the subfolder under parentFolderId
                    var (targetFolderId, _) = await GetOrCreateSingleFolderAsync(service, monthFolderName, parentFolderId, token);

                    if (targetFolderId != parentFolderId)
                    {
                        var updateRequest = service.Files.Update(new Google.Apis.Drive.v3.Data.File(), file.Id);
                        updateRequest.AddParents = targetFolderId;
                        if (file.Parents != null && file.Parents.Count > 0)
                        {
                            updateRequest.RemoveParents = string.Join(",", file.Parents);
                        }
                        else
                        {
                            updateRequest.RemoveParents = parentFolderId;
                        }
                        updateRequest.Fields = "id, parents";
                        await updateRequest.ExecuteAsync(token);
                        movedCount++;
                    }
                }

                ReportProgress(false, string.Format(global::MeetingRecorder.Resources.OrganizeSuccess, movedCount), 100);
                ScheduleClearOrganizeStatus(token);
            }
            catch (OperationCanceledException)
            {
                ReportProgress(false, "Cancelled", 0);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to organize files in background: {ex.Message}");
                ReportProgress(false, string.Format(global::MeetingRecorder.Resources.OrganizeFailed, ex.Message), 0);
                ScheduleClearOrganizeStatus(token);
            }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _authService.CredentialsReset -= OnAuthCredentialsReset;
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
        _driveService?.Dispose();
        _driveService = null;
        _authSemaphore.Dispose();
        _folderSemaphore.Dispose();

        if (_ownsAuthService && _authService is IDisposable disposableAuth)
        {
            disposableAuth.Dispose();
        }
    }
}
