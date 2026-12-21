using CodexChatSync.Core.Codex;
using CodexChatSync.Core.Models;

namespace CodexChatSync.Core.Sync;

public sealed class SyncOrchestrator
{
    private readonly CodexStoreReader _reader = new();
    private readonly CodexStoreWriter _writer = new();

    public LocalChatStore LoadLocalStore(SyncConfig config, bool? includeArchived = null) =>
        _reader.Read(config.ResolveCodexHomePath(), includeArchived ?? config.IncludeArchivedByDefault);

    public async Task<(LocalChatStore Local, SyncManifest Remote, List<SyncDiffItem> Diff)> GetGitHubStatusAsync(
        SyncConfig config,
        HttpClient? httpClient = null,
        CancellationToken ct = default)
    {
        var local = LoadLocalStore(config);
        using var transport = new GitHubApiTransport(config.GitHub, httpClient);
        var remote = await transport.FetchManifestAsync(ct);
        var diff = SyncDiffEngine.ComputeDiff(local.Threads, remote, computeContentDigests: true);
        return (local, remote, diff);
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
