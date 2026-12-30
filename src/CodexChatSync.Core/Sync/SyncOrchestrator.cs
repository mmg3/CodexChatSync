using System.Text.Json;
using CodexChatSync.Core.Codex;
using CodexChatSync.Core.Models;

namespace CodexChatSync.Core.Sync;

public sealed class SyncOrchestrator
{
    private readonly CodexStoreReader _reader = new();
    private readonly CodexStoreWriter _writer = new();

    private static string GetManifestCachePath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "CodexChatSync", "manifest-cache.json");
    }

    public LocalChatStore LoadLocalStore(SyncConfig config, bool? includeArchived = null) =>
        _reader.Read(config.ResolveCodexHomePath(), includeArchived ?? config.IncludeArchivedByDefault);

    public async Task<(LocalChatStore Local, SyncManifest Remote, List<SyncDiffItem> Diff)> GetGitHubStatusAsync(
        SyncConfig config,
        HttpClient? httpClient = null,
        CancellationToken ct = default)
    {
        var (local, remote, diff, _) = await GetGitHubStatusCachedAsync(config, httpClient, ct);
        return (local, remote, diff);
    }

    public async Task<(LocalChatStore Local, SyncManifest Remote, List<SyncDiffItem> Diff, bool UsedCache)> GetGitHubStatusCachedAsync(
        SyncConfig config,
        HttpClient? httpClient = null,
        CancellationToken ct = default)
    {
        var local = LoadLocalStore(config);
        var cachedManifest = TryLoadCachedManifest();

        using var transport = new GitHubApiTransport(config.GitHub, httpClient);
        var (remote, etag, fromCache) = await transport.FetchManifestCachedAsync(
            config.GitHub.LastManifestETag,
            cachedManifest,
            ct);

        if (!fromCache && !string.IsNullOrWhiteSpace(etag))
        {
            config.GitHub.LastManifestETag = etag;
            SaveCachedManifest(remote);
            ConfigStore.Save(config);
        }

        var diff = SyncDiffEngine.ComputeDiff(local.Threads, remote, computeContentDigests: true);
        return (local, remote, diff, fromCache);
    }

    /// <summary>
    /// 1-click bidirectional sync: pulls remote-only/remote-newer chats and pushes local-only/local-newer chats.
    /// Conflicts follow explicit resolutions (defaulting to Skip).
    /// </summary>
    public async Task<SyncOperationResult> SyncAsync(
        SyncConfig config,
        ImportOptions importOptions,
        ISet<string>? selectedThreadIds = null,
        IDictionary<string, ConflictResolution>? conflictResolutions = null,
        IProgress<string>? progress = null,
        HttpClient? httpClient = null,
        CancellationToken ct = default)
    {
        var combined = new SyncOperationResult { Operation = "sync" };
        if (!config.GitHub.IsConfigured)
        {
            combined.Success = false;
            combined.Errors.Add("GitHub no está configurado. Define owner, repo y token primero.");
            return combined;
        }

        var local = LoadLocalStore(config);
        using var transport = new GitHubApiTransport(config.GitHub, httpClient);
        var remote = await transport.FetchManifestAsync(ct);
        var diff = SyncDiffEngine.ComputeDiff(local.Threads, remote, computeContentDigests: true);

        var pullIds = new List<string>();
        var pushThreads = new List<CodexThread>();

        foreach (var item in diff)
        {
            if (selectedThreadIds is not null && !selectedThreadIds.Contains(item.ThreadId))
                continue;

            switch (item.Status)
            {
                case SyncItemStatus.RemoteOnly:
                case SyncItemStatus.RemoteNewer:
                    if (item.Remote is not null) pullIds.Add(item.ThreadId);
                    break;
                case SyncItemStatus.LocalOnly:
                case SyncItemStatus.LocalNewer:
                    if (item.Local is not null) pushThreads.Add(item.Local);
                    break;
                case SyncItemStatus.Conflict:
                    var res = conflictResolutions is not null && conflictResolutions.TryGetValue(item.ThreadId, out var r)
                        ? r
                        : ConflictResolution.Skip;
                    if (res == ConflictResolution.UseRemote && item.Remote is not null)
                        pullIds.Add(item.ThreadId);
                    else if (res == ConflictResolution.KeepLocal && item.Local is not null)
                        pushThreads.Add(item.Local);
                    else
                        combined.SkippedCount++;
                    break;
            }
        }

        if (pullIds.Count == 0 && pushThreads.Count == 0)
        {
            combined.Messages.Add("Todo está sincronizado. No hay cambios pendientes.");
            return combined;
        }

        if (pullIds.Count > 0)
        {
            progress?.Report($"Bajando {pullIds.Count} chat(s) desde GitHub...");
            var bundles = await transport.DownloadThreadsAsync(remote, pullIds, progress, ct);
            var pullRes = _writer.ImportBundles(config.ResolveCodexHomePath(), bundles, importOptions);
            MergeResult(combined, pullRes);
            if (!pullRes.Success)
                return combined;
        }

        if (pushThreads.Count > 0)
        {
            progress?.Report($"Subiendo {pushThreads.Count} chat(s) hacia GitHub...");
            var pushRes = await transport.PushThreadsAsync(pushThreads, null, progress, ct);
            MergeResult(combined, pushRes);
        }

        if (combined.Success && !importOptions.DryRun)
        {
            config.LastSyncAtUtc = DateTimeOffset.UtcNow;
            config.GitHub.LastManifestETag = null;
            ConfigStore.Save(config);
        }

        return combined;
    }

    private static void MergeResult(SyncOperationResult target, SyncOperationResult source)
    {
        target.Success &= source.Success;
        target.ProcessedCount += source.ProcessedCount;
        target.SkippedCount += source.SkippedCount;
        target.FilesUploaded += source.FilesUploaded;
        target.FilesDownloaded += source.FilesDownloaded;
        target.BackupPath ??= source.BackupPath;
        target.CommitSha ??= source.CommitSha;
        target.Messages.AddRange(source.Messages);
        target.Warnings.AddRange(source.Warnings);
        target.Errors.AddRange(source.Errors);
    }

    private static SyncManifest? TryLoadCachedManifest()
    {
        var path = GetManifestCachePath();
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<SyncManifest>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    private static void SaveCachedManifest(SyncManifest manifest)
    {
        try
        {
            var path = GetManifestCachePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(manifest));
        }
        catch
        {
            // Non-fatal cache write
        }
    }

    public async Task<SyncOperationResult> PushToGitHubAsync(
        SyncConfig config,
        ISet<string>? selectedThreadIds = null,
        string? projectFilter = null,
        bool pushOnlyChanged = true,
        string? commitMessage = null,
        IProgress<string>? progress = null,
        HttpClient? httpClient = null,
        CancellationToken ct = default)
    {
        if (!config.GitHub.IsConfigured)
        {
            return new SyncOperationResult
            {
                Success = false,
                Operation = "push",
                Errors = { "GitHub no está configurado. Define owner, repo y token primero." }
            };
        }

        var local = LoadLocalStore(config);
        using var transport = new GitHubApiTransport(config.GitHub, httpClient);
        var remote = await transport.FetchManifestAsync(ct);
        var diff = SyncDiffEngine.ComputeDiff(local.Threads, remote, computeContentDigests: true);

        var candidates = diff
            .Where(d => d.Local is not null)
            .Where(d => selectedThreadIds is null || selectedThreadIds.Contains(d.ThreadId))
            .Where(d => string.IsNullOrWhiteSpace(projectFilter) ||
                        string.Equals(d.DisplayProject, projectFilter, StringComparison.OrdinalIgnoreCase))
            .Where(d => !pushOnlyChanged || d.Status is SyncItemStatus.LocalOnly or SyncItemStatus.LocalNewer or SyncItemStatus.Conflict)
            .Select(d => d.Local!)
            .ToList();

        if (candidates.Count == 0)
        {
            return new SyncOperationResult
            {
                Success = true,
                Operation = "push",
                Messages = { "Todo está actualizado en GitHub. No hay chats pendientes de subir." }
            };
        }

        var result = await transport.PushThreadsAsync(candidates, commitMessage, progress, ct);
        if (result.Success)
        {
            config.LastSyncAtUtc = DateTimeOffset.UtcNow;
            config.GitHub.LastManifestETag = null;
            ConfigStore.Save(config);
        }

        return result;
    }

    public async Task<SyncOperationResult> PullFromGitHubAsync(
        SyncConfig config,
        ImportOptions importOptions,
        ISet<string>? selectedThreadIds = null,
        string? projectFilter = null,
        bool pullOnlyRemoteUpdates = true,
        IProgress<string>? progress = null,
        HttpClient? httpClient = null,
        CancellationToken ct = default)
    {
        if (!config.GitHub.IsConfigured)
        {
            return new SyncOperationResult
            {
                Success = false,
                Operation = "pull",
                Errors = { "GitHub no está configurado. Define owner, repo y token primero." }
            };
        }

        var local = LoadLocalStore(config);
        using var transport = new GitHubApiTransport(config.GitHub, httpClient);
        var remote = await transport.FetchManifestAsync(ct);
        var diff = SyncDiffEngine.ComputeDiff(local.Threads, remote, computeContentDigests: true);

        var idsToPull = diff
            .Where(d => d.Remote is not null)
            .Where(d => selectedThreadIds is null || selectedThreadIds.Contains(d.ThreadId))
            .Where(d => string.IsNullOrWhiteSpace(projectFilter) ||
                        string.Equals(d.DisplayProject, projectFilter, StringComparison.OrdinalIgnoreCase))
            .Where(d => !pullOnlyRemoteUpdates ||
                        d.Status is SyncItemStatus.RemoteOnly or SyncItemStatus.RemoteNewer ||
                        (importOptions.OverwriteNewerLocal && d.Status is SyncItemStatus.Conflict or SyncItemStatus.LocalNewer))
            .Select(d => d.ThreadId)
            .ToList();

        if (idsToPull.Count == 0)
        {
            return new SyncOperationResult
            {
                Success = true,
                Operation = "pull",
                Messages = { "No hay chats nuevos o más recientes para bajar desde GitHub." }
            };
        }

        List<ThreadBundle> bundles;
        try
        {
            bundles = await transport.DownloadThreadsAsync(remote, idsToPull, progress, ct);
        }
        catch (Exception ex)
        {
            return new SyncOperationResult
            {
                Success = false,
                Operation = "pull",
                Errors = { $"Error descargando desde GitHub: {ex.Message}" }
            };
        }

        var result = _writer.ImportBundles(config.ResolveCodexHomePath(), bundles, importOptions);
        if (result.Success && !importOptions.DryRun)
        {
            config.LastSyncAtUtc = DateTimeOffset.UtcNow;
            config.GitHub.LastManifestETag = null;
            ConfigStore.Save(config);
        }
        return result;
    }

    public SyncOperationResult ExportToZip(
        SyncConfig config,
        string zipPath,
        ISet<string>? selectedThreadIds = null,
        string? projectFilter = null,
        IProgress<string>? progress = null)
    {
        var local = LoadLocalStore(config);
        var selected = local.Threads
            .Where(t => selectedThreadIds is null || selectedThreadIds.Contains(t.Id))
            .Where(t => string.IsNullOrWhiteSpace(projectFilter) ||
                        string.Equals(t.DisplayProject, projectFilter, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return ZipBundleTransport.ExportToZip(zipPath, selected, progress);
    }

    public SyncOperationResult ImportFromZip(
        SyncConfig config,
        string zipPath,
        ImportOptions importOptions,
        ISet<string>? selectedThreadIds = null,
        string? projectFilter = null,
        IProgress<string>? progress = null)
    {
        List<ThreadBundle> bundles;
        try
        {
            var manifest = ZipBundleTransport.ReadManifest(zipPath);
            var ids = manifest.Threads.Values
                .Where(e => selectedThreadIds is null || selectedThreadIds.Contains(e.Id))
                .Where(e => string.IsNullOrWhiteSpace(projectFilter) ||
                            string.Equals(e.ProjectName ?? Path.GetFileName(e.Cwd.TrimEnd('\\', '/')), projectFilter, StringComparison.OrdinalIgnoreCase))
                .Select(e => e.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            bundles = ZipBundleTransport.ReadBundles(zipPath, ids, progress);
        }
        catch (Exception ex)
        {
            return new SyncOperationResult
            {
                Success = false,
                Operation = "import",
                Errors = { $"Error leyendo el archivo ZIP: {ex.Message}" }
            };
        }

        return _writer.ImportBundles(config.ResolveCodexHomePath(), bundles, importOptions);
    }
}
