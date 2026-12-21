using System.Net;
using System.Text;
using System.Text.Json;
using CodexChatSync.Core.Models;
using CodexChatSync.Core.Security;
using CodexChatSync.Core.Sync;
using Xunit;

namespace CodexChatSync.Tests;

public sealed class GitHubApiTransportTests : IDisposable
{
    private readonly string _tempDir;

    public GitHubApiTransportTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "CodexChatSyncGH_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task PushThenPull_EmptyRepoBootstrapsAndRoundTripsGzippedRollout()
    {
        var filePath = Path.Combine(_tempDir, "rollout-2026-12-16T10-00-00-01a27c0c-f688-7dc3-baf4-78918e52f9ec.jsonl");
        const string jsonl = "{\"type\":\"session_meta\",\"payload\":{\"id\":\"01a27c0c-f688-7dc3-baf4-78918e52f9ec\",\"cwd\":\"C:\\\\Repo\"}}\n";
        await File.WriteAllTextAsync(filePath, jsonl);

        var thread = new CodexThread
        {
            Id = "01a27c0c-f688-7dc3-baf4-78918e52f9ec",
            Title = "Test Chat",
            Cwd = @"C:\Repo",
            UpdatedAtMs = 1797440000000,
            CreatedAtMs = 1797439000000,
            Segments =
            {
                new RolloutSegment
                {
                    RelativePath = "sessions/2026/12/16/" + Path.GetFileName(filePath),
                    FullPath = filePath,
                    SizeBytes = new FileInfo(filePath).Length,
                    LastWriteUtc = DateTimeOffset.UtcNow
                }
            }
        };

        var fake = new FakeGitHubServer();
        using var http = new HttpClient(fake) { BaseAddress = new Uri("https://api.github.com/") };
        var settings = new GitHubSyncSettings
        {
            Owner = "me",
            Repo = "codex-chats",
            Branch = "main",
            ProtectedToken = SecretProtector.Protect("ghp_fake_token")
        };

        using var transport = new GitHubApiTransport(settings, http);

        // First push bootstraps empty repo & uploads 1 rollout + metadata + manifest
        var push1 = await transport.PushThreadsAsync([thread], "Initial sync");
        Assert.True(push1.Success, string.Join("; ", push1.Errors));
        Assert.Equal(1, push1.FilesUploaded);
        Assert.NotNull(push1.CommitSha);

        // Second push of unchanged thread skips uploading rollout blob
        var push2 = await transport.PushThreadsAsync([thread], "No-op sync");
        Assert.True(push2.Success, string.Join("; ", push2.Errors));
        Assert.Equal(0, push2.FilesUploaded);
        Assert.Equal(1, push2.SkippedCount);

        // Pull verifies gzip decompression & SHA-256 integrity
        var manifest = await transport.FetchManifestAsync();
        Assert.Single(manifest.Threads);
        var downloaded = await transport.DownloadThreadsAsync(manifest, [thread.Id]);
        var bundle = Assert.Single(downloaded);
        var raw = Assert.Single(bundle.RawRolloutFilesByRelativePath).Value;
        Assert.Equal(jsonl, Encoding.UTF8.GetString(raw));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private sealed class FakeGitHubServer : HttpMessageHandler
    {
        private string? _headCommit;
        private readonly Dictionary<string, byte[]> _blobs = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal); // path -> blobSha
        private int _counter;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;
            var body = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : string.Empty;

            // GET ref
            if (req.Method == HttpMethod.Get && path.Contains("/git/ref/heads/"))
            {
                if (_headCommit is null)
                    return Json(HttpStatusCode.NotFound, new { message = "Not Found" });
                return Json(HttpStatusCode.OK, new { @object = new { sha = _headCommit } });
            }

            // PUT contents (bootstrap README)
            if (req.Method == HttpMethod.Put && path.Contains("/contents/"))
            {
                var doc = JsonDocument.Parse(body);
                var b64 = doc.RootElement.GetProperty("content").GetString()!;
                var filePath = ExtractContentPath(path);
                var blobSha = StoreBlob(Convert.FromBase64String(b64));
                _files[filePath] = blobSha;
                _headCommit = NextSha();
                return Json(HttpStatusCode.Created, new { commit = new { sha = _headCommit } });
            }

            // GET commit
            if (req.Method == HttpMethod.Get && path.Contains("/git/commits/"))
                return Json(HttpStatusCode.OK, new { tree = new { sha = "tree0" } });

            // POST blob
            if (req.Method == HttpMethod.Post && path.EndsWith("/git/blobs"))
            {
                var doc = JsonDocument.Parse(body);
                var bytes = Convert.FromBase64String(doc.RootElement.GetProperty("content").GetString()!);
                return Json(HttpStatusCode.Created, new { sha = StoreBlob(bytes) });
            }

            // POST tree
            if (req.Method == HttpMethod.Post && path.EndsWith("/git/trees"))
            {
                var doc = JsonDocument.Parse(body);
                foreach (var entry in doc.RootElement.GetProperty("tree").EnumerateArray())
                {
                    var p = entry.GetProperty("path").GetString()!;
                    var sha = entry.GetProperty("sha").GetString()!;
                    _files[p] = sha;
                }
                return Json(HttpStatusCode.Created, new { sha = NextSha() });
            }

            // POST commit
            if (req.Method == HttpMethod.Post && path.EndsWith("/git/commits"))
                return Json(HttpStatusCode.Created, new { sha = NextSha() });

            // PATCH ref
            if (req.Method == HttpMethod.Patch && path.Contains("/git/refs/heads/"))
            {
                var doc = JsonDocument.Parse(body);
                _headCommit = doc.RootElement.GetProperty("sha").GetString()!;
                return Json(HttpStatusCode.OK, new { @object = new { sha = _headCommit } });
            }

            // GET contents
            if (req.Method == HttpMethod.Get && path.Contains("/contents/"))
            {
                var filePath = ExtractContentPath(path);
                if (!_files.TryGetValue(filePath, out var sha))
                    return Json(HttpStatusCode.NotFound, new { message = "Not Found" });
                var bytes = _blobs[sha];
                return Json(HttpStatusCode.OK, new
                {
                    sha,
                    encoding = "base64",
                    content = Convert.ToBase64String(bytes)
                });
            }

            return Json(HttpStatusCode.NotFound, new { message = $"Unhandled: {req.Method} {path}" });
        }

        private string StoreBlob(byte[] bytes)
        {
            var sha = NextSha();
            _blobs[sha] = bytes;
            return sha;
        }

        private string NextSha() => $"sha{++_counter:0000000000000000000000000000000000000}";

        private static string ExtractContentPath(string absolutePath)
        {
            var marker = "/contents/";
            var idx = absolutePath.IndexOf(marker, StringComparison.Ordinal);
            return Uri.UnescapeDataString(absolutePath[(idx + marker.Length)..]);
        }

        private static HttpResponseMessage Json(HttpStatusCode code, object obj) =>
            new(code)
            {
                Content = new StringContent(JsonSerializer.Serialize(obj), Encoding.UTF8, "application/json")
            };
    }
}
