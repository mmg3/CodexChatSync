using System.Text.Json;
using CodexChatSync.Core.Models;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace CodexChatSync.Core.Codex;

/// <summary>
/// Reads local Codex Desktop chats from sessions/, archived_sessions/, session_index.jsonl,
/// state_5.sqlite, and sqlite/codex.db in strictly read-only mode.
/// Never reads auth.json or secret credentials.
/// </summary>
public sealed class CodexStoreReader
{
    static CodexStoreReader()
    {
        Batteries_V2.Init();
    }

    public LocalChatStore Read(string codexHomePath, bool includeArchived = true)
    {
        var warnings = new List<string>();
        var threadsById = new Dictionary<string, CodexThread>(StringComparer.OrdinalIgnoreCase);
        var projects = new List<CodexProject>();
        var projectsById = new Dictionary<string, CodexProject>(StringComparer.OrdinalIgnoreCase);

        if (!Directory.Exists(codexHomePath))
        {
            warnings.Add($"No existe el directorio de Codex: {codexHomePath}");
            return new LocalChatStore { CodexHomePath = codexHomePath, Warnings = warnings };
        }

        // 1. Scan rollout JSONLs (source of truth)
        ScanRolloutDirectory(codexHomePath, "sessions", isArchivedDir: false, threadsById);
        if (includeArchived)
            ScanRolloutDirectory(codexHomePath, "archived_sessions", isArchivedDir: true, threadsById);

        // 2. Overlay session_index.jsonl (titles & updated_at)
        var sessionIndexPath = Path.Combine(codexHomePath, "session_index.jsonl");
        var hasSessionIndex = File.Exists(sessionIndexPath);
        if (hasSessionIndex)
            ReadSessionIndex(sessionIndexPath, threadsById, warnings);

        // 3. Overlay state_5.sqlite (rich metadata, projects, archive flags, pin status)
        var stateDbPath = Path.Combine(codexHomePath, "state_5.sqlite");
        var hasStateDb = File.Exists(stateDbPath);
        if (hasStateDb)
            ReadStateDb(stateDbPath, threadsById, projects, projectsById, warnings);

        // 4. Overlay sqlite/codex.db local_thread_catalog (display_title fallback for local host only)
        var catalogDbPath = Path.Combine(codexHomePath, "sqlite", "codex.db");
        var hasCatalogDb = File.Exists(catalogDbPath);
        if (hasCatalogDb)
            ReadCatalogDb(catalogDbPath, threadsById, warnings);

        // 5. Finalize derived fields for every discovered thread
        var threads = new List<CodexThread>();
        foreach (var thread in threadsById.Values)
        {
            // Keep only threads that have at least one rollout file on disk
            if (thread.Segments.Count == 0)
                continue;

            if (!includeArchived && thread.Archived)
                continue;

            thread.Segments.Sort((a, b) =>
            {
                var c = string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase);
                return c;
            });

            if (string.IsNullOrWhiteSpace(thread.LatestRolloutRelativePath))
                thread.LatestRolloutRelativePath = thread.Segments[^1].RelativePath;

            if (string.IsNullOrWhiteSpace(thread.ProjectName) && !string.IsNullOrWhiteSpace(thread.Cwd))
                thread.ProjectName = ResolveProjectNameByCwd(thread.Cwd, projects);

            if (thread.CreatedAtMs == 0)
            {
                var minTs = thread.Segments.Min(s => s.TimestampUtc ?? s.LastWriteUtc);
                thread.CreatedAtMs = minTs.ToUnixTimeMilliseconds();
            }

            if (thread.UpdatedAtMs == 0)
            {
                var maxTs = thread.Segments.Max(s => s.LastWriteUtc);
                thread.UpdatedAtMs = maxTs.ToUnixTimeMilliseconds();
            }

            if (thread.RecencyAtMs == 0)
                thread.RecencyAtMs = thread.UpdatedAtMs;

            threads.Add(thread);
        }

        threads.Sort((a, b) => b.UpdatedAtMs.CompareTo(a.UpdatedAtMs));

        return new LocalChatStore
        {
            CodexHomePath = codexHomePath,
            HasStateDb = hasStateDb,
            HasCatalogDb = hasCatalogDb,
            HasSessionIndex = hasSessionIndex,
            Projects = projects,
            Threads = threads,
            Warnings = warnings
        };
    }

    private static void ScanRolloutDirectory(
        string codexHomePath,
        string subDir,
        bool isArchivedDir,
        Dictionary<string, CodexThread> threadsById)
    {
        var dir = Path.Combine(codexHomePath, subDir);
        if (!Directory.Exists(dir))
            return;

        foreach (var file in Directory.EnumerateFiles(dir, "*.jsonl", SearchOption.AllDirectories))
        {
            var fi = new FileInfo(file);
            var parsed = RolloutFileParser.ParseFileName(fi.Name);
            var meta = RolloutFileParser.ReadSessionMeta(file, scanFirstUserMessage: false);

            var threadId = parsed?.ThreadId ?? meta.ThreadId?.ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(threadId))
                continue;

            var relPath = Path.GetRelativePath(codexHomePath, file).Replace('\\', '/');

            if (!threadsById.TryGetValue(threadId, out var thread))
            {
                thread = new CodexThread { Id = threadId };
                threadsById[threadId] = thread;
            }

            thread.Segments.Add(new RolloutSegment
            {
                RelativePath = relPath,
                FullPath = fi.FullName,
                SegmentId = parsed?.SegmentId,
                SizeBytes = fi.Length,
                TimestampUtc = meta.TimestampUtc ?? parsed?.TimestampUtc,
                LastWriteUtc = fi.LastWriteTimeUtc,
                IsArchivedLocation = isArchivedDir
            });

            if (isArchivedDir)
                thread.Archived = true;

            if (string.IsNullOrWhiteSpace(thread.Cwd) && !string.IsNullOrWhiteSpace(meta.Cwd))
                thread.Cwd = meta.Cwd!;
            if (string.IsNullOrWhiteSpace(thread.CliVersion) && !string.IsNullOrWhiteSpace(meta.CliVersion))
                thread.CliVersion = meta.CliVersion!;
            if (string.IsNullOrWhiteSpace(thread.Originator) && !string.IsNullOrWhiteSpace(meta.Originator))
                thread.Originator = meta.Originator;
            if (string.IsNullOrWhiteSpace(thread.Source) && !string.IsNullOrWhiteSpace(meta.Source))
                thread.Source = meta.Source!;
            if (string.IsNullOrWhiteSpace(thread.ThreadSource) && !string.IsNullOrWhiteSpace(meta.ThreadSource))
                thread.ThreadSource = meta.ThreadSource;
            if (string.IsNullOrWhiteSpace(thread.ModelProvider) && !string.IsNullOrWhiteSpace(meta.ModelProvider))
                thread.ModelProvider = meta.ModelProvider!;
            if (!string.IsNullOrWhiteSpace(meta.HistoryMode))
                thread.HistoryMode = meta.HistoryMode!;
        }
    }

    private static void ReadSessionIndex(
        string sessionIndexPath,
        Dictionary<string, CodexThread> threadsById,
        List<string> warnings)
    {
        try
        {
            using var fs = new FileStream(sessionIndexPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.String)
                        continue;

                    var id = idProp.GetString()!;
                    if (!threadsById.TryGetValue(id, out var thread))
                        continue;

                    if (root.TryGetProperty("thread_name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                    {
                        var title = nameProp.GetString();
                        if (!string.IsNullOrWhiteSpace(title))
                            thread.Title = title!;
                    }

                    if (root.TryGetProperty("updated_at", out var updProp) && updProp.ValueKind == JsonValueKind.String &&
                        DateTimeOffset.TryParse(updProp.GetString(), out var dto))
                    {
                        var ms = dto.ToUnixTimeMilliseconds();
                        if (ms > thread.UpdatedAtMs)
                            thread.UpdatedAtMs = ms;
                    }
                }
                catch (JsonException)
                {
                    // Skip malformed line
                }
            }
        }
        catch (Exception ex)
        {
            warnings.Add($"No se pudo leer session_index.jsonl: {ex.Message}");
        }
    }

    private static void ReadStateDb(
        string stateDbPath,
        Dictionary<string, CodexThread> threadsById,
        List<CodexProject> projects,
        Dictionary<string, CodexProject> projectsById,
        List<string> warnings)
    {
        try
        {
            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = stateDbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();

            using var conn = new SqliteConnection(cs);
            conn.Open();

            // Read projects if tables exist
            var tables = GetTables(conn);
            if (tables.Contains("projects"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT id, name FROM projects ORDER BY position ASC, id ASC;";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var proj = new CodexProject
                    {
                        Id = r.GetString(0),
                        Name = r.GetString(1)
                    };
                    projects.Add(proj);
                    projectsById[proj.Id] = proj;
                }
            }

            if (tables.Contains("project_roots"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT project_id, path FROM project_roots ORDER BY project_id, position ASC;";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var pid = r.GetString(0);
                    var path = r.GetString(1);
                    if (projectsById.TryGetValue(pid, out var proj))
                        proj.Roots.Add(path);
                }
            }

            if (!tables.Contains("threads"))
                return;

            var cols = GetColumns(conn, "threads");
            using var tcmd = conn.CreateCommand();
            tcmd.CommandText = $"SELECT {string.Join(", ", cols.Select(c => $"\"{c}\""))} FROM threads;";
            using var tr = tcmd.ExecuteReader();
            while (tr.Read())
            {
                var row = ReadRow(tr, cols);
                var id = GetStr(row, "id");
                if (string.IsNullOrWhiteSpace(id) || !threadsById.TryGetValue(id, out var thread))
                    continue;

                var title = GetStr(row, "title");
                if (!string.IsNullOrWhiteSpace(title))
                    thread.Title = title!;

                thread.Name = GetStr(row, "name") ?? thread.Name;
                thread.Preview = GetStr(row, "preview") ?? thread.Preview;
                thread.FirstUserMessage = GetStr(row, "first_user_message") ?? thread.FirstUserMessage;
                thread.Cwd = GetStr(row, "cwd") ?? thread.Cwd;
                thread.ProjectId = GetStr(row, "project_id") ?? thread.ProjectId;
                if (thread.ProjectId is not null && projectsById.TryGetValue(thread.ProjectId, out var proj))
                    thread.ProjectName = proj.Name;

                thread.Source = GetStr(row, "source") ?? thread.Source;
                thread.ThreadSource = GetStr(row, "thread_source") ?? thread.ThreadSource;
                thread.ModelProvider = GetStr(row, "model_provider") ?? thread.ModelProvider;
                thread.Model = GetStr(row, "model") ?? thread.Model;
                thread.ReasoningEffort = GetStr(row, "reasoning_effort") ?? thread.ReasoningEffort;
                thread.Originator = GetStr(row, "originator") ?? thread.Originator;
                thread.CliVersion = GetStr(row, "cli_version") ?? thread.CliVersion;
                thread.HistoryMode = GetStr(row, "history_mode") ?? thread.HistoryMode;
                thread.SandboxPolicy = GetStr(row, "sandbox_policy") ?? thread.SandboxPolicy;
                thread.ApprovalMode = GetStr(row, "approval_mode") ?? thread.ApprovalMode;
                thread.MemoryMode = GetStr(row, "memory_mode") ?? thread.MemoryMode;
                thread.TokensUsed = GetLong(row, "tokens_used") ?? thread.TokensUsed;
                thread.HasUserEvent = (GetLong(row, "has_user_event") ?? 1) != 0;
                thread.Archived = (GetLong(row, "archived") ?? 0) != 0 || thread.Archived;
                thread.ArchivedAt = GetLong(row, "archived_at") ?? thread.ArchivedAt;
                thread.IsPinned = (GetLong(row, "is_pinned") ?? 0) != 0;
                thread.GitSha = GetStr(row, "git_sha") ?? thread.GitSha;
                thread.GitBranch = GetStr(row, "git_branch") ?? thread.GitBranch;
                thread.GitOriginUrl = GetStr(row, "git_origin_url") ?? thread.GitOriginUrl;

                var createdMs = GetLong(row, "created_at_ms") ?? ((GetLong(row, "created_at") ?? 0) * 1000);
                var updatedMs = GetLong(row, "updated_at_ms") ?? ((GetLong(row, "updated_at") ?? 0) * 1000);
                var recencyMs = GetLong(row, "recency_at_ms") ?? ((GetLong(row, "recency_at") ?? 0) * 1000);

                if (createdMs > 0) thread.CreatedAtMs = createdMs;
                if (updatedMs > 0) thread.UpdatedAtMs = updatedMs;
                if (recencyMs > 0) thread.RecencyAtMs = recencyMs;

                var rolloutPath = GetStr(row, "rollout_path");
                if (!string.IsNullOrWhiteSpace(rolloutPath))
                {
                    var stripped = PathMapping.StripExtendedPrefix(rolloutPath!);
                    var rootDir = Path.GetDirectoryName(stateDbPath)!;
                    var pathComparison = OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase
                        : StringComparison.Ordinal;
                    if (stripped.StartsWith(rootDir, pathComparison))
                    {
                        thread.LatestRolloutRelativePath = Path.GetRelativePath(rootDir, stripped).Replace('\\', '/');
                    }
                }
            }
        }
        catch (Exception ex)
        {
            warnings.Add($"No se pudo leer state_5.sqlite: {ex.Message}");
        }
    }

    private static void ReadCatalogDb(
        string catalogDbPath,
        Dictionary<string, CodexThread> threadsById,
        List<string> warnings)
    {
        try
        {
            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = catalogDbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();

            using var conn = new SqliteConnection(cs);
            conn.Open();

            var tables = GetTables(conn);
            if (!tables.Contains("local_thread_catalog"))
                return;

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT thread_id, display_title, cwd, git_branch FROM local_thread_catalog WHERE host_id = 'local';";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var id = r.GetString(0);
                if (!threadsById.TryGetValue(id, out var thread))
                    continue;

                if (!r.IsDBNull(1) && string.IsNullOrWhiteSpace(thread.Title))
                    thread.Title = r.GetString(1);
                if (!r.IsDBNull(2) && string.IsNullOrWhiteSpace(thread.Cwd))
                    thread.Cwd = r.GetString(2);
                if (!r.IsDBNull(3) && string.IsNullOrWhiteSpace(thread.GitBranch))
                    thread.GitBranch = r.GetString(3);
            }
        }
        catch (Exception ex)
        {
            warnings.Add($"No se pudo leer sqlite/codex.db: {ex.Message}");
        }
    }

    public static string? ResolveProjectNameByCwd(string cwd, IReadOnlyList<CodexProject> projects)
    {
        var cwdNorm = PathMapping.NormalizeForMatch(cwd).TrimEnd('\\');
        CodexProject? best = null;
        var bestLen = -1;

        foreach (var project in projects)
        {
            foreach (var root in project.Roots)
            {
                var rootNorm = PathMapping.NormalizeForMatch(root).TrimEnd('\\');
                if (rootNorm.Length == 0) continue;

                var match = cwdNorm.Equals(rootNorm, StringComparison.OrdinalIgnoreCase) ||
                            cwdNorm.StartsWith(rootNorm + "\\", StringComparison.OrdinalIgnoreCase);
                if (match && rootNorm.Length > bestLen)
                {
                    best = project;
                    bestLen = rootNorm.Length;
                }
            }
        }

        return best?.Name;
    }

    internal static HashSet<string> GetTables(SqliteConnection conn)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table';";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            set.Add(r.GetString(0));
        return set;
    }

    internal static List<string> GetColumns(SqliteConnection conn, string tableName)
    {
        var list = new List<string>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{tableName}\");";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(r.GetString(1));
        return list;
    }

    private static Dictionary<string, object?> ReadRow(SqliteDataReader r, List<string> cols)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < cols.Count; i++)
            dict[cols[i]] = r.IsDBNull(i) ? null : r.GetValue(i);
        return dict;
    }

    private static string? GetStr(Dictionary<string, object?> row, string key) =>
        row.TryGetValue(key, out var v) && v is not null ? Convert.ToString(v) : null;

    private static long? GetLong(Dictionary<string, object?> row, string key)
    {
        if (!row.TryGetValue(key, out var v) || v is null)
            return null;
        return v switch
        {
            long l => l,
            int i => i,
            double d => (long)d,
            _ => long.TryParse(Convert.ToString(v), out var parsed) ? parsed : null
        };
    }
}
