using System.Text.Json.Serialization;

namespace CodexChatSync.Core.Models;

/// <summary>
/// Top-level manifest stored at the root of a sync repository or ZIP bundle.
/// </summary>
public sealed class SyncManifest
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("updatedAtUtc")]
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    [JsonPropertyName("sourceMachine")]
    public string SourceMachine { get; set; } = Environment.MachineName;

    [JsonPropertyName("threads")]
    public Dictionary<string, SyncManifestEntry> Threads { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Lightweight summary of a single thread inside manifest.json for fast diffing without downloading rollouts.
/// </summary>
public sealed class SyncManifestEntry
{
    [JsonPropertyName("id")]
    public required string Id { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("cwd")]
    public string Cwd { get; set; } = string.Empty;

    [JsonPropertyName("projectName")]
    public string? ProjectName { get; set; }

    [JsonPropertyName("archived")]
    public bool Archived { get; set; }

    [JsonPropertyName("createdAtMs")]
    public long CreatedAtMs { get; set; }

    [JsonPropertyName("updatedAtMs")]
    public long UpdatedAtMs { get; set; }

    [JsonPropertyName("recencyAtMs")]
    public long RecencyAtMs { get; set; }

    [JsonPropertyName("segmentCount")]
    public int SegmentCount { get; set; }

    [JsonPropertyName("totalRawSizeBytes")]
    public long TotalRawSizeBytes { get; set; }

    /// <summary>Combined deterministic hash of all rollout files (path + raw SHA-256) in sorted order.</summary>
    [JsonPropertyName("contentDigest")]
    public string ContentDigest { get; set; } = string.Empty;

    /// <summary>Machine name that last pushed this thread.</summary>
    [JsonPropertyName("pushedFrom")]
    public string PushedFrom { get; set; } = string.Empty;

    [JsonPropertyName("pushedAtUtc")]
    public DateTimeOffset PushedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    [JsonPropertyName("files")]
    public List<SyncFileDescriptor> Files { get; set; } = [];
}

/// <summary>
/// Describes a single rollout file stored in a remote repo or ZIP bundle.
/// </summary>
public sealed class SyncFileDescriptor
{
    /// <summary>Original relative path under ~/.codex (e.g., "sessions/2026/12/15/rollout-...jsonl").</summary>
    [JsonPropertyName("relativePath")]
    public required string RelativePath { get; set; }

    /// <summary>Path inside the sync repository/archive (may end with .gz if gzip-compressed).</summary>
    [JsonPropertyName("storagePath")]
    public required string StoragePath { get; set; }

    /// <summary>"none" or "gzip".</summary>
    [JsonPropertyName("compression")]
    public string Compression { get; set; } = "none";

    /// <summary>SHA-256 hex digest of the uncompressed JSONL content.</summary>
    [JsonPropertyName("rawSha256")]
    public required string RawSha256 { get; set; }

    [JsonPropertyName("rawSizeBytes")]
    public long RawSizeBytes { get; set; }

    [JsonPropertyName("storedSizeBytes")]
    public long StoredSizeBytes { get; set; }

    /// <summary>Optional Git blob SHA when stored on GitHub (enables skipping redundant uploads).</summary>
    [JsonPropertyName("gitBlobSha")]
    public string? GitBlobSha { get; set; }
}

/// <summary>
/// Portable per-thread metadata stored in threads/&lt;id&gt;/metadata.json.
/// Intentionally excludes machine-specific locks, tokens, and auth credentials.
/// </summary>
public sealed class PortableThreadMetadata
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("id")]
    public required string Id { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("preview")]
    public string Preview { get; set; } = string.Empty;

    [JsonPropertyName("firstUserMessage")]
    public string FirstUserMessage { get; set; } = string.Empty;

    [JsonPropertyName("cwd")]
    public string Cwd { get; set; } = string.Empty;

    [JsonPropertyName("projectName")]
    public string? ProjectName { get; set; }

    [JsonPropertyName("source")]
    public string Source { get; set; } = "vscode";

    [JsonPropertyName("threadSource")]
    public string? ThreadSource { get; set; }

    [JsonPropertyName("modelProvider")]
    public string ModelProvider { get; set; } = "openai";

    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("reasoningEffort")]
    public string? ReasoningEffort { get; set; }

    [JsonPropertyName("originator")]
    public string? Originator { get; set; } = "Codex Desktop";

    [JsonPropertyName("cliVersion")]
    public string CliVersion { get; set; } = string.Empty;

    [JsonPropertyName("historyMode")]
    public string HistoryMode { get; set; } = "paginated";

    [JsonPropertyName("sandboxPolicy")]
    public string SandboxPolicy { get; set; } = "{\"type\":\"read-only\"}";

    [JsonPropertyName("approvalMode")]
    public string ApprovalMode { get; set; } = "on-request";

    [JsonPropertyName("memoryMode")]
    public string MemoryMode { get; set; } = "enabled";

    [JsonPropertyName("tokensUsed")]
    public long TokensUsed { get; set; }

    [JsonPropertyName("hasUserEvent")]
    public bool HasUserEvent { get; set; } = true;

    [JsonPropertyName("archived")]
    public bool Archived { get; set; }

    [JsonPropertyName("archivedAt")]
    public long? ArchivedAt { get; set; }

    [JsonPropertyName("isPinned")]
    public bool IsPinned { get; set; }

    [JsonPropertyName("gitSha")]
    public string? GitSha { get; set; }

    [JsonPropertyName("gitBranch")]
    public string? GitBranch { get; set; }

    [JsonPropertyName("gitOriginUrl")]
    public string? GitOriginUrl { get; set; }

    [JsonPropertyName("createdAtMs")]
    public long CreatedAtMs { get; set; }

    [JsonPropertyName("updatedAtMs")]
    public long UpdatedAtMs { get; set; }

    [JsonPropertyName("recencyAtMs")]
    public long RecencyAtMs { get; set; }

    [JsonPropertyName("latestRolloutRelativePath")]
    public string? LatestRolloutRelativePath { get; set; }

    [JsonPropertyName("exportedAtUtc")]
    public DateTimeOffset ExportedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    [JsonPropertyName("exportedFromMachine")]
    public string ExportedFromMachine { get; set; } = Environment.MachineName;

    [JsonPropertyName("files")]
    public List<SyncFileDescriptor> Files { get; set; } = [];
}

/// <summary>
/// Full downloaded bundle for importing a single thread locally.
/// </summary>
public sealed class ThreadBundle
{
    public required PortableThreadMetadata Metadata { get; init; }
    public required Dictionary<string, byte[]> RawRolloutFilesByRelativePath { get; init; }
}
