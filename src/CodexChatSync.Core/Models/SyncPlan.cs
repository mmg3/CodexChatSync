namespace CodexChatSync.Core.Models;

public enum SyncItemStatus
{
    UpToDate,
    LocalOnly,
    RemoteOnly,
    LocalNewer,
    RemoteNewer,
    Conflict
}

public sealed class SyncDiffItem
{
    public required string ThreadId { get; init; }
    public required SyncItemStatus Status { get; init; }
    public CodexThread? Local { get; init; }
    public SyncManifestEntry? Remote { get; init; }
    public string Reason { get; init; } = string.Empty;

    public string DisplayTitle => Local?.DisplayTitle ?? Remote?.Title ?? ThreadId;
    public string DisplayProject => Local?.DisplayProject ?? Remote?.ProjectName ?? ExtractLeaf(Remote?.Cwd);
    public string Cwd => Local?.Cwd ?? Remote?.Cwd ?? string.Empty;
    public bool Archived => Local?.Archived ?? Remote?.Archived ?? false;
    public long SizeBytes => Local?.TotalSizeBytes ?? Remote?.TotalRawSizeBytes ?? 0;

    public DateTimeOffset LatestTimestampUtc
    {
        get
        {
            var localTs = Local?.UpdatedAtUtc ?? DateTimeOffset.MinValue;
            var remoteTs = Remote is { UpdatedAtMs: > 0 }
                ? DateTimeOffset.FromUnixTimeMilliseconds(Remote.UpdatedAtMs)
                : DateTimeOffset.MinValue;
            return localTs >= remoteTs ? localTs : remoteTs;
        }
    }

    public string StatusLabel => Status switch
    {
        SyncItemStatus.UpToDate => "Sincronizado",
        SyncItemStatus.LocalOnly => "Solo local",
        SyncItemStatus.RemoteOnly => "Solo remoto",
        SyncItemStatus.LocalNewer => "Local más reciente",
        SyncItemStatus.RemoteNewer => "Remoto más reciente",
        SyncItemStatus.Conflict => "Divergencia",
        _ => Status.ToString()
    };

    private static string ExtractLeaf(string? cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd))
            return "(Sin proyecto)";
        var leaf = Path.GetFileName(cwd.TrimEnd('\\', '/'));
        return string.IsNullOrWhiteSpace(leaf) ? cwd : leaf;
    }
}

public sealed class SyncOperationResult
{
    public bool Success { get; set; } = true;
    public string Operation { get; init; } = string.Empty;
    public int ProcessedCount { get; set; }
    public int SkippedCount { get; set; }
    public int FilesUploaded { get; set; }
    public int FilesDownloaded { get; set; }
    public string? BackupPath { get; set; }
    public string? CommitSha { get; set; }
    public string? OutputPath { get; set; }
    public List<string> Messages { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
    public List<string> Errors { get; init; } = [];
}

public enum ConflictResolution
{
    Skip,
    KeepLocal,
    UseRemote
}

public sealed record ImportOptions
{
    public bool DryRun { get; init; }
    public bool ForceWhenCodexRunning { get; init; }
    public bool CreateBackup { get; init; } = true;
    public int MaxBackupsToKeep { get; init; } = 10;
    public bool UpdateStateDb { get; init; } = true;
    public bool UpdateCatalogDb { get; init; } = true;
    public bool OverwriteNewerLocal { get; init; }
    public IReadOnlyList<PathMapping> PathMappings { get; init; } = [];
}

public sealed record BackupInfo
{
    public required string Id { get; init; }
    public required string DirectoryPath { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
    public required List<string> Files { get; init; }
    public long TotalSizeBytes { get; init; }
}
