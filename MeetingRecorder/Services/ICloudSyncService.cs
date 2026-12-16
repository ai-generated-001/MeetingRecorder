using System;
using System.Threading;
using System.Threading.Tasks;

namespace MeetingRecorder.Services;

public class OrganizeProgressEventArgs : EventArgs
{
    public bool IsOrganizing { get; }
    public string StatusText { get; }
    public int ProgressValue { get; }

    public OrganizeProgressEventArgs(bool isOrganizing, string statusText, int progressValue)
    {
        IsOrganizing = isOrganizing;
        StatusText = statusText;
        ProgressValue = progressValue;
    }
}

public class UploadFailedEventArgs : EventArgs
{
    public string FilePath { get; }
    public string ErrorMessage { get; }

    public UploadFailedEventArgs(string filePath, string errorMessage)
    {
        FilePath = filePath;
        ErrorMessage = errorMessage;
    }
}

public interface INotebookLmSyncService : ICloudSyncService
{
}

public interface ICloudSyncService
{
    void EnqueueUpload(string filePath);

    /// <summary>
    /// Raised when a file is accepted into the upload queue.
    /// The event argument is the absolute path to the file.
    /// </summary>
    event EventHandler<string>? UploadEnqueued;

    /// <summary>
    /// Raised on the thread-pool when a file permanently fails to upload
    /// (i.e. after all retry attempts are exhausted).
    /// The event argument is a short, user-readable error message.
    /// </summary>
    event EventHandler<string>? UploadFailed;

    /// <summary>
    /// Raised on the thread-pool when a file permanently fails to upload,
    /// including both the file path and the error message.
    /// </summary>
    event EventHandler<UploadFailedEventArgs>? UploadFileFailed;

    /// <summary>
    /// Raised on the thread-pool when a file is successfully uploaded.
    /// The event argument is the absolute path to the uploaded file.
    /// </summary>
    event EventHandler<string>? UploadCompleted;

    /// <summary>
    /// Gets whether a file organization task is currently running in the background.
    /// </summary>
    bool IsOrganizing { get; }

    /// <summary>
    /// Gets the current status message of the organization task.
    /// </summary>
    string OrganizeStatusText { get; }

    /// <summary>
    /// Gets the current progress value (0 to 100) of the organization task.
    /// </summary>
    int OrganizeProgressValue { get; }

    /// <summary>
    /// Raised when the progress of the organization task changes.
    /// </summary>
    event EventHandler<OrganizeProgressEventArgs>? OrganizeProgressChanged;

    /// <summary>
    /// Starts the background process to organize existing files.
    /// </summary>
    void StartOrganizeExistingFiles();
}
