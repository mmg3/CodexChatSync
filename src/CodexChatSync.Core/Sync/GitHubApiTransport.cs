using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CodexChatSync.Core.Models;
using CodexChatSync.Core.Security;

namespace CodexChatSync.Core.Sync;

/// <summary>
/// Synchronizes Codex chat bundles directly with a private GitHub repository via REST API,
/// using Git Trees/Blobs/Commits for atomic multi-file pushes without requiring git CLI.
/// </summary>
public sealed class GitHubApiTransport : IDisposable
{
    private const int MaxBlobWarningBytes = 50 * 1024 * 1024;
    private const string ManifestFileName = "manifest.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly GitHubSyncSettings _settings;
    private readonly HttpClient _http;
    private readonly bool _ownsClient;
    private readonly string _basePath;

    public GitHubApiTransport(GitHubSyncSettings settings, HttpClient? httpClient = null)
    {
        _settings = settings;
        _ownsClient = httpClient is null;
        _http = httpClient ?? new HttpClient();
        _basePath = NormalizeBasePath(settings.BasePath);

        if (_http.BaseAddress is null)
            _http.BaseAddress = new Uri(settings.ApiBaseUrl.TrimEnd('/') + "/");

        _http.DefaultRequestHeaders.UserAgent.Clear();
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("CodexChatSync", "1.0"));
        _http.DefaultRequestHeaders.Accept.Clear();
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        _http.DefaultRequestHeaders.Remove("X-GitHub-Api-Version");
        _http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");

        var token = SecretProtector.Unprotect(settings.ProtectedToken);
        if (string.IsNullOrWhiteSpace(token))
            token = Environment.GetEnvironmentVariable("CODEX_SYNC_GITHUB_TOKEN") ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(token))
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public async Task<(bool Ok, string Message)> TestConnectionAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.GetAsync($"repos/{_settings.Owner}/{_settings.Repo}", ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                return (false, "Token de GitHub inválido o expirado (401).");
            if (resp.StatusCode == HttpStatusCode.Forbidden)
                return (false, "Acceso denegado (403). Verifica permisos de 'Contents: Read and write' en tu token.");
            if (resp.StatusCode == HttpStatusCode.NotFound)
                return (false, $"Repositorio '{_settings.RepoFullName}' no encontrado o el token no tiene acceso.");
            if (!resp.IsSuccessStatusCode)
                return (false, $"GitHub respondió {(int)resp.StatusCode}: {await resp.Content.ReadAsStringAsync(ct)}");

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var isPrivate = doc.RootElement.TryGetProperty("private", out var priv) && priv.GetBoolean();
            var defaultBranch = doc.RootElement.TryGetProperty("default_branch", out var db) ? db.GetString() : _settings.Branch;
            var privacyLabel = isPrivate ? "privado" : "PÚBLICO (¡precaución! usa uno privado para tus chats)";
            return (true, $"Conectado a {_settings.RepoFullName} ({privacyLabel}, rama por defecto: {defaultBranch}).");
        }
        catch (Exception ex)
        {
            return (false, $"Error de conexión con GitHub: {ex.Message}");
        }
    }

    public async Task<SyncManifest> FetchManifestAsync(CancellationToken ct = default)
    {
        var (manifest, _, _) = await FetchManifestCachedAsync(null, null, ct);
        return manifest;
    }

    public async Task<(SyncManifest Manifest, string? ETag, bool FromCache)> FetchManifestCachedAsync(
        string? knownETag,
        SyncManifest? cachedManifest,
        CancellationToken ct = default)
    {
        var manifestPath = RepoPath(ManifestFileName);
        var url = $"repos/{_settings.Owner}/{_settings.Repo}/contents/{EscapePath(manifestPath)}?ref={Uri.EscapeDataString(_settings.Branch)}";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(knownETag) && cachedManifest is not null)
            req.Headers.TryAddWithoutValidation("If-None-Match", knownETag);

        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.NotModified && cachedManifest is not null)
            return (cachedManifest, knownETag, true);

        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
            return (new SyncManifest { SchemaVersion = 1, SourceMachine = string.Empty }, null, false);

        await EnsureSuccessAsync(resp, "leer manifest.json en GitHub", ct);

        var etag = resp.Headers.ETag?.Tag;
        var bytes = await ReadGitHubContentBytesAsync(resp, ct);
        var manifest = JsonSerializer.Deserialize<SyncManifest>(bytes, JsonOptions)
            ?? new SyncManifest { SchemaVersion = 1 };
        return (manifest, etag, false);
    }

    public async Task<SyncOperationResult> PushThreadsAsync(
        IReadOnlyList<CodexThread> threadsToPush,
        string? commitMessage = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var result = new SyncOperationResult { Operation = "push" };
        if (threadsToPush.Count == 0)
        {
            result.Messages.Add("No hay chats para subir.");
            return result;
        }

        try
        {
            // 1. Ensure branch exists (bootstrap empty repository if needed)
            var (branchCommitSha, baseTreeSha) = await EnsureBranchHeadAsync(ct);

            // 2. Fetch existing manifest so selective pushes merge cleanly without erasing other PCs' chats
            var manifest = await FetchManifestAsync(ct);

            var treeEntries = new List<object>();

            foreach (var thread in threadsToPush)
            {
                progress?.Report($"Preparando: {thread.DisplayTitle}");
                var (meta, entry, rawFiles) = ThreadBundleBuilder.Build(thread, useGzipStorage: true);

                manifest.Threads.TryGetValue(thread.Id, out var existingEntry);

                foreach (var desc in entry.Files)
                {
                    // Skip upload if remote already has the exact same raw SHA & blob SHA
                    var prevFile = existingEntry?.Files.FirstOrDefault(f =>
                        string.Equals(f.RelativePath, desc.RelativePath, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(f.RawSha256, desc.RawSha256, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(f.GitBlobSha));

                    if (prevFile is not null)
                    {
                        desc.GitBlobSha = prevFile.GitBlobSha;
                        desc.StoredSizeBytes = prevFile.StoredSizeBytes;
                        result.SkippedCount++;
                        continue;
                    }

                    var rawBytes = rawFiles[desc.RelativePath];
                    var compressed = ThreadBundleBuilder.CompressGzip(rawBytes);
                    if (compressed.Length > MaxBlobWarningBytes)
                        result.Warnings.Add($"Archivo grande ({compressed.Length / (1024 * 1024):N1} MB comprimido): {desc.RelativePath}");

                    var repoStoragePath = RepoPath(desc.StoragePath);

                    progress?.Report($"Subiendo ({compressed.Length / 1024.0:N0} KB): {Path.GetFileName(desc.RelativePath)}");
                    var uploadedSha = await CreateBlobAsync(compressed, ct);
                    desc.GitBlobSha = uploadedSha;
                    desc.StoredSizeBytes = compressed.LongLength;
                    result.FilesUploaded++;

                    treeEntries.Add(new
                    {
                        path = repoStoragePath,
                        mode = "100644",
                        type = "blob",
                        sha = uploadedSha
                    });
                }

                // Upload thread metadata.json
                var metaJson = JsonSerializer.SerializeToUtf8Bytes(meta, JsonOptions);
                var metaSha = await CreateBlobAsync(metaJson, ct);
                treeEntries.Add(new
                {
                    path = RepoPath($"threads/{thread.Id}/metadata.json"),
                    mode = "100644",
                    type = "blob",
                    sha = metaSha
                });

                manifest.Threads[thread.Id] = entry;
                result.ProcessedCount++;
                result.Messages.Add($"Preparado para commit: {thread.DisplayTitle} ({entry.SegmentCount} archivo(s))");
            }

            // 3. Upload merged manifest.json
            manifest.UpdatedAtUtc = DateTimeOffset.UtcNow;
            manifest.SourceMachine = Environment.MachineName;
            var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
            var manifestSha = await CreateBlobAsync(manifestBytes, ct);
            treeEntries.Add(new
            {
                path = RepoPath(ManifestFileName),
                mode = "100644",
                type = "blob",
                sha = manifestSha
            });

            // 4. Create tree, commit, and fast-forward branch ref atomically
            progress?.Report("Creando commit en GitHub...");
            var newTreeSha = await CreateTreeAsync(baseTreeSha, treeEntries, ct);
            var message = string.IsNullOrWhiteSpace(commitMessage)
                ? $"Sync {result.ProcessedCount} Codex chat(s) from {Environment.MachineName}"
                : commitMessage!;
            var newCommitSha = await CreateCommitAsync(message, newTreeSha, branchCommitSha, ct);
            await UpdateBranchRefAsync(newCommitSha, ct);

            result.CommitSha = newCommitSha;
            result.Messages.Add($"Push completado en {_settings.RepoFullName}@{_settings.Branch} (commit {newCommitSha[..Math.Min(7, newCommitSha.Length)]}).");
            return result;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Errors.Add(ex.Message);
            return result;
        }
    }

    public async Task<List<ThreadBundle>> DownloadThreadsAsync(
        SyncManifest remoteManifest,
        IReadOnlyList<string> threadIds,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var bundles = new List<ThreadBundle>();

        foreach (var threadId in threadIds)
        {
            if (!remoteManifest.Threads.TryGetValue(threadId, out var entry))
                continue;

            progress?.Report($"Descargando metadatos: {entry.Title}");
            var metaBytes = await DownloadFileBytesAsync(RepoPath($"threads/{threadId}/metadata.json"), ct);
            var meta = JsonSerializer.Deserialize<PortableThreadMetadata>(metaBytes, JsonOptions)
                ?? throw new InvalidDataException($"Metadatos inválidos en GitHub para {threadId}.");

            var rawFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var fileDesc in meta.Files)
            {
                progress?.Report($"Descargando: {Path.GetFileName(fileDesc.RelativePath)}");
                var storedBytes = await DownloadFileBytesAsync(RepoPath(fileDesc.StoragePath), ct);
                var rawBytes = string.Equals(fileDesc.Compression, "gzip", StringComparison.OrdinalIgnoreCase)
                    ? ThreadBundleBuilder.DecompressGzip(storedBytes)
                    : storedBytes;

                var actualSha = ThreadBundleBuilder.ComputeSha256Hex(rawBytes);
                if (!string.Equals(actualSha, fileDesc.RawSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Error de integridad SHA-256 al descargar '{fileDesc.RelativePath}'.");

                rawFiles[fileDesc.RelativePath] = rawBytes;
            }

            bundles.Add(new ThreadBundle
            {
                Metadata = meta,
                RawRolloutFilesByRelativePath = rawFiles
            });
        }

        return bundles;
    }

    private async Task<(string CommitSha, string TreeSha)> EnsureBranchHeadAsync(CancellationToken ct)
    {
        var refUrl = $"repos/{_settings.Owner}/{_settings.Repo}/git/ref/heads/{Uri.EscapeDataString(_settings.Branch)}";
        using var resp = await _http.GetAsync(refUrl, ct);

        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
        {
            // Bootstrap empty repository with an initial README so Git Data API works
            var readmePath = string.IsNullOrEmpty(_basePath) ? "README.md" : $"{_basePath}/README.md";
            var readmeText = "# Codex Chat Sync\n\nRepositorio privado de sincronización de chats de Codex Desktop.\n";
            var body = new
            {
                message = "Initialize CodexChatSync repository",
                content = Convert.ToBase64String(Encoding.UTF8.GetBytes(readmeText)),
                branch = _settings.Branch
            };
            using var initResp = await _http.PutAsync(
                $"repos/{_settings.Owner}/{_settings.Repo}/contents/{EscapePath(readmePath)}",
                JsonContent(body),
                ct);
            await EnsureSuccessAsync(initResp, "inicializar el repositorio vacío en GitHub", ct);

            using var initDoc = JsonDocument.Parse(await initResp.Content.ReadAsStringAsync(ct));
            var initCommitSha = initDoc.RootElement.GetProperty("commit").GetProperty("sha").GetString()!;
            var initTreeSha = await GetCommitTreeShaAsync(initCommitSha, ct);
            return (initCommitSha, initTreeSha);
        }

        await EnsureSuccessAsync(resp, $"obtener la rama '{_settings.Branch}' en GitHub", ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var commitSha = doc.RootElement.GetProperty("object").GetProperty("sha").GetString()!;
        var treeSha = await GetCommitTreeShaAsync(commitSha, ct);
        return (commitSha, treeSha);
    }

    private async Task<string> GetCommitTreeShaAsync(string commitSha, CancellationToken ct)
    {
        using var resp = await _http.GetAsync($"repos/{_settings.Owner}/{_settings.Repo}/git/commits/{commitSha}", ct);
        await EnsureSuccessAsync(resp, "leer el commit actual en GitHub", ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.GetProperty("tree").GetProperty("sha").GetString()!;
    }

    private async Task<string> CreateBlobAsync(byte[] bytes, CancellationToken ct)
    {
        var body = new
        {
            content = Convert.ToBase64String(bytes),
            encoding = "base64"
        };
        using var resp = await _http.PostAsync($"repos/{_settings.Owner}/{_settings.Repo}/git/blobs", JsonContent(body), ct);
        await EnsureSuccessAsync(resp, "subir archivo (blob) a GitHub", ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.GetProperty("sha").GetString()!;
    }

    private async Task<string> CreateTreeAsync(string baseTreeSha, List<object> entries, CancellationToken ct)
    {
        var body = new
        {
            base_tree = baseTreeSha,
            tree = entries
        };
        using var resp = await _http.PostAsync($"repos/{_settings.Owner}/{_settings.Repo}/git/trees", JsonContent(body), ct);
        await EnsureSuccessAsync(resp, "crear árbol de archivos en GitHub", ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.GetProperty("sha").GetString()!;
    }

    private async Task<string> CreateCommitAsync(string message, string treeSha, string parentCommitSha, CancellationToken ct)
    {
        var body = new
        {
            message,
            tree = treeSha,
            parents = new[] { parentCommitSha }
        };
        using var resp = await _http.PostAsync($"repos/{_settings.Owner}/{_settings.Repo}/git/commits", JsonContent(body), ct);
        await EnsureSuccessAsync(resp, "crear commit en GitHub", ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.GetProperty("sha").GetString()!;
    }

    private async Task UpdateBranchRefAsync(string newCommitSha, CancellationToken ct)
    {
        var body = new
        {
            sha = newCommitSha,
            force = false
        };
        using var req = new HttpRequestMessage(HttpMethod.Patch, $"repos/{_settings.Owner}/{_settings.Repo}/git/refs/heads/{Uri.EscapeDataString(_settings.Branch)}")
        {
            Content = JsonContent(body)
        };
        using var resp = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, "actualizar la rama en GitHub (puede haber un push simultáneo, reintenta)", ct);
    }

    private async Task<byte[]> DownloadFileBytesAsync(string repoRelativePath, CancellationToken ct)
    {
        var url = $"repos/{_settings.Owner}/{_settings.Repo}/contents/{EscapePath(repoRelativePath)}?ref={Uri.EscapeDataString(_settings.Branch)}";
        using var resp = await _http.GetAsync(url, ct);
        await EnsureSuccessAsync(resp, $"descargar '{repoRelativePath}' desde GitHub", ct);
        return await ReadGitHubContentBytesAsync(resp, ct);
    }

    private async Task<byte[]> ReadGitHubContentBytesAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("encoding", out var encProp) &&
            encProp.GetString() == "base64" &&
            root.TryGetProperty("content", out var contentProp))
        {
            var b64 = contentProp.GetString()!.Replace("\n", "").Replace("\r", "");
            if (b64.Length > 0)
                return Convert.FromBase64String(b64);
        }

        // For files > 1 MB, GitHub contents API omits inline content and provides git blob sha
        if (root.TryGetProperty("sha", out var shaProp) && shaProp.GetString() is { Length: > 0 } blobSha)
        {
            using var blobResp = await _http.GetAsync($"repos/{_settings.Owner}/{_settings.Repo}/git/blobs/{blobSha}", ct);
            await EnsureSuccessAsync(blobResp, "descargar blob grande desde GitHub", ct);
            using var blobDoc = JsonDocument.Parse(await blobResp.Content.ReadAsStringAsync(ct));
            var b64 = blobDoc.RootElement.GetProperty("content").GetString()!.Replace("\n", "").Replace("\r", "");
            return Convert.FromBase64String(b64);
        }

        throw new InvalidDataException("Respuesta inesperada de la API de contenidos de GitHub.");
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage resp, string action, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode)
            return;

        var detail = await resp.Content.ReadAsStringAsync(ct);
        var msg = resp.StatusCode switch
        {
            HttpStatusCode.Unauthorized => $"No autorizado (401) al {action}. Verifica tu token de GitHub.",
            HttpStatusCode.Forbidden => $"Acceso denegado (403) al {action}. Revisa permisos del token o límite de API.",
            HttpStatusCode.NotFound => $"No encontrado (404) al {action}. Verifica owner/repo/rama.",
            HttpStatusCode.UnprocessableEntity => $"GitHub rechazó la operación (422) al {action}: {detail}",
            _ => $"Error HTTP {(int)resp.StatusCode} al {action}: {detail}"
        };
        throw new HttpRequestException(msg, null, resp.StatusCode);
    }

    private static StringContent JsonContent(object payload) =>
        new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    private string RepoPath(string relativePath)
    {
        var clean = relativePath.Replace('\\', '/').TrimStart('/');
        return string.IsNullOrEmpty(_basePath) ? clean : $"{_basePath}/{clean}";
    }

    private static string NormalizeBasePath(string basePath) =>
        (basePath ?? string.Empty).Replace('\\', '/').Trim().Trim('/');

    private static string EscapePath(string repoPath) =>
        string.Join("/", repoPath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));

    public void Dispose()
    {
        if (_ownsClient)
            _http.Dispose();
    }
}
