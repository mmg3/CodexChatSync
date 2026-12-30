using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CodexChatSync.Core.Models;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace CodexChatSync.Core.Codex;

/// <summary>
/// Safely imports portable thread bundles into a target ~/.codex directory:
/// 1. Validates Codex Desktop is not running (unless forced).
/// 2. Creates a timestamped backup of index/DB files.
/// 3. Copies rollout JSONLs (applying path mappings inside session_meta / turn_context).
/// 4. Upserts session_index.jsonl atomically.
/// 5. Upserts state_5.sqlite -> threads (dynamic schema check, FK-safe project mapping).
/// 6. Upserts sqlite/codex.db -> local_thread_catalog & bumps catalog_revision.
/// 7. Clears stale thread_history_1.sqlite projection rows only for modified existing threads.
/// </summary>
public sealed class CodexStoreWriter
{
    private static readonly JsonSerializerOptions JsonLineOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    static CodexStoreWriter()
    {
        Batteries_V2.Init();
    }

    public SyncOperationResult ImportBundles(
        string codexHomePath,
        IReadOnlyList<ThreadBundle> bundles,
        ImportOptions options)
    {
        var result = new SyncOperationResult { Operation = "import" };

        if (bundles.Count == 0)
        {
            result.Messages.Add("No hay chats seleccionados para importar.");
            return result;
        }

        if (!options.DryRun && !options.ForceWhenCodexRunning)
        {
            var running = CodexProcessDetector.GetRunningProcesses();
            if (running.Count > 0)
            {
                result.Success = false;
                result.Errors.Add(
                    $"Codex Desktop está en ejecución ({string.Join(", ", running)}). " +
                    "Ciérralo antes de importar para evitar corrupción de SQLite o usa --force.");
                return result;
            }
        }

        Directory.CreateDirectory(codexHomePath);

        if (!options.DryRun && options.CreateBackup)
        {
            try
            {
                var backup = CodexBackupService.CreateBackup(codexHomePath, "pre-import");
                result.BackupPath = backup.DirectoryPath;
                result.Messages.Add($"Backup creado: {backup.DirectoryPath} ({backup.Files.Count} archivos).");
                var pruned = CodexBackupService.PruneOldBackups(codexHomePath, options.MaxBackupsToKeep);
                if (pruned > 0)
                    result.Messages.Add($"Backups antiguos eliminados: {pruned} (conservando últimos {options.MaxBackupsToKeep}).");
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Errors.Add($"No se pudo crear el backup previo: {ex.Message}");
                return result;
            }
        }

        // Track updated threads so we know which ones need index & optional projection refresh
        var importedEntries = new List<(PortableThreadMetadata Meta, string MappedCwd, string LatestRolloutFullPath, bool HadExistingRolloutChanged)>();

        foreach (var bundle in bundles)
        {
            var meta = bundle.Metadata;
            var mappedCwd = PathMapping.ApplyAll(meta.Cwd, options.PathMappings);
            var hadChanges = false;
            var writtenPaths = new List<string>();

            foreach (var (relativePath, rawBytes) in bundle.RawRolloutFilesByRelativePath)
            {
                var safeRel = ValidateAndNormalizeRelativePath(relativePath);
                var targetFullPath = Path.GetFullPath(Path.Combine(codexHomePath, safeRel.Replace('/', Path.DirectorySeparatorChar)));
                var homeFullPath = Path.GetFullPath(codexHomePath) + Path.DirectorySeparatorChar;
                if (!targetFullPath.StartsWith(homeFullPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Ruta fuera del directorio de Codex bloqueada: {relativePath}");

                var remappedBytes = RolloutPathRemapper.RemapRolloutBytes(rawBytes, options.PathMappings, out var linesMod);

                var existed = File.Exists(targetFullPath);
                var isSame = existed && FilesEqual(targetFullPath, remappedBytes);

                if (options.DryRun)
                {
                    if (!isSame)
                    {
                        var action = existed ? "Actualizar" : "Crear";
                        var remapNote = linesMod > 0 ? $" ({linesMod} líneas remapeadas)" : string.Empty;
                        result.Messages.Add($"[DRY-RUN] {action}: {safeRel}{remapNote}");
                    }
                    writtenPaths.Add(targetFullPath);
                    continue;
                }

                if (!isSame)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(targetFullPath)!);
                    WriteFileAtomic(targetFullPath, remappedBytes);
                    hadChanges = true;
                    result.FilesDownloaded++;
                }

                writtenPaths.Add(targetFullPath);
            }

            // Pick latest rollout path
            string latestFullPath;
            if (!string.IsNullOrWhiteSpace(meta.LatestRolloutRelativePath))
            {
                var safeLatest = ValidateAndNormalizeRelativePath(meta.LatestRolloutRelativePath!);
                latestFullPath = Path.GetFullPath(Path.Combine(codexHomePath, safeLatest.Replace('/', Path.DirectorySeparatorChar)));
            }
            else
            {
                latestFullPath = writtenPaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).LastOrDefault() ?? string.Empty;
            }

            importedEntries.Add((meta, mappedCwd, latestFullPath, hadChanges));
            result.ProcessedCount++;

            if (!options.DryRun)
            {
                var remapInfo = !string.Equals(mappedCwd, meta.Cwd, StringComparison.Ordinal)
                    ? $" [cwd → {mappedCwd}]"
                    : string.Empty;
                result.Messages.Add($"Importado: {meta.Title} ({meta.Id}){remapInfo}");
            }
        }

        if (options.DryRun)
            return result;

        // Upsert session_index.jsonl
        try
        {
            UpsertSessionIndex(codexHomePath, importedEntries);
        }
        catch (Exception ex)
        {
            result.Warnings.Add($"No se pudo actualizar session_index.jsonl: {ex.Message}");
        }

        // Upsert state_5.sqlite
        if (options.UpdateStateDb)
        {
            var stateDbPath = Path.Combine(codexHomePath, "state_5.sqlite");
            if (File.Exists(stateDbPath))
            {
                try
                {
                    UpsertStateDb(stateDbPath, importedEntries);
                }
                catch (Exception ex)
                {
                    result.Warnings.Add($"No se pudo actualizar state_5.sqlite: {ex.Message}");
                }
            }
            else
            {
                result.Warnings.Add("state_5.sqlite no existe en este equipo todavía; los archivos JSONL y session_index.jsonl se copiaron correctamente.");
            }
        }

        // Upsert sqlite/codex.db local_thread_catalog
        if (options.UpdateCatalogDb)
        {
            var catalogDbPath = Path.Combine(codexHomePath, "sqlite", "codex.db");
            if (File.Exists(catalogDbPath))
            {
                try
                {
                    UpsertCatalogDb(catalogDbPath, importedEntries);
                }
                catch (Exception ex)
                {
                    result.Warnings.Add($"No se pudo actualizar sqlite/codex.db: {ex.Message}");
                }
            }
        }

        // Clear stale projection rows ONLY for threads whose rollout bytes changed on disk
        var updatedIds = importedEntries.Where(e => e.HadExistingRolloutChanged).Select(e => e.Meta.Id).ToList();
        if (updatedIds.Count > 0)
        {
            var historyDbPath = Path.Combine(codexHomePath, "thread_history_1.sqlite");
            if (File.Exists(historyDbPath))
            {
                try
                {
                    ClearThreadHistoryProjection(historyDbPath, updatedIds);
                }
                catch (Exception ex)
                {
                    result.Warnings.Add($"Aviso al invalidar caché thread_history_1.sqlite: {ex.Message}");
                }
            }
        }

        return result;
    }

    private static void UpsertSessionIndex(
        string codexHomePath,
        List<(PortableThreadMetadata Meta, string MappedCwd, string LatestRolloutFullPath, bool HadExistingRolloutChanged)> entries)
    {
        var indexPath = Path.Combine(codexHomePath, "session_index.jsonl");
        var orderedIds = new List<string>();
        var linesById = new Dictionary<string, (string RawLine, long UpdatedMs)>(StringComparer.OrdinalIgnoreCase);

        if (File.Exists(indexPath))
        {
            foreach (var line in File.ReadAllLines(indexPath))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                    {
                        var id = idProp.GetString()!;
                        long updMs = 0;
                        if (doc.RootElement.TryGetProperty("updated_at", out var updProp) &&
                            updProp.ValueKind == JsonValueKind.String &&
                            DateTimeOffset.TryParse(updProp.GetString(), out var dto))
                        {
                            updMs = dto.ToUnixTimeMilliseconds();
                        }

                        if (!linesById.ContainsKey(id))
                            orderedIds.Add(id);
                        linesById[id] = (line, updMs);
                    }
                }
                catch (JsonException)
                {
                    // Drop unparseable line? Safer to keep unique key
                    var synth = $"__raw_{orderedIds.Count}";
                    orderedIds.Add(synth);
                    linesById[synth] = (line, 0);
                }
            }
        }

        foreach (var (meta, _, _, _) in entries)
        {
            var dto = meta.UpdatedAtMs > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(meta.UpdatedAtMs).ToUniversalTime()
                : DateTimeOffset.UtcNow;

            var payload = new Dictionary<string, object?>
            {
                ["id"] = meta.Id,
                ["thread_name"] = string.IsNullOrWhiteSpace(meta.Title) ? meta.Id : meta.Title,
                ["updated_at"] = dto.ToString("O")
            };
            var jsonLine = JsonSerializer.Serialize(payload, JsonLineOptions);

            if (!linesById.TryGetValue(meta.Id, out var existing))
            {
                orderedIds.Add(meta.Id);
                linesById[meta.Id] = (jsonLine, meta.UpdatedAtMs);
            }
            else if (meta.UpdatedAtMs >= existing.UpdatedMs || existing.UpdatedMs == 0)
            {
                // Only overwrite existing title/timestamp if imported metadata is newer or equal
                linesById[meta.Id] = (jsonLine, meta.UpdatedAtMs);
            }
        }

        var output = new StringBuilder();
        foreach (var id in orderedIds)
            output.Append(linesById[id].RawLine).Append('\n');

        WriteFileAtomic(indexPath, Encoding.UTF8.GetBytes(output.ToString()));
    }

    private static void UpsertStateDb(
        string stateDbPath,
        List<(PortableThreadMetadata Meta, string MappedCwd, string LatestRolloutFullPath, bool HadExistingRolloutChanged)> entries)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = stateDbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString();

        using var conn = new SqliteConnection(cs);
        conn.Open();

        var tables = CodexStoreReader.GetTables(conn);
        if (!tables.Contains("threads"))
            return;

        var columns = new HashSet<string>(CodexStoreReader.GetColumns(conn, "threads"), StringComparer.OrdinalIgnoreCase);

        // Load local projects to resolve FK-safe project_id from mapped cwd
        var projectRoots = new List<(string ProjectId, string RootNorm)>();
        if (tables.Contains("projects") && tables.Contains("project_roots"))
        {
            using var pcmd = conn.CreateCommand();
            pcmd.CommandText = "SELECT pr.project_id, pr.path FROM project_roots pr INNER JOIN projects p ON p.id = pr.project_id;";
            using var pr = pcmd.ExecuteReader();
            while (pr.Read())
                projectRoots.Add((pr.GetString(0), PathMapping.NormalizeForMatch(pr.GetString(1)).TrimEnd('\\')));
        }

        // Grab target machine's existing account IDs (if any) so imported threads stay owned cleanly
        string? localCreatorUserId = null;
        string? localCreatorAccountId = null;
        if (columns.Contains("creator_user_id") && columns.Contains("creator_account_id"))
        {
            using var acmd = conn.CreateCommand();
            acmd.CommandText = "SELECT creator_user_id, creator_account_id FROM threads WHERE creator_user_id IS NOT NULL LIMIT 1;";
            using var ar = acmd.ExecuteReader();
            if (ar.Read())
            {
                localCreatorUserId = ar.IsDBNull(0) ? null : ar.GetString(0);
                localCreatorAccountId = ar.IsDBNull(1) ? null : ar.GetString(1);
            }
        }

        using var tx = conn.BeginTransaction();
        foreach (var (meta, mappedCwd, latestFullPath, _) in entries)
        {
            var rolloutPathForDb = OperatingSystem.IsWindows() && !latestFullPath.StartsWith(@"\\?\", StringComparison.Ordinal)
                ? @"\\?\" + latestFullPath
                : latestFullPath;

            var createdMs = meta.CreatedAtMs > 0 ? meta.CreatedAtMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var updatedMs = meta.UpdatedAtMs > 0 ? meta.UpdatedAtMs : createdMs;
            var recencyMs = meta.RecencyAtMs > 0 ? meta.RecencyAtMs : updatedMs;

            var matchedProjectId = MatchProjectId(mappedCwd, projectRoots);

            var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["id"] = meta.Id,
                ["rollout_path"] = rolloutPathForDb,
                ["created_at"] = createdMs / 1000,
                ["updated_at"] = updatedMs / 1000,
                ["created_at_ms"] = createdMs,
                ["updated_at_ms"] = updatedMs,
                ["recency_at"] = recencyMs / 1000,
                ["recency_at_ms"] = recencyMs,
                ["source"] = string.IsNullOrWhiteSpace(meta.Source) ? "vscode" : meta.Source,
                ["thread_source"] = meta.ThreadSource ?? "user",
                ["model_provider"] = string.IsNullOrWhiteSpace(meta.ModelProvider) ? "openai" : meta.ModelProvider,
                ["model"] = meta.Model,
                ["reasoning_effort"] = meta.ReasoningEffort,
                ["cwd"] = mappedCwd,
                ["title"] = string.IsNullOrWhiteSpace(meta.Title) ? meta.Id : meta.Title,
                ["name"] = meta.Name,
                ["preview"] = !string.IsNullOrWhiteSpace(meta.Preview) ? meta.Preview : meta.Title,
                ["first_user_message"] = meta.FirstUserMessage ?? string.Empty,
                ["sandbox_policy"] = string.IsNullOrWhiteSpace(meta.SandboxPolicy) ? "{\"type\":\"read-only\"}" : meta.SandboxPolicy,
                ["approval_mode"] = string.IsNullOrWhiteSpace(meta.ApprovalMode) ? "on-request" : meta.ApprovalMode,
                ["memory_mode"] = string.IsNullOrWhiteSpace(meta.MemoryMode) ? "enabled" : meta.MemoryMode,
                ["history_mode"] = string.IsNullOrWhiteSpace(meta.HistoryMode) ? "paginated" : meta.HistoryMode,
                ["cli_version"] = meta.CliVersion ?? string.Empty,
                ["originator"] = meta.Originator ?? "Codex Desktop",
                ["tokens_used"] = meta.TokensUsed,
                ["has_user_event"] = meta.HasUserEvent ? 1 : 0,
                ["archived"] = meta.Archived ? 1 : 0,
                ["archived_at"] = meta.ArchivedAt,
                ["is_pinned"] = meta.IsPinned ? 1 : 0,
                ["git_sha"] = meta.GitSha,
                ["git_branch"] = meta.GitBranch,
                ["git_origin_url"] = meta.GitOriginUrl,
                ["project_id"] = matchedProjectId,
                ["creator_user_id"] = localCreatorUserId,
                ["creator_account_id"] = localCreatorAccountId
            };

            var filteredCols = values.Keys.Where(columns.Contains).ToList();
            var colList = string.Join(", ", filteredCols.Select(c => $"\"{c}\""));
            var paramList = string.Join(", ", filteredCols.Select((_, i) => $"$p{i}"));
            var updateList = string.Join(", ", filteredCols.Where(c => !c.Equals("id", StringComparison.OrdinalIgnoreCase)).Select(c => $"\"{c}\" = excluded.\"{c}\""));

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"INSERT INTO threads ({colList}) VALUES ({paramList}) ON CONFLICT(id) DO UPDATE SET {updateList};";
            for (var i = 0; i < filteredCols.Count; i++)
                cmd.Parameters.AddWithValue($"$p{i}", values[filteredCols[i]] ?? DBNull.Value);

            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static void UpsertCatalogDb(
        string catalogDbPath,
        List<(PortableThreadMetadata Meta, string MappedCwd, string LatestRolloutFullPath, bool HadExistingRolloutChanged)> entries)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = catalogDbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString();

        using var conn = new SqliteConnection(cs);
        conn.Open();

        var tables = CodexStoreReader.GetTables(conn);
        if (!tables.Contains("local_thread_catalog"))
            return;

        var columns = new HashSet<string>(CodexStoreReader.GetColumns(conn, "local_thread_catalog"), StringComparer.OrdinalIgnoreCase);

        // Compute next observation sequence
        long nextSeq = 1;
        using (var seqCmd = conn.CreateCommand())
        {
            seqCmd.CommandText = "SELECT COALESCE(MAX(observation_sequence), 0) + 1 FROM local_thread_catalog WHERE host_id = 'local';";
            nextSeq = Convert.ToInt64(seqCmd.ExecuteScalar() ?? 1L);
        }

        using var tx = conn.BeginTransaction();

        if (tables.Contains("local_thread_catalog_hosts"))
        {
            using var hcmd = conn.CreateCommand();
            hcmd.Transaction = tx;
            hcmd.CommandText = "INSERT OR IGNORE INTO local_thread_catalog_hosts (host_id, host_kind) VALUES ('local', 'local');";
            hcmd.ExecuteNonQuery();
        }

        foreach (var (meta, mappedCwd, _, _) in entries)
        {
            var createdSec = (meta.CreatedAtMs > 0 ? meta.CreatedAtMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 1000.0;
            var updatedSec = (meta.UpdatedAtMs > 0 ? meta.UpdatedAtMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 1000.0;
            var recencySec = (meta.RecencyAtMs > 0 ? meta.RecencyAtMs : meta.UpdatedAtMs) / 1000.0;

            var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["host_id"] = "local",
                ["thread_id"] = meta.Id,
                ["display_title"] = string.IsNullOrWhiteSpace(meta.Title) ? meta.Id : meta.Title,
                ["source_created_at"] = createdSec,
                ["source_updated_at"] = updatedSec,
                ["source_recency_at"] = recencySec > 0 ? recencySec : updatedSec,
                ["cwd"] = mappedCwd,
                ["source_kind"] = string.IsNullOrWhiteSpace(meta.Source) ? "vscode" : meta.Source,
                ["source_detail"] = null,
                ["model_provider"] = string.IsNullOrWhiteSpace(meta.ModelProvider) ? "openai" : meta.ModelProvider,
                ["git_branch"] = meta.GitBranch,
                ["observation_sequence"] = nextSeq++,
                ["missing_candidate"] = 0,
                ["thread_source"] = meta.ThreadSource ?? "user",
                ["pending_observed_title"] = 0,
                ["originator"] = meta.Originator ?? "Codex Desktop"
            };

            var filteredCols = values.Keys.Where(columns.Contains).ToList();
            var colList = string.Join(", ", filteredCols.Select(c => $"\"{c}\""));
            var paramList = string.Join(", ", filteredCols.Select((_, i) => $"$p{i}"));
            var updateList = string.Join(", ", filteredCols
                .Where(c => !c.Equals("host_id", StringComparison.OrdinalIgnoreCase) && !c.Equals("thread_id", StringComparison.OrdinalIgnoreCase))
                .Select(c => $"\"{c}\" = excluded.\"{c}\""));

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"INSERT INTO local_thread_catalog ({colList}) VALUES ({paramList}) ON CONFLICT(host_id, thread_id) DO UPDATE SET {updateList};";
            for (var i = 0; i < filteredCols.Count; i++)
                cmd.Parameters.AddWithValue($"$p{i}", values[filteredCols[i]] ?? DBNull.Value);

            cmd.ExecuteNonQuery();
        }

        if (tables.Contains("local_thread_catalog_metadata"))
        {
            using var mcmd = conn.CreateCommand();
            mcmd.Transaction = tx;
            mcmd.CommandText = "UPDATE local_thread_catalog_metadata SET catalog_revision = catalog_revision + 1 WHERE id = 1;";
            mcmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    private static void ClearThreadHistoryProjection(string historyDbPath, IReadOnlyList<string> threadIds)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = historyDbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString();

        using var conn = new SqliteConnection(cs);
        conn.Open();

        var tables = CodexStoreReader.GetTables(conn);
        using var tx = conn.BeginTransaction();
        foreach (var table in new[] { "thread_history_projection_state", "thread_items", "thread_turns", "thread_realtime_items" })
        {
            if (!tables.Contains(table)) continue;
            foreach (var id in threadIds)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $"DELETE FROM \"{table}\" WHERE thread_id = $id;";
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    private static string? MatchProjectId(string cwd, List<(string ProjectId, string RootNorm)> projectRoots)
    {
        var cwdNorm = PathMapping.NormalizeForMatch(cwd).TrimEnd('\\');
        string? bestId = null;
        var bestLen = -1;

        foreach (var (projectId, rootNorm) in projectRoots)
        {
            if (rootNorm.Length == 0) continue;
            var match = cwdNorm.Equals(rootNorm, StringComparison.OrdinalIgnoreCase) ||
                        cwdNorm.StartsWith(rootNorm + "\\", StringComparison.OrdinalIgnoreCase);
            if (match && rootNorm.Length > bestLen)
            {
                bestId = projectId;
                bestLen = rootNorm.Length;
            }
        }

        return bestId;
    }

    private static string ValidateAndNormalizeRelativePath(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrWhiteSpace(normalized) ||
            normalized.Contains("..", StringComparison.Ordinal) ||
            Path.IsPathRooted(relativePath))
        {
            throw new InvalidOperationException($"Ruta relativa no segura en el paquete: {relativePath}");
        }

        if (!normalized.StartsWith("sessions/", StringComparison.OrdinalIgnoreCase) &&
            !normalized.StartsWith("archived_sessions/", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Solo se permiten archivos bajo sessions/ o archived_sessions/: {relativePath}");
        }

        return normalized;
    }

    private static bool FilesEqual(string path, byte[] expected)
    {
        var info = new FileInfo(path);
        if (info.Length != expected.Length)
            return false;

        var existing = File.ReadAllBytes(path);
        return existing.AsSpan().SequenceEqual(expected);
    }

    private static void WriteFileAtomic(string targetPath, byte[] bytes)
    {
        var tempPath = targetPath + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        File.WriteAllBytes(tempPath, bytes);
        File.Move(tempPath, targetPath, overwrite: true);
    }
}
