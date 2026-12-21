using CodexChatSync.Core.Models;

namespace CodexChatSync.Core.Sync;

public static class SyncDiffEngine
{
    private const long TimestampToleranceMs = 2000;

    public static List<SyncDiffItem> ComputeDiff(
        IReadOnlyList<CodexThread> localThreads,
        SyncManifest remoteManifest,
        bool computeContentDigests = true)
    {
        var localById = localThreads.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
        var allIds = new HashSet<string>(localById.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var id in remoteManifest.Threads.Keys)
            allIds.Add(id);

        var items = new List<SyncDiffItem>(allIds.Count);

        foreach (var id in allIds)
        {
            localById.TryGetValue(id, out var local);
            remoteManifest.Threads.TryGetValue(id, out var remote);

            if (local is not null && remote is null)
            {
                items.Add(new SyncDiffItem
                {
                    ThreadId = id,
                    Status = SyncItemStatus.LocalOnly,
                    Local = local,
                    Reason = "No existe en el remoto"
                });
                continue;
            }

            if (local is null && remote is not null)
            {
                items.Add(new SyncDiffItem
                {
                    ThreadId = id,
                    Status = SyncItemStatus.RemoteOnly,
                    Remote = remote,
                    Reason = "No existe en este equipo"
                });
                continue;
            }

            if (local is null || remote is null)
                continue;

            var localSize = local.TotalSizeBytes;
            var sameFilesFast = local.Segments.Count == remote.SegmentCount &&
                                localSize == remote.TotalRawSizeBytes;

            if (sameFilesFast && computeContentDigests)
            {
                var localDigest = ThreadBundleBuilder.ComputeLocalThreadDigest(local);
                if (string.Equals(localDigest, remote.ContentDigest, StringComparison.OrdinalIgnoreCase))
                {
                    items.Add(new SyncDiffItem
                    {
                        ThreadId = id,
                        Status = SyncItemStatus.UpToDate,
                        Local = local,
                        Remote = remote,
                        Reason = "Contenido idéntico"
                    });
                    continue;
                }
            }
            else if (sameFilesFast && !computeContentDigests && Math.Abs(local.UpdatedAtMs - remote.UpdatedAtMs) <= TimestampToleranceMs)
            {
                items.Add(new SyncDiffItem
                {
                    ThreadId = id,
                    Status = SyncItemStatus.UpToDate,
                    Local = local,
                    Remote = remote,
                    Reason = "Mismo tamaño y fecha"
                });
                continue;
            }

            // Different content: decide direction by segment count and updatedAtMs
            if (local.Segments.Count > remote.SegmentCount && local.UpdatedAtMs + TimestampToleranceMs >= remote.UpdatedAtMs)
            {
                items.Add(new SyncDiffItem
                {
                    ThreadId = id,
                    Status = SyncItemStatus.LocalNewer,
                    Local = local,
                    Remote = remote,
                    Reason = $"Local tiene más segmentos ({local.Segments.Count} vs {remote.SegmentCount})"
                });
            }
            else if (remote.SegmentCount > local.Segments.Count && remote.UpdatedAtMs + TimestampToleranceMs >= local.UpdatedAtMs)
            {
                items.Add(new SyncDiffItem
                {
                    ThreadId = id,
                    Status = SyncItemStatus.RemoteNewer,
                    Local = local,
                    Remote = remote,
                    Reason = $"Remoto tiene más segmentos ({remote.SegmentCount} vs {local.Segments.Count})"
                });
            }
            else if (local.UpdatedAtMs > remote.UpdatedAtMs + TimestampToleranceMs)
            {
                items.Add(new SyncDiffItem
                {
                    ThreadId = id,
                    Status = SyncItemStatus.LocalNewer,
                    Local = local,
                    Remote = remote,
                    Reason = "Fecha de actualización local más reciente"
                });
            }
            else if (remote.UpdatedAtMs > local.UpdatedAtMs + TimestampToleranceMs)
            {
                items.Add(new SyncDiffItem
                {
                    ThreadId = id,
                    Status = SyncItemStatus.RemoteNewer,
                    Local = local,
                    Remote = remote,
                    Reason = "Fecha de actualización remota más reciente"
                });
            }
            else
            {
                items.Add(new SyncDiffItem
                {
                    ThreadId = id,
                    Status = SyncItemStatus.Conflict,
                    Local = local,
                    Remote = remote,
                    Reason = "Contenido distinto con fecha similar"
                });
            }
        }

        items.Sort((a, b) => b.LatestTimestampUtc.CompareTo(a.LatestTimestampUtc));
        return items;
    }
}
