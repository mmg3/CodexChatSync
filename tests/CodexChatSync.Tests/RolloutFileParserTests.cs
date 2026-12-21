using CodexChatSync.Core.Codex;
using Xunit;

namespace CodexChatSync.Tests;

public sealed class RolloutFileParserTests
{
    [Fact]
    public void ParseFileName_SimpleRollout_ExtractsThreadIdAndTimestamp()
    {
        var parsed = RolloutFileParser.ParseFileName(
            "rollout-2026-12-15T17-07-55-01a27bbf-7a18-7531-ac0b-86adc3b4fa80.jsonl");

        Assert.NotNull(parsed);
        Assert.Equal("01a27bbf-7a18-7531-ac0b-86adc3b4fa80", parsed.ThreadId);
        Assert.Null(parsed.SegmentId);
        Assert.NotNull(parsed.TimestampUtc);
    }

    [Fact]
    public void ParseFileName_SegmentedRollout_ExtractsThreadIdAndSegmentId()
    {
        var parsed = RolloutFileParser.ParseFileName(
            "rollout-2026-12-16T10-12-52-01a27c0c-f688-7dc3-baf4-78918e52f9ec_01a27f69-d6c4-7770-8556-a1240eafd803.jsonl");

        Assert.NotNull(parsed);
        Assert.Equal("01a27c0c-f688-7dc3-baf4-78918e52f9ec", parsed.ThreadId);
        Assert.Equal("01a27f69-d6c4-7770-8556-a1240eafd803", parsed.SegmentId);
    }

    [Fact]
    public void ParseFileName_NonRolloutFile_ReturnsNull()
    {
        Assert.Null(RolloutFileParser.ParseFileName("session_index.jsonl"));
        Assert.Null(RolloutFileParser.ParseFileName("random.json"));
    }
}
