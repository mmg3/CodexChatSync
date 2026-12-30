using CodexChatSync.Core.Codex;
using CodexChatSync.Core.Models;
using Xunit;

namespace CodexChatSync.Tests;

public sealed class MaintenanceAndExportTests : IDisposable
{
    private readonly string _tempDir;

    public MaintenanceAndExportTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "CodexMaint_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void PruneOldBackups_KeepsOnlyConfiguredCount()
    {
        var root = CodexBackupService.GetBackupsRoot(_tempDir);
        for (var i = 1; i <= 5; i++)
        {
            var dir = Path.Combine(root, $"2026120{i}-120000-000-pre-import");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "session_index.jsonl"), "{}");
        }

        var removed = CodexBackupService.PruneOldBackups(_tempDir, maxToKeep: 2);
        Assert.Equal(3, removed);

        var remaining = CodexBackupService.ListBackups(_tempDir);
        Assert.Equal(2, remaining.Count);
        Assert.Equal("20261205-120000-000-pre-import", remaining[0].Id);
        Assert.Equal("20261204-120000-000-pre-import", remaining[1].Id);
    }

    [Fact]
    public void UpsertSessionIndex_DoesNotOverwriteNewerLocalTitle()
    {
        const string threadId = "01a2806e-6168-7a92-b752-0877ddac81a2";
        var newerTime = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var olderTime = newerTime.AddDays(-2);

        File.WriteAllText(
            Path.Combine(_tempDir, "session_index.jsonl"),
            "{\"id\":\"" + threadId + "\",\"thread_name\":\"Título Más Nuevo\",\"updated_at\":\"" + newerTime.ToString("O") + "\"}\n");

        var writer = new CodexStoreWriter();
        var bundle = new ThreadBundle
        {
            Metadata = new PortableThreadMetadata
            {
                Id = threadId,
                Title = "Título Antiguo",
                UpdatedAtMs = olderTime.ToUnixTimeMilliseconds(),
                CreatedAtMs = olderTime.ToUnixTimeMilliseconds(),
                Cwd = _tempDir
            },
            RawRolloutFilesByRelativePath = new Dictionary<string, byte[]>()
        };

        var res = writer.ImportBundles(_tempDir, [bundle], new ImportOptions
        {
            ForceWhenCodexRunning = true,
            CreateBackup = false,
            UpdateStateDb = false,
            UpdateCatalogDb = false
        });
        Assert.True(res.Success);

        var text = File.ReadAllText(Path.Combine(_tempDir, "session_index.jsonl"));
        Assert.Contains("Título Más Nuevo", text);
        Assert.DoesNotContain("Título Antiguo", text);
    }

    [Fact]
    public void RenderMarkdown_IncludesMetadataAndTurns()
    {
        var rollout = Path.Combine(_tempDir, "rollout-2026-12-30T10-00-00-01a27c0c-f688-7dc3-baf4-78918e52f9ec.jsonl");
        File.WriteAllLines(rollout,
        [
            """{"timestamp":"2026-12-30T10:00:00Z","type":"response_item","payload":{"role":"user","content":[{"type":"input_text","text":"Resume este proyecto"}]}}""",
            """{"timestamp":"2026-12-30T10:00:05Z","type":"response_item","payload":{"role":"assistant","content":[{"type":"output_text","text":"Es un sincronizador de chats en .NET 10."}]}}"""
        ]);

        var thread = new CodexThread
        {
            Id = "01a27c0c-f688-7dc3-baf4-78918e52f9ec",
            Title = "Demo Markdown",
            ProjectName = "TimeOuts",
            Cwd = @"C:\Repo\Demo",
            Model = "gpt-5",
            GitBranch = "main",
            Segments =
            {
                new RolloutSegment
                {
                    RelativePath = "sessions/demo.jsonl",
                    FullPath = rollout,
                    SizeBytes = new FileInfo(rollout).Length,
                    LastWriteUtc = DateTimeOffset.UtcNow
                }
            }
        };

        var md = ThreadMarkdownExporter.RenderMarkdown(thread);
        Assert.Contains("# Demo Markdown", md);
        Assert.Contains("`gpt-5`", md);
        Assert.Contains("`main`", md);
        Assert.Contains("## Tú", md);
        Assert.Contains("Resume este proyecto", md);
        Assert.Contains("## Codex", md);
        Assert.Contains("Es un sincronizador de chats en .NET 10.", md);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
