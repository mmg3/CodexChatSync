using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using CodexChatSync.Core.Models;

namespace CodexChatSync.Core.Sync;

public static class ThreadBundleBuilder
{
    public static (PortableThreadMetadata Metadata, SyncManifestEntry ManifestEntry, Dictionary<string, byte[]> RawFiles)
        Build(CodexThread thread, bool useGzipStorage)
    {
        var rawFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var descriptors = new List<SyncFileDescriptor>();

        foreach (var seg in thread.Segments.OrderBy(s => s.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            var rawBytes = ReadAllBytesShared(seg.FullPath);
            var rawSha = ComputeSha256Hex(rawBytes);
            var relNormalized = seg.RelativePath.Replace('\\', '/');

            var storageRel = useGzipStorage
                ? $"threads/{thread.Id}/rollouts/{relNormalized}.gz"
                : $"threads/{thread.Id}/rollouts/{relNormalized}";

            var storedSize = useGzipStorage ? CompressGzip(rawBytes).LongLength : rawBytes.LongLength;

            rawFiles[relNormalized] = rawBytes;
            descriptors.Add(new SyncFileDescriptor
            {
                RelativePath = relNormalized,
                StoragePath = storageRel,
                Compression = useGzipStorage ? "gzip" : "none",
                RawSha256 = rawSha,
                RawSizeBytes = rawBytes.LongLength,
                StoredSizeBytes = storedSize
            });
        }

        var contentDigest = ComputeContentDigest(descriptors);
        var now = DateTimeOffset.UtcNow;

        var metadata = new PortableThreadMetadata
        {
            SchemaVersion = 1,
            Id = thread.Id,
            Title = thread.DisplayTitle,
            Name = thread.Name,
            Preview = thread.Preview,
            FirstUserMessage = thread.FirstUserMessage,
            Cwd = thread.Cwd,
            ProjectName = thread.ProjectName,
            Source = thread.Source,
            ThreadSource = thread.ThreadSource,
            ModelProvider = thread.ModelProvider,
            Model = thread.Model,
            ReasoningEffort = thread.ReasoningEffort,
            Originator = thread.Originator,
            CliVersion = thread.CliVersion,
            HistoryMode = thread.HistoryMode,
            SandboxPolicy = thread.SandboxPolicy,
            ApprovalMode = thread.ApprovalMode,
            MemoryMode = thread.MemoryMode,
            TokensUsed = thread.TokensUsed,
            HasUserEvent = thread.HasUserEvent,
            Archived = thread.Archived,
            ArchivedAt = thread.ArchivedAt,
            IsPinned = thread.IsPinned,
            GitSha = thread.GitSha,
            GitBranch = thread.GitBranch,
            GitOriginUrl = thread.GitOriginUrl,
            CreatedAtMs = thread.CreatedAtMs,
            UpdatedAtMs = thread.UpdatedAtMs,
            RecencyAtMs = thread.RecencyAtMs,
            LatestRolloutRelativePath = thread.LatestRolloutRelativePath,
            ExportedAtUtc = now,
            ExportedFromMachine = Environment.MachineName,
            Files = descriptors
        };

        var entry = new SyncManifestEntry
        {
            Id = thread.Id,
            Title = thread.DisplayTitle,
            Cwd = thread.Cwd,
            ProjectName = thread.ProjectName,
            Archived = thread.Archived,
            CreatedAtMs = thread.CreatedAtMs,
            UpdatedAtMs = thread.UpdatedAtMs,
            RecencyAtMs = thread.RecencyAtMs,
            SegmentCount = descriptors.Count,
            TotalRawSizeBytes = descriptors.Sum(d => d.RawSizeBytes),
            ContentDigest = contentDigest,
            PushedFrom = Environment.MachineName,
            PushedAtUtc = now,
            Files = descriptors
        };

        return (metadata, entry, rawFiles);
    }

    public static string ComputeLocalThreadDigest(CodexThread thread)
    {
        var pairs = new List<(string RelativePath, string Sha256)>();
        foreach (var seg in thread.Segments.OrderBy(s => s.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            var sha = ComputeFileSha256Hex(seg.FullPath);
            pairs.Add((seg.RelativePath.Replace('\\', '/'), sha));
        }
        return ComputeDigestFromPairs(pairs);
    }

    public static string ComputeContentDigest(IEnumerable<SyncFileDescriptor> files) =>
        ComputeDigestFromPairs(files.Select(f => (f.RelativePath.Replace('\\', '/'), f.RawSha256)));

    private static string ComputeDigestFromPairs(IEnumerable<(string RelativePath, string Sha256)> pairs)
    {
        var sb = new StringBuilder();
        foreach (var (rel, sha) in pairs.OrderBy(p => p.RelativePath, StringComparer.OrdinalIgnoreCase))
            sb.Append(rel.ToLowerInvariant()).Append(':').Append(sha.ToLowerInvariant()).Append('\n');
        return ComputeSha256Hex(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    public static string ComputeSha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string ComputeFileSha256Hex(string fullPath)
    {
        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    public static byte[] ReadAllBytesShared(string fullPath)
    {
        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    public static byte[] CompressGzip(byte[] rawBytes)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(rawBytes, 0, rawBytes.Length);
        return ms.ToArray();
    }

    public static byte[] DecompressGzip(byte[] gzBytes)
    {
        using var input = new MemoryStream(gzBytes);
        using var gz = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gz.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>Computes Git blob SHA-1 exactly as Git/GitHub does: SHA1("blob " + len + "\0" + content).</summary>
    public static string ComputeGitBlobSha(byte[] content)
    {
        var header = Encoding.ASCII.GetBytes($"blob {content.Length}\0");
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha1.AppendData(header);
        sha1.AppendData(content);
        return Convert.ToHexString(sha1.GetHashAndReset()).ToLowerInvariant();
    }
}
