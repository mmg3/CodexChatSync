using CodexChatSync.Core.Codex;
using CodexChatSync.Core.Models;
using Xunit;

namespace CodexChatSync.Tests;

public sealed class ThreadPreviewReaderTests : IDisposable
{
    private readonly string _tempDir;

    public ThreadPreviewReaderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "CodexPreview_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void ReadPreview_ExtractsUserAndAssistantMessages_SkipsSystemXmlTags()
    {
        var path = Path.Combine(_tempDir, "rollout-2026-12-30T10-00-00-01a27c0c-f688-7dc3-baf4-78918e52f9ec.jsonl");
        File.WriteAllLines(path,
        [
            """{"timestamp":"2026-12-30T10:00:00Z","type":"response_item","payload":{"role":"user","content":[{"type":"input_text","text":"<system>skip</system>"}]}}""",
            """{"timestamp":"2026-12-30T10:00:01Z","type":"response_item","payload":{"role":"user","content":[{"type":"input_text","text":"Hola Codex"}]}}""",
            """{"timestamp":"2026-12-30T10:00:02Z","type":"response_item","payload":{"role":"assistant","content":[{"type":"output_text","text":"Hola! ¿En qué te ayudo?"}]}}"""
        ]);

        var thread = new CodexThread
        {
            Id = "01a27c0c-f688-7dc3-baf4-78918e52f9ec",
            Segments =
            {
                new RolloutSegment
                {
                    RelativePath = "sessions/test.jsonl",
                    FullPath = path,
                    SizeBytes = new FileInfo(path).Length,
                    LastWriteUtc = DateTimeOffset.UtcNow
                }
            }
        };

        var preview = ThreadPreviewReader.ReadPreview(thread, maxMessages: 5);
        Assert.Equal(2, preview.Count);
        Assert.Equal("user", preview[0].Role);
        Assert.Equal("Hola Codex", preview[0].Text);
        Assert.Equal("assistant", preview[1].Role);
        Assert.Equal("Hola! ¿En qué te ayudo?", preview[1].Text);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
