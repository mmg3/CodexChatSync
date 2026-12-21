namespace CodexChatSync.Core.Models;

/// <summary>
/// Represents a single rollout JSONL file belonging to a Codex Desktop thread.
/// A thread may have multiple rollout segments (e.g., continued/segmented sessions).
/// </summary>
public sealed record RolloutSegment
{
    /// <summary>Relative path under the Codex home directory, normalized with forward slashes (e.g., "sessions/2026/12/15/rollout-...jsonl").</summary>
    public required string RelativePath { get; init; }

    /// <summary>Full local filesystem path on the current machine.</summary>
    public required string FullPath { get; init; }

    /// <summary>Optional segment UUID when filename uses &lt;threadId&gt;_&lt;segmentId&gt;.jsonl.</summary>
    public string? SegmentId { get; init; }

    /// <summary>File size in bytes.</summary>
    public long SizeBytes { get; init; }

    /// <summary>UTC timestamp derived from filename or session_meta.</summary>
    public DateTimeOffset? TimestampUtc { get; init; }

    /// <summary>File last write time in UTC.</summary>
    public DateTimeOffset LastWriteUtc { get; init; }

    /// <summary>Whether the segment lives under archived_sessions.</summary>
    public bool IsArchivedLocation { get; init; }
}

/// <summary>
/// Represents a Codex project registered in state_5.sqlite.
/// </summary>
public sealed record CodexProject
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public List<string> Roots { get; init; } = [];
}

/// <summary>
/// Represents a local Codex Desktop chat thread with aggregated metadata from
/// rollout JSONLs, session_index.jsonl, state_5.sqlite, and sqlite/codex.db.
/// </summary>
public sealed class CodexThread
{
    public required string Id { get; init; }
    public string Title { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string Preview { get; set; } = string.Empty;
    public string FirstUserMessage { get; set; } = string.Empty;
    public string Cwd { get; set; } = string.Empty;
    public string? ProjectId { get; set; }
    public string? ProjectName { get; set; }
    public string Source { get; set; } = "vscode";
    public string? ThreadSource { get; set; }
    public string ModelProvider { get; set; } = "openai";
    public string? Model { get; set; }
    public string? ReasoningEffort { get; set; }
    public string? Originator { get; set; } = "Codex Desktop";
    public string CliVersion { get; set; } = string.Empty;
    public string HistoryMode { get; set; } = "paginated";
    public string SandboxPolicy { get; set; } = "{\"type\":\"read-only\"}";
    public string ApprovalMode { get; set; } = "on-request";
    public string MemoryMode { get; set; } = "enabled";
    public long TokensUsed { get; set; }
    public bool HasUserEvent { get; set; } = true;
    public bool Archived { get; set; }
    public long? ArchivedAt { get; set; }
    public bool IsPinned { get; set; }
    public string? GitSha { get; set; }
    public string? GitBranch { get; set; }
    public string? GitOriginUrl { get; set; }
    public long CreatedAtMs { get; set; }
    public long UpdatedAtMs { get; set; }
    public long RecencyAtMs { get; set; }
    public string? LatestRolloutRelativePath { get; set; }
    public List<RolloutSegment> Segments { get; init; } = [];

    public long TotalSizeBytes => Segments.Sum(s => s.SizeBytes);

    public DateTimeOffset UpdatedAtUtc =>
        UpdatedAtMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(UpdatedAtMs)
            : (Segments.Count > 0 ? Segments.Max(s => s.LastWriteUtc) : DateTimeOffset.MinValue);

    public DateTimeOffset CreatedAtUtc =>
        CreatedAtMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(CreatedAtMs)
            : (Segments.Count > 0 ? Segments.Min(s => s.TimestampUtc ?? s.LastWriteUtc) : DateTimeOffset.MinValue);

    public string DisplayTitle =>
        !string.IsNullOrWhiteSpace(Title) ? SingleLine(Title) :
        !string.IsNullOrWhiteSpace(Name) ? SingleLine(Name!) :
        !string.IsNullOrWhiteSpace(Preview) ? Truncate(Preview, 80) :
        !string.IsNullOrWhiteSpace(FirstUserMessage) ? Truncate(FirstUserMessage, 80) :
        Id;

    public string DisplayProject =>
        !string.IsNullOrWhiteSpace(ProjectName) ? ProjectName! :
        !string.IsNullOrWhiteSpace(Cwd) ? Path.GetFileName(Cwd.TrimEnd('\\', '/')) is { Length: > 0 } leaf ? leaf : Cwd :
        "(Sin proyecto)";

    private static string SingleLine(string value)
    {
        var s = value.ReplaceLineEndings(" ").Trim();
        while (s.Contains("  ", StringComparison.Ordinal))
            s = s.Replace("  ", " ", StringComparison.Ordinal);
        return s;
    }

    private static string Truncate(string value, int maxLength)
    {
        var singleLine = SingleLine(value);
        return singleLine.Length <= maxLength ? singleLine : singleLine[..(maxLength - 1)] + "…";
    }
}

/// <summary>
/// Snapshot of local Codex Desktop chat store.
/// </summary>
public sealed class LocalChatStore
{
    public required string CodexHomePath { get; init; }
    public bool HasStateDb { get; init; }
    public bool HasCatalogDb { get; init; }
    public bool HasSessionIndex { get; init; }
    public List<CodexProject> Projects { get; init; } = [];
    public List<CodexThread> Threads { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
}
