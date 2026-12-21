using CodexChatSync.Core.Codex;
using CodexChatSync.Core.Models;
using CodexChatSync.Core.Sync;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using Xunit;

namespace CodexChatSync.Tests;

public sealed class CodexStoreRoundTripTests : IDisposable
{
    private readonly string _root;
    private readonly string _srcHome;
    private readonly string _dstHome;

    public CodexStoreRoundTripTests()
    {
        Batteries_V2.Init();
        _root = Path.Combine(Path.GetTempPath(), "CodexChatSyncRT_" + Guid.NewGuid().ToString("N"));
        _srcHome = Path.Combine(_root, "src-codex");
        _dstHome = Path.Combine(_root, "dst-codex");
        Directory.CreateDirectory(_srcHome);
        Directory.CreateDirectory(_dstHome);
    }

    [Fact]
    public void ExportZip_AndImportIntoAnotherCodexHome_RemapsCwdAndUpdatesAllIndexes()
    {
        const string threadId = "01a2806e-6168-7a92-b752-0877ddac81a2";
        const string segId = "01a280f0-cc35-7993-a207-4e92b342a5e6";
        var srcProjectRoot = @"C:\Users\alice\Documents\Timeouts";
        var dstProjectRoot = @"C:\Users\bob\Work\Timeouts";

        // Build source fake ~/.codex with 2 rollout segments
        var dayDir = Path.Combine(_srcHome, "sessions", "2026", "12", "16");
        Directory.CreateDirectory(dayDir);
        var seg1 = Path.Combine(dayDir, $"rollout-2026-12-16T14-57-27-{threadId}.jsonl");
        var seg2 = Path.Combine(dayDir, $"rollout-2026-12-16T17-19-54-{threadId}_{segId}.jsonl");
        File.WriteAllText(seg1,
            "{\"timestamp\":\"2026-12-16T19:57:27Z\",\"type\":\"session_meta\",\"payload\":{\"id\":\"" + threadId + "\",\"cwd\":\"C:\\\\Users\\\\alice\\\\Documents\\\\Timeouts\\\\App1\",\"runtime_workspace_roots\":[\"C:\\\\Users\\\\alice\\\\Documents\\\\Timeouts\\\\App1\"],\"originator\":\"Codex Desktop\",\"cli_version\":\"0.178.0\",\"source\":\"vscode\",\"model_provider\":\"openai\"}}\n");
        File.WriteAllText(seg2,
            "{\"timestamp\":\"2026-12-16T22:19:54Z\",\"type\":\"session_meta\",\"payload\":{\"id\":\"" + threadId + "\",\"cwd\":\"C:\\\\Users\\\\alice\\\\Documents\\\\Timeouts\\\\App1\",\"originator\":\"Codex Desktop\",\"cli_version\":\"0.178.0\",\"source\":\"vscode\",\"model_provider\":\"openai\"}}\n" +
            """{"timestamp":"2026-12-16T22:20:00Z","type":"response_item","payload":{"role":"user","content":[{"type":"input_text","text":"Hola mundo"}]}}""" + "\n");

        File.WriteAllText(Path.Combine(_srcHome, "session_index.jsonl"),
            "{\"id\":\"" + threadId + "\",\"thread_name\":\"Migración Codex\",\"updated_at\":\"2026-12-16T22:20:00.000Z\"}\n");

        CreateStateDb(_srcHome, "proj-src", "TimeOuts", srcProjectRoot, threadId, seg2, "Migración Codex", srcProjectRoot + @"\App1", "user-alice", "acct-alice");
        CreateCatalogDb(_srcHome, 5);

        // Build destination fake ~/.codex with its own project root and user account
        CreateStateDb(_dstHome, "proj-dst", "TimeOutsLocal", dstProjectRoot, null, null, null, null, "user-bob", "acct-bob");
        CreateCatalogDb(_dstHome, 10);

        // 1. Read source store
        var reader = new CodexStoreReader();
        var srcStore = reader.Read(_srcHome);
        Assert.Single(srcStore.Threads);
        var srcThread = srcStore.Threads[0];
        Assert.Equal("Migración Codex", srcThread.Title);
        Assert.Equal("TimeOuts", srcThread.ProjectName);
        Assert.Equal(2, srcThread.Segments.Count);

        // 2. Export to ZIP
        var zipPath = Path.Combine(_root, "chats.zip");
        var exportRes = ZipBundleTransport.ExportToZip(zipPath, [srcThread]);
        Assert.True(exportRes.Success);
        Assert.True(File.Exists(zipPath));

        // 3. Dry-run import first
        var bundles = ZipBundleTransport.ReadBundles(zipPath);
        var writer = new CodexStoreWriter();
        var dryRunRes = writer.ImportBundles(_dstHome, bundles, new ImportOptions
        {
            DryRun = true,
            ForceWhenCodexRunning = true,
            PathMappings = [new PathMapping { SourcePrefix = srcProjectRoot, TargetPrefix = dstProjectRoot }]
        });
        Assert.True(dryRunRes.Success);
        Assert.False(File.Exists(Path.Combine(_dstHome, "sessions", "2026", "12", "16", Path.GetFileName(seg1))));

        // 4. Real import with path remapping
        var importRes = writer.ImportBundles(_dstHome, bundles, new ImportOptions
        {
            DryRun = false,
            ForceWhenCodexRunning = true,
            CreateBackup = true,
            UpdateStateDb = true,
            UpdateCatalogDb = true,
            PathMappings = [new PathMapping { SourcePrefix = srcProjectRoot, TargetPrefix = dstProjectRoot }]
        });
        Assert.True(importRes.Success, string.Join("; ", importRes.Errors));
        Assert.NotNull(importRes.BackupPath);
        Assert.True(Directory.Exists(importRes.BackupPath));

        // 5. Verify imported store reads back cleanly with remapped cwd & project_id & creator IDs
        var dstStore = reader.Read(_dstHome);
        var imported = Assert.Single(dstStore.Threads);
        Assert.Equal(threadId, imported.Id);
        Assert.Equal("Migración Codex", imported.Title);
        Assert.Equal(dstProjectRoot + @"\App1", imported.Cwd);
        Assert.Equal("proj-dst", imported.ProjectId);
        Assert.Equal("TimeOutsLocal", imported.ProjectName);
        Assert.Equal(2, imported.Segments.Count);

        // Verify rollout file contents were remapped
        var dstSeg1Text = File.ReadAllText(Path.Combine(_dstHome, "sessions", "2026", "12", "16", Path.GetFileName(seg1)));
        Assert.Contains(@"C:\\Users\\bob\\Work\\Timeouts\\App1", dstSeg1Text);

        // Verify creator_user_id preserved target machine's user, and codex.db catalog_revision bumped
        using (var c = new SqliteConnection($"Data Source={Path.Combine(_dstHome, "state_5.sqlite")};Mode=ReadOnly;Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT creator_user_id, rollout_path FROM threads WHERE id = '{threadId}';";
            using var r = cmd.ExecuteReader();
            Assert.True(r.Read());
            Assert.Equal("user-bob", r.GetString(0));
            Assert.Contains(Path.GetFileName(seg2), r.GetString(1));
        }

        using (var c2 = new SqliteConnection($"Data Source={Path.Combine(_dstHome, "sqlite", "codex.db")};Mode=ReadOnly;Pooling=False"))
        {
            c2.Open();
            using var cmd = c2.CreateCommand();
            cmd.CommandText = "SELECT catalog_revision FROM local_thread_catalog_metadata WHERE id = 1;";
            Assert.Equal(11L, Convert.ToInt64(cmd.ExecuteScalar()));

            using var cmd2 = c2.CreateCommand();
            cmd2.CommandText = $"SELECT display_title, cwd FROM local_thread_catalog WHERE host_id='local' AND thread_id='{threadId}';";
            using var r2 = cmd2.ExecuteReader();
            Assert.True(r2.Read());
            Assert.Equal("Migración Codex", r2.GetString(0));
            Assert.Equal(dstProjectRoot + @"\App1", r2.GetString(1));
        }
    }

    private static void CreateStateDb(
        string home,
        string projId,
        string projName,
        string projRoot,
        string? threadId,
        string? rolloutPath,
        string? title,
        string? cwd,
        string creatorUser,
        string creatorAccount)
    {
        var dbPath = Path.Combine(home, "state_5.sqlite");
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE projects (id TEXT PRIMARY KEY, name TEXT NOT NULL, metadata TEXT NOT NULL DEFAULT '{}', position INTEGER NOT NULL, created_at_ms INTEGER NOT NULL, updated_at_ms INTEGER NOT NULL);
            CREATE TABLE project_roots (project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE, position INTEGER NOT NULL, path TEXT NOT NULL, PRIMARY KEY (project_id, position));
            CREATE TABLE threads (
                id TEXT PRIMARY KEY, rollout_path TEXT NOT NULL, created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL,
                source TEXT NOT NULL, model_provider TEXT NOT NULL, cwd TEXT NOT NULL, title TEXT NOT NULL,
                sandbox_policy TEXT NOT NULL, approval_mode TEXT NOT NULL, tokens_used INTEGER NOT NULL DEFAULT 0,
                has_user_event INTEGER NOT NULL DEFAULT 0, archived INTEGER NOT NULL DEFAULT 0, archived_at INTEGER,
                git_sha TEXT, git_branch TEXT, git_origin_url TEXT, cli_version TEXT NOT NULL DEFAULT '',
                first_user_message TEXT NOT NULL DEFAULT '', memory_mode TEXT NOT NULL DEFAULT 'enabled',
                model TEXT, reasoning_effort TEXT, created_at_ms INTEGER, updated_at_ms INTEGER, thread_source TEXT,
                preview TEXT NOT NULL DEFAULT '', recency_at INTEGER NOT NULL DEFAULT 0, recency_at_ms INTEGER NOT NULL DEFAULT 0,
                history_mode TEXT NOT NULL DEFAULT 'legacy', name TEXT, is_pinned INTEGER NOT NULL DEFAULT 0,
                project_id TEXT REFERENCES projects(id) ON DELETE SET NULL, originator TEXT,
                creator_user_id TEXT, creator_account_id TEXT
            );
            """;
        cmd.ExecuteNonQuery();

        using var pcmd = conn.CreateCommand();
        pcmd.CommandText = "INSERT INTO projects VALUES ($pid, $pname, '{}', 0, 1000, 1000); INSERT INTO project_roots VALUES ($pid, 0, $proot);";
        pcmd.Parameters.AddWithValue("$pid", projId);
        pcmd.Parameters.AddWithValue("$pname", projName);
        pcmd.Parameters.AddWithValue("$proot", projRoot);
        pcmd.ExecuteNonQuery();

        var seedId = threadId ?? "00000000-0000-0000-0000-000000000001";
        var seedPath = rolloutPath ?? Path.Combine(home, "sessions", "dummy.jsonl");
        using var tcmd = conn.CreateCommand();
        tcmd.CommandText = """
            INSERT INTO threads (id, rollout_path, created_at, updated_at, source, model_provider, cwd, title, sandbox_policy, approval_mode, created_at_ms, updated_at_ms, preview, recency_at, recency_at_ms, history_mode, project_id, originator, creator_user_id, creator_account_id)
            VALUES ($id, $path, 1797440000, 1797440100, 'vscode', 'openai', $cwd, $title, '{}', 'on-request', 1797440000000, 1797440100000, $title, 1797440100, 1797440100000, 'paginated', $pid, 'Codex Desktop', $cu, $ca);
            """;
        tcmd.Parameters.AddWithValue("$id", seedId);
        tcmd.Parameters.AddWithValue("$path", @"\\?\" + seedPath);
        tcmd.Parameters.AddWithValue("$cwd", cwd ?? projRoot);
        tcmd.Parameters.AddWithValue("$title", title ?? "Seed");
        tcmd.Parameters.AddWithValue("$pid", projId);
        tcmd.Parameters.AddWithValue("$cu", creatorUser);
        tcmd.Parameters.AddWithValue("$ca", creatorAccount);
        tcmd.ExecuteNonQuery();
    }

    private static void CreateCatalogDb(string home, long initialRevision)
    {
        var dbDir = Path.Combine(home, "sqlite");
        Directory.CreateDirectory(dbDir);
        using var conn = new SqliteConnection($"Data Source={Path.Combine(dbDir, "codex.db")};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            CREATE TABLE local_thread_catalog_hosts (host_id TEXT PRIMARY KEY, host_kind TEXT NOT NULL);
            CREATE TABLE local_thread_catalog_metadata (id INTEGER PRIMARY KEY CHECK (id = 1), catalog_revision INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE local_thread_catalog (
                host_id TEXT NOT NULL, thread_id TEXT NOT NULL, display_title TEXT NOT NULL,
                source_created_at REAL NOT NULL, source_updated_at REAL NOT NULL, cwd TEXT,
                source_kind TEXT NOT NULL, source_detail TEXT, model_provider TEXT, git_branch TEXT,
                observation_sequence INTEGER NOT NULL, missing_candidate INTEGER NOT NULL DEFAULT 0,
                thread_source TEXT, source_recency_at REAL NOT NULL DEFAULT 0, pending_observed_title INTEGER NOT NULL DEFAULT 0,
                project_id TEXT, originator TEXT, PRIMARY KEY (host_id, thread_id)
            );
            INSERT INTO local_thread_catalog_hosts VALUES ('local', 'local');
            INSERT INTO local_thread_catalog_metadata VALUES (1, {initialRevision});
            """;
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
