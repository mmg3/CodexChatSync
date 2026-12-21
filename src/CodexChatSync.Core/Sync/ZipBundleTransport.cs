using System.IO.Compression;
using System.Text.Json;
using CodexChatSync.Core.Models;

namespace CodexChatSync.Core.Sync;

/// <summary>
/// Portable offline ZIP bundle transport. Creates/reads human-inspectable ZIP packages
/// containing manifest.json and per-thread metadata.json + rollout JSONLs.
/// </summary>
public static class ZipBundleTransport
{
    private const string ManifestFileName = "manifest.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static SyncOperationResult ExportToZip(
        string zipPath,
        IReadOnlyList<CodexThread> threads,
        IProgress<string>? progress = null)
    {
        var result = new SyncOperationResult { Operation = "export", OutputPath = zipPath };
        if (threads.Count == 0)
        {
            result.Success = false;
            result.Errors.Add("No se seleccionó ningún chat para exportar.");
            return result;
        }

        var parentDir = Path.GetDirectoryName(Path.GetFullPath(zipPath));
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        var manifest = new SyncManifest
        {
            SchemaVersion = 1,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            SourceMachine = Environment.MachineName
        };

        var tempZip = zipPath + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            using (var fs = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                foreach (var thread in threads)
                {
                    progress?.Report($"Empaquetando: {thread.DisplayTitle}");
                    var (meta, entry, rawFiles) = ThreadBundleBuilder.Build(thread, useGzipStorage: false);
                    manifest.Threads[thread.Id] = entry;

                    // Write metadata.json
                    var metaEntry = archive.CreateEntry($"threads/{thread.Id}/metadata.json", CompressionLevel.Optimal);
                    using (var es = metaEntry.Open())
                        JsonSerializer.Serialize(es, meta, JsonOptions);

                    // Write rollout JSONLs
                    foreach (var desc in entry.Files)
                    {
                        var bytes = rawFiles[desc.RelativePath];
                        var dataEntry = archive.CreateEntry(desc.StoragePath, CompressionLevel.Optimal);
                        using var ds = dataEntry.Open();
                        ds.Write(bytes, 0, bytes.Length);
                        result.FilesUploaded++;
                    }

                    result.ProcessedCount++;
                    result.Messages.Add($"Exportado: {thread.DisplayTitle} ({entry.SegmentCount} archivo(s))");
                }

                // Write manifest.json
                var manifestEntry = archive.CreateEntry(ManifestFileName, CompressionLevel.Optimal);
                using (var ms = manifestEntry.Open())
                    JsonSerializer.Serialize(ms, manifest, JsonOptions);
            }

            File.Move(tempZip, zipPath, overwrite: true);
            result.Messages.Add($"Paquete guardado en: {zipPath} ({new FileInfo(zipPath).Length / 1024.0:N1} KB)");
            return result;
        }
        catch (Exception ex)
        {
            if (File.Exists(tempZip))
                File.Delete(tempZip);
            result.Success = false;
            result.Errors.Add($"Error al crear el ZIP: {ex.Message}");
            return result;
        }
    }

    public static SyncManifest ReadManifest(string zipPath)
    {
        if (!File.Exists(zipPath))
            throw new FileNotFoundException($"No existe el archivo ZIP: {zipPath}", zipPath);

        using var archive = ZipFile.OpenRead(zipPath);
        var entry = archive.GetEntry(ManifestFileName)
            ?? throw new InvalidDataException("El archivo ZIP no contiene manifest.json (no es un paquete válido de CodexChatSync).");

        using var stream = entry.Open();
        return JsonSerializer.Deserialize<SyncManifest>(stream, JsonOptions)
            ?? throw new InvalidDataException("No se pudo interpretar manifest.json.");
    }

    public static List<ThreadBundle> ReadBundles(
        string zipPath,
        ISet<string>? selectedThreadIds = null,
        IProgress<string>? progress = null)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var manifest = ReadManifestFromArchive(archive);
        var bundles = new List<ThreadBundle>();

        foreach (var (threadId, entry) in manifest.Threads)
        {
            if (selectedThreadIds is not null && !selectedThreadIds.Contains(threadId))
                continue;

            progress?.Report($"Leyendo del paquete: {entry.Title}");
            var metaEntry = archive.GetEntry($"threads/{threadId}/metadata.json")
                ?? throw new InvalidDataException($"Falta threads/{threadId}/metadata.json en el paquete.");

            PortableThreadMetadata meta;
            using (var ms = metaEntry.Open())
            {
                meta = JsonSerializer.Deserialize<PortableThreadMetadata>(ms, JsonOptions)
                    ?? throw new InvalidDataException($"Metadatos inválidos para el chat {threadId}.");
            }

            var rawFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var fileDesc in meta.Files)
            {
                var dataEntry = archive.GetEntry(fileDesc.StoragePath)
                    ?? throw new InvalidDataException($"Falta el archivo '{fileDesc.StoragePath}' en el paquete.");

                using var ds = dataEntry.Open();
                using var buf = new MemoryStream();
                ds.CopyTo(buf);
                var bytes = buf.ToArray();

                if (string.Equals(fileDesc.Compression, "gzip", StringComparison.OrdinalIgnoreCase))
                    bytes = ThreadBundleBuilder.DecompressGzip(bytes);

                var actualSha = ThreadBundleBuilder.ComputeSha256Hex(bytes);
                if (!string.Equals(actualSha, fileDesc.RawSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Integridad fallida para '{fileDesc.RelativePath}' (SHA-256 no coincide).");

                rawFiles[fileDesc.RelativePath] = bytes;
            }

            bundles.Add(new ThreadBundle
            {
                Metadata = meta,
                RawRolloutFilesByRelativePath = rawFiles
            });
        }

        return bundles;
    }

    private static SyncManifest ReadManifestFromArchive(ZipArchive archive)
    {
        var entry = archive.GetEntry(ManifestFileName)
            ?? throw new InvalidDataException("El archivo ZIP no contiene manifest.json.");
        using var stream = entry.Open();
        return JsonSerializer.Deserialize<SyncManifest>(stream, JsonOptions)
            ?? throw new InvalidDataException("No se pudo interpretar manifest.json.");
    }
}
