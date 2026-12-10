using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MeetingRecorder.Models;
using MeetingRecorder.Services;
using Moq;
using Xunit;

namespace MeetingRecorder.Tests;

public class NotebookLmSyncServiceTests : IDisposable
{
    private readonly string _tempDir;

    public NotebookLmSyncServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"MeetingRecorder_NlmTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    public void ResolveNotebookName_ReplacesYearAndMonth_CaseInsensitively()
    {
        var date = new DateTime(2026, 9, 15);
        NotebookLmSyncService.ResolveNotebookName("Meetings {Year}{Month}", date).Should().Be("Meetings 202609");
        NotebookLmSyncService.ResolveNotebookName("Meetings {year}{month}", date).Should().Be("Meetings 202609");
    }

    [Fact]
    public void ResolveNotebookName_EmptyPattern_UsesDefault()
    {
        var date = new DateTime(2026, 4, 2);
        var result = NotebookLmSyncService.ResolveNotebookName("", date);
        result.Should().Be("Meetings 202604");
    }

    [Fact]
    public void ResolveNotebookName_SupportsDayToken()
    {
        var date = new DateTime(2026, 12, 31);
        var result = NotebookLmSyncService.ResolveNotebookName("Sync_{Year}_{Month}_{Day}", date);
        result.Should().Be("Sync_2026_12_31");
    }

    [Theory]
    [InlineData("meeting.mp3", "audio/mpeg")]
    [InlineData("meeting.wav", "audio/wav")]
    [InlineData("transcript.md", "text/markdown")]
    [InlineData("notes.txt", "text/plain")]
    [InlineData("archive.bin", "application/octet-stream")]
    public void GetMimeType_MapsExtensionsCorrectly(string fileName, string expectedMime)
    {
        NotebookLmSyncService.GetMimeType(fileName).Should().Be(expectedMime);
    }

    [Fact]
    public void GoogleAuthService_ResolveCredentials_WithCustomCredentials_ReturnsCustom()
    {
        var settings = new AppSettings
        {
            GoogleClientId = "  test-client-id  ",
            GoogleClientSecret = "  test-secret  "
        };

        var (id, secret) = GoogleAuthService.ResolveCredentials(settings);
        id.Should().Be("test-client-id");
        secret.Should().Be("test-secret");
    }

    [Theory]
    [InlineData("https://www.googleapis.com/auth/drive.file https://www.googleapis.com/auth/notebook", true)]
    [InlineData("https://www.googleapis.com/auth/notebook", true)]
    [InlineData("https://www.googleapis.com/auth/drive.file", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void GoogleAuthService_TokenHasScope_DetectsNotebookScope(string? grantedScopes, bool expected)
    {
        GoogleAuthService.TokenHasScope(grantedScopes, GoogleAuthService.NotebookScope)
            .Should().Be(expected);
    }

    [Fact]
    public async Task Upload_ExistingNotebookAcrossPages_UsesSimpleMediaUploadAndCachesId()
    {
        var filePath = CreateTempFile("standup.mp3", new byte[128]);
        var requests = new List<(HttpMethod Method, string Url, string? AuthHeader)>();

        var handler = new FakeHttpMessageHandler((req, _) =>
        {
            requests.Add((req.Method, req.RequestUri!.ToString(), req.Headers.Authorization?.ToString()));

            if (req.Method == HttpMethod.Get && req.RequestUri.ToString().Contains("/v1/notebooks") && !req.RequestUri.ToString().Contains("pageToken=page2"))
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    notebooks = new[] { new { name = "notebooks/other", displayName = "Other Notebook" } },
                    nextPageToken = "page2"
                });
            }

            if (req.Method == HttpMethod.Get && req.RequestUri.ToString().Contains("pageToken=page2"))
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    notebooks = new[] { new { name = "notebooks/nb-2026-12", displayName = "Meetings 2026-12" } }
                });
            }

            if (req.Method == HttpMethod.Post && req.RequestUri.ToString().Contains("/upload/v1/notebooks/nb-2026-12/sources:upload?uploadType=media"))
            {
                var expectedMime = req.RequestUri.ToString().Contains("standup.md") ? "text/markdown" : "audio/mpeg";
                req.Content!.Headers.ContentType!.MediaType.Should().Be(expectedMime);
                return JsonResponse(HttpStatusCode.OK, new { name = "notebooks/nb-2026-12/sources/src-1" });
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        });

        var settings = new AppSettings { NotebookLmNotebookPattern = "Meetings {Year}-{Month}" };
        var authMock = CreateSignedInAuthMock("test-token");
        var dtMock = new Mock<IDateTimeProvider>();
        dtMock.Setup(d => d.Now).Returns(new DateTime(2026, 12, 10));

        using var httpClient = new HttpClient(handler);
        using var service = new NotebookLmSyncService(
            settings,
            authMock.Object,
            httpClient,
            dtMock.Object,
            retryBaseDelay: TimeSpan.Zero,
            persistCacheToDisk: false);

        var completedTcs = new TaskCompletionSource<string>();
        service.UploadCompleted += (_, path) => completedTcs.TrySetResult(path);
        service.UploadFailed += (_, err) => completedTcs.TrySetException(new Exception(err));

        service.EnqueueUpload(filePath);
        var completedPath = await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        completedPath.Should().Be(filePath);
        settings.NotebookLmNotebookCache.Should().ContainKey("Meetings 2026-12")
            .WhoseValue.Should().Be("notebooks/nb-2026-12");
        requests.Count(r => r.Method == HttpMethod.Get).Should().Be(2);
        requests.Should().AllSatisfy(r => r.AuthHeader.Should().Be("Bearer test-token"));

        // Second upload should reuse cache and NOT call GET /v1/notebooks again
        var secondFile = CreateTempFile("standup.md", Encoding.UTF8.GetBytes("# Transcript"));
        var secondCompletedTcs = new TaskCompletionSource<string>();
        service.UploadCompleted += (_, path) =>
        {
            if (path == secondFile) secondCompletedTcs.TrySetResult(path);
        };

        service.EnqueueUpload(secondFile);
        await secondCompletedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        requests.Count(r => r.Method == HttpMethod.Get).Should().Be(2);
    }

    [Fact]
    public async Task Upload_WhenNotebookNotFound_CreatesNotebookAndUploads()
    {
        var filePath = CreateTempFile("sync.md", Encoding.UTF8.GetBytes("# Notes"));
        string? createdDisplayName = null;

        var handler = new FakeHttpMessageHandler(async (req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.ToString().Contains("/v1/notebooks"))
            {
                return JsonResponse(HttpStatusCode.OK, new { notebooks = Array.Empty<object>() });
            }

            if (req.Method == HttpMethod.Post && req.RequestUri!.ToString().EndsWith("/v1/notebooks"))
            {
                var body = await req.Content!.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                createdDisplayName = doc.RootElement.GetProperty("displayName").GetString();
                return JsonResponse(HttpStatusCode.OK, new { name = "notebooks/new-nb-1", displayName = createdDisplayName });
            }

            if (req.Method == HttpMethod.Post && req.RequestUri!.ToString().Contains("/upload/v1/notebooks/new-nb-1/sources:upload"))
            {
                return JsonResponse(HttpStatusCode.OK, new { name = "notebooks/new-nb-1/sources/src-1" });
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        });

        var settings = new AppSettings { NotebookLmNotebookPattern = "Meetings {Year}-{Month}" };
        var authMock = CreateSignedInAuthMock();
        var dtMock = new Mock<IDateTimeProvider>();
        dtMock.Setup(d => d.Now).Returns(new DateTime(2026, 12, 10));

        using var httpClient = new HttpClient(handler);
        using var service = new NotebookLmSyncService(
            settings,
            authMock.Object,
            httpClient,
            dtMock.Object,
            retryBaseDelay: TimeSpan.Zero,
            persistCacheToDisk: false);

        var tcs = new TaskCompletionSource<string>();
        service.UploadCompleted += (_, path) => tcs.TrySetResult(path);
        service.UploadFailed += (_, err) => tcs.TrySetException(new Exception(err));

        service.EnqueueUpload(filePath);
        await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        createdDisplayName.Should().Be("Meetings 2026-12");
        settings.NotebookLmNotebookCache["Meetings 2026-12"].Should().Be("notebooks/new-nb-1");
    }

    [Fact]
    public async Task Upload_LargeFileAboveResumableThreshold_UsesResumableProtocol()
    {
        // Use a small custom resumable threshold (64 bytes) so the test stays fast and lightweight
        var filePath = CreateTempFile("large.wav", new byte[256]);
        bool initCalled = false;
        bool putCalled = false;

        var handler = new FakeHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.ToString().Contains("uploadType=resumable"))
            {
                initCalled = true;
                req.Headers.GetValues("X-Goog-Upload-Protocol").Should().Contain("resumable");
                req.Headers.GetValues("X-Goog-Upload-Command").Should().Contain("start");
                req.Headers.GetValues("X-Goog-Upload-Header-Content-Type").Should().Contain("audio/wav");

                var bodyJson = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                using var doc = JsonDocument.Parse(bodyJson);
                doc.RootElement.TryGetProperty("displayName", out JsonElement _).Should().BeFalse();
                doc.RootElement.GetProperty("source").GetProperty("displayName").GetString().Should().Be("large.wav");

                var res = new HttpResponseMessage(HttpStatusCode.OK);
                res.Headers.Add("X-Goog-Upload-URL", "https://notebook.googleapis.com/upload/session/abc123");
                return res;
            }

            if (req.Method == HttpMethod.Put && req.RequestUri!.ToString() == "https://notebook.googleapis.com/upload/session/abc123")
            {
                putCalled = true;
                req.Headers.GetValues("X-Goog-Upload-Command").Should().Contain("upload, finalize");
                req.Content!.Headers.ContentType!.MediaType.Should().Be("audio/wav");
                return JsonResponse(HttpStatusCode.OK, new { name = "notebooks/cached-1/sources/src-resumable" });
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        });

        var settings = new AppSettings
        {
            NotebookLmNotebookPattern = "Meetings {Year}-{Month}",
            NotebookLmNotebookCache = new Dictionary<string, string> { ["Meetings 2026-12"] = "notebooks/cached-1" }
        };
        var authMock = CreateSignedInAuthMock();
        var dtMock = new Mock<IDateTimeProvider>();
        dtMock.Setup(d => d.Now).Returns(new DateTime(2026, 12, 10));

        using var httpClient = new HttpClient(handler);
        using var service = new NotebookLmSyncService(
            settings,
            authMock.Object,
            httpClient,
            dtMock.Object,
            retryBaseDelay: TimeSpan.Zero,
            resumableThresholdBytes: 64,
            persistCacheToDisk: false);

        var tcs = new TaskCompletionSource<string>();
        service.UploadCompleted += (_, path) => tcs.TrySetResult(path);
        service.UploadFailed += (_, err) => tcs.TrySetException(new Exception(err));

        service.EnqueueUpload(filePath);
        await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        initCalled.Should().BeTrue();
        putCalled.Should().BeTrue();
    }

    [Fact]
    public async Task Upload_CachedNotebookReturns404_EvictsCacheAndReResolves()
    {
        var filePath = CreateTempFile("retry404.mp3", new byte[64]);
        bool uploadedToFreshNotebook = false;

        var handler = new FakeHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.ToString().Contains("/notebooks/stale-id/sources:upload"))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("Notebook not found") };
            }

            if (req.Method == HttpMethod.Get && req.RequestUri!.ToString().Contains("/v1/notebooks"))
            {
                return JsonResponse(HttpStatusCode.OK, new { notebooks = Array.Empty<object>() });
            }

            if (req.Method == HttpMethod.Post && req.RequestUri!.ToString().EndsWith("/v1/notebooks"))
            {
                return JsonResponse(HttpStatusCode.OK, new { name = "notebooks/fresh-id", displayName = "Meetings 2026-12" });
            }

            if (req.Method == HttpMethod.Post && req.RequestUri!.ToString().Contains("/notebooks/fresh-id/sources:upload"))
            {
                uploadedToFreshNotebook = true;
                return JsonResponse(HttpStatusCode.OK, new { name = "notebooks/fresh-id/sources/src-1" });
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        });

        var settings = new AppSettings
        {
            NotebookLmNotebookPattern = "Meetings {Year}-{Month}",
            NotebookLmNotebookCache = new Dictionary<string, string> { ["Meetings 2026-12"] = "notebooks/stale-id" }
        };
        var authMock = CreateSignedInAuthMock();
        var dtMock = new Mock<IDateTimeProvider>();
        dtMock.Setup(d => d.Now).Returns(new DateTime(2026, 12, 10));

        using var httpClient = new HttpClient(handler);
        using var service = new NotebookLmSyncService(
            settings,
            authMock.Object,
            httpClient,
            dtMock.Object,
            retryBaseDelay: TimeSpan.Zero,
            persistCacheToDisk: false);

        var tcs = new TaskCompletionSource<string>();
        service.UploadCompleted += (_, path) => tcs.TrySetResult(path);
        service.UploadFailed += (_, err) => tcs.TrySetException(new Exception(err));

        service.EnqueueUpload(filePath);
        await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        uploadedToFreshNotebook.Should().BeTrue();
        settings.NotebookLmNotebookCache["Meetings 2026-12"].Should().Be("notebooks/fresh-id");
    }

    [Fact]
    public async Task Upload_Transient503ThenSuccess_RetriesAndSucceeds()
    {
        var filePath = CreateTempFile("transient.mp3", new byte[64]);
        int uploadAttempts = 0;

        var handler = new FakeHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.ToString().Contains("/sources:upload"))
            {
                uploadAttempts++;
                if (uploadAttempts == 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("Temporary outage") };
                }

                return JsonResponse(HttpStatusCode.OK, new { name = "notebooks/nb-1/sources/src-ok" });
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        });

        var settings = new AppSettings
        {
            NotebookLmNotebookPattern = "Meetings {Year}-{Month}",
            NotebookLmNotebookCache = new Dictionary<string, string> { ["Meetings 2026-12"] = "notebooks/nb-1" }
        };
        var authMock = CreateSignedInAuthMock();
        var dtMock = new Mock<IDateTimeProvider>();
        dtMock.Setup(d => d.Now).Returns(new DateTime(2026, 12, 10));

        using var httpClient = new HttpClient(handler);
        using var service = new NotebookLmSyncService(
            settings,
            authMock.Object,
            httpClient,
            dtMock.Object,
            retryBaseDelay: TimeSpan.Zero,
            persistCacheToDisk: false);

        var tcs = new TaskCompletionSource<string>();
        service.UploadCompleted += (_, path) => tcs.TrySetResult(path);
        service.UploadFailed += (_, err) => tcs.TrySetException(new Exception(err));

        service.EnqueueUpload(filePath);
        await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        uploadAttempts.Should().Be(2);
    }

    [Fact]
    public async Task Upload_Forbidden403_FailsImmediatelyWithoutRetry()
    {
        var filePath = CreateTempFile("workspace.mp3", new byte[64]);
        int uploadAttempts = 0;

        var handler = new FakeHttpMessageHandler((req, _) =>
        {
            uploadAttempts++;
            return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("Workspace account not supported") };
        });

        var settings = new AppSettings
        {
            NotebookLmNotebookPattern = "Meetings {Year}-{Month}",
            NotebookLmNotebookCache = new Dictionary<string, string> { ["Meetings 2026-12"] = "notebooks/nb-1" }
        };
        var authMock = CreateSignedInAuthMock();
        var dtMock = new Mock<IDateTimeProvider>();
        dtMock.Setup(d => d.Now).Returns(new DateTime(2026, 12, 10));

        using var httpClient = new HttpClient(handler);
        using var service = new NotebookLmSyncService(
            settings,
            authMock.Object,
            httpClient,
            dtMock.Object,
            retryBaseDelay: TimeSpan.Zero,
            persistCacheToDisk: false);

        var failedTcs = new TaskCompletionSource<string>();
        service.UploadFailed += (_, err) => failedTcs.TrySetResult(err);

        service.EnqueueUpload(filePath);
        var error = await failedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        uploadAttempts.Should().Be(1);
        error.Should().Contain("403");
        error.Should().Contain("personal Google account");
    }

    [Fact]
    public async Task Upload_WhenNotSignedIn_EmitsUploadFailed()
    {
        var filePath = CreateTempFile("unauth.mp3", new byte[32]);
        var authMock = new Mock<IGoogleAuthService>();
        authMock.Setup(a => a.IsSignedInAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);

        using var httpClient = new HttpClient(new FakeHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)));
        using var service = new NotebookLmSyncService(
            new AppSettings(),
            authMock.Object,
            httpClient,
            retryBaseDelay: TimeSpan.Zero,
            persistCacheToDisk: false);

        var failedTcs = new TaskCompletionSource<string>();
        service.UploadFailed += (_, err) => failedTcs.TrySetResult(err);

        service.EnqueueUpload(filePath);
        var error = await failedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        error.Should().Contain("not signed in");
    }

    private string CreateTempFile(string fileName, byte[] data)
    {
        var path = Path.Combine(_tempDir, fileName);
        File.WriteAllBytes(path, data);
        return path;
    }

    private static Mock<IGoogleAuthService> CreateSignedInAuthMock(string token = "fake-access-token")
    {
        var authMock = new Mock<IGoogleAuthService>();
        authMock.Setup(a => a.IsSignedInAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        authMock.Setup(a => a.HasNotebookScopeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        authMock.Setup(a => a.GetAccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync(token);
        return authMock;
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, object payload)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
    }

    private sealed class FakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public FakeHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
            : this((req, ct) => Task.FromResult(handler(req, ct)))
        {
        }

        public FakeHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return _handler(request, cancellationToken);
        }
    }
}
