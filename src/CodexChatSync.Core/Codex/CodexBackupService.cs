using CodexChatSync.Core.Models;

namespace CodexChatSync.Core.Codex;

/// <summary>
/// Creates and restores timestamped backups of Codex Desktop index files before imports.
/// </summary>
public static class CodexBackupService
{
    public const string BackupFolderName = "sync-backups";

    private static readonly string[] TrackedFiles =
    [
        "session_index.jsonl",
        "state_5.sqlite",
        "state_5.sqlite-wal",
        "state_5.sqlite-shm",
        Path.Combine("sqlite", "codex.db"),
        Path.Combine("sqlite", "codex.db-wal"),
        Path.Combine("sqlite", "codex.db-shm"),
        "thread_history_1.sqlite",
        "thread_history_1.sqlite-wal",
        "thread_history_1.sqlite-shm"
    ];

    public static string GetBackupsRoot(string codexHomePath) =>
        Path.Combine(codexHomePath, BackupFolderName);

    public static BackupInfo CreateBackup(string codexHomePath, string? reason = null)
    {
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
        var id = string.IsNullOrWhiteSpace(reason) ? stamp : $"{stamp}-{Sanitize(reason)}";
        var dir = Path.Combine(GetBackupsRoot(codexHomePath), id);
        Directory.CreateDirectory(dir);

        var copied = new List<string>();
        long totalBytes = 0;

        foreach (var rel in TrackedFiles)
        {
            var src = Path.Combine(codexHomePath, rel);
            if (!File.Exists(src))
                continue;

            var dst = Path.Combine(dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(src, dst, overwrite: true);
            copied.Add(rel.Replace('\\', '/'));
            totalBytes += new FileInfo(dst).Length;
        }

        return new BackupInfo
        {
            Id = id,
            DirectoryPath = dir,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            Files = copied,
            TotalSizeBytes = totalBytes
        };
    }

    public static IReadOnlyList<BackupInfo> ListBackups(string codexHomePath)
    {
        var root = GetBackupsRoot(codexHomePath);
        if (!Directory.Exists(root))
            return [];

        var list = new List<BackupInfo>();
        foreach (var dir in Directory.GetDirectories(root))
        {
            var di = new DirectoryInfo(dir);
            var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/'))
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var totalBytes = Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
                .Sum(f => new FileInfo(f).Length);

            list.Add(new BackupInfo
            {
                Id = di.Name,
                DirectoryPath = di.FullName,
                CreatedAtUtc = di.CreationTimeUtc,
                Files = files,
                TotalSizeBytes = totalBytes
            });
        }

        return list.OrderByDescending(b => b.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Removes older backups, keeping at most <paramref name="maxToKeep"/> most recent entries.
    /// </summary>
    public static int PruneOldBackups(string codexHomePath, int maxToKeep = 10)
    {
        if (maxToKeep <= 0)
            return 0;

        var backups = ListBackups(codexHomePath);
        if (backups.Count <= maxToKeep)
            return 0;

        var removed = 0;
        foreach (var old in backups.Skip(maxToKeep))
        {
            try
            {
                if (Directory.Exists(old.DirectoryPath))
                {
                    Directory.Delete(old.DirectoryPath, recursive: true);
                    removed++;
                }
            }
            catch
            {
                // Best-effort cleanup
            }
        }
        return removed;
    }

    public static void RestoreBackup(string codexHomePath, string backupId, bool forceWhenCodexRunning = false)
    {
        if (!forceWhenCodexRunning && CodexProcessDetector.IsCodexRunning())
            throw new InvalidOperationException("Codex Desktop está en ejecución. Ciérralo antes de restaurar un backup o usa --force.");

        var dir = Path.Combine(GetBackupsRoot(codexHomePath), backupId);
        if (!Directory.Exists(dir))
            throw new DirectoryNotFoundException($"No se encontró el backup '{backupId}'.");

        // Remove stale WAL/SHM files before restoring matching DBs
        foreach (var rel in TrackedFiles)
        {
            var dst = Path.Combine(codexHomePath, rel);
            if (rel.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) ||
                rel.EndsWith("-shm", StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(dst))
                    File.Delete(dst);
            }
        }

        foreach (var src in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(dir, src);
            var dst = Path.Combine(codexHomePath, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(src, dst, overwrite: true);
        }
    }

    private static string Sanitize(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Trim().Select(c => invalid.Contains(c) || char.IsWhiteSpace(c) ? '-' : c).ToArray();
        return new string(chars).Trim('-');
    }
}
