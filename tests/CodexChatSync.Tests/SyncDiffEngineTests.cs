using CodexChatSync.Core.Models;
using CodexChatSync.Core.Sync;
using Xunit;

namespace CodexChatSync.Tests;

public sealed class SyncDiffEngineTests : IDisposable
{
    private readonly string _tempDir;

    public SyncDiffEngineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "CodexChatSyncDiffTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void ComputeDiff_ClassifiesAllStatusesCorrectly()
    {
        var upToDateFile = CreateFile("up.jsonl", "same-content");
        var localNewerFile = CreateFile("ln.jsonl", "local-newer-content-longer");
        var remoteNewerFile = CreateFile("rn.jsonl", "old");
        var localOnlyFile = CreateFile("lo.jsonl", "local-only");

        var local = new List<CodexThread>
        {
            MakeThread("t-up", upToDateFile, 10000),
            MakeThread("t-ln", localNewerFile, 20000),
            MakeThread("t-rn", remoteNewerFile, 10000),
            MakeThread("t-lo", localOnlyFile, 15000)
        };

        var upBytes = File.ReadAllBytes(upToDateFile);
        var upSha = ThreadBundleBuilder.ComputeSha256Hex(upBytes);
        var upDigest = ThreadBundleBuilder.ComputeContentDigest([new SyncFileDescriptor { RelativePath = "sessions/up.jsonl", StoragePath = "s", RawSha256 = upSha }]);

        var remote = new SyncManifest
        {
            Threads =
            {
                ["t-up"] = new SyncManifestEntry { Id = "t-up", UpdatedAtMs = 10000, SegmentCount = 1, TotalRawSizeBytes = upBytes.Length, ContentDigest = upDigest },
                ["t-ln"] = new SyncManifestEntry { Id = "t-ln", UpdatedAtMs = 12000, SegmentCount = 1, TotalRawSizeBytes = 5, ContentDigest = "aaa" },
                ["t-rn"] = new SyncManifestEntry { Id = "t-rn", UpdatedAtMs = 30000, SegmentCount = 2, TotalRawSizeBytes = 999, ContentDigest = "bbb" },
                ["t-ro"] = new SyncManifestEntry { Id = "t-ro", UpdatedAtMs = 18000, SegmentCount = 1, TotalRawSizeBytes = 50, ContentDigest = "ccc" }
            }
        };

        var diff = SyncDiffEngine.ComputeDiff(local, remote, computeContentDigests: true)
            .ToDictionary(d => d.ThreadId, d => d.Status);

        Assert.Equal(SyncItemStatus.UpToDate, diff["t-up"]);
        Assert.Equal(SyncItemStatus.LocalNewer, diff["t-ln"]);
        Assert.Equal(SyncItemStatus.RemoteNewer, diff["t-rn"]);
        Assert.Equal(SyncItemStatus.LocalOnly, diff["t-lo"]);
        Assert.Equal(SyncItemStatus.RemoteOnly, diff["t-ro"]);
    }

    private string CreateFile(string name, string content)
    {
        var path = Path.Combine(_tempDir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static CodexThread MakeThread(string id, string fullPath, long updatedAtMs) => new()
    {
        Id = id,
        Title = id,
        UpdatedAtMs = updatedAtMs,
        Segments =
        {
            new RolloutSegment
            {
                RelativePath = "sessions/" + Path.GetFileName(fullPath),
                FullPath = fullPath,
                SizeBytes = new FileInfo(fullPath).Length,
                LastWriteUtc = DateTimeOffset.FromUnixTimeMilliseconds(updatedAtMs)
            }
        }
    };

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
