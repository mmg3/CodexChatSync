using System.Text;
using CodexChatSync.Core.Codex;
using CodexChatSync.Core.Models;
using Xunit;

namespace CodexChatSync.Tests;

public sealed class RolloutPathRemapperTests
{
    [Fact]
    public void ApplyAll_UsesLongestPrefixMatch_CaseInsensitive()
    {
        var mappings = new[]
        {
            new PathMapping { SourcePrefix = @"C:\Users\alice", TargetPrefix = @"C:\Users\bob" },
            new PathMapping { SourcePrefix = @"C:\Users\alice\Documents\Work", TargetPrefix = @"D:\Repos\Work" }
        };

        var result = PathMapping.ApplyAll(@"c:\users\alice\documents\work\AppA", mappings);
        Assert.Equal(@"D:\Repos\Work\AppA", result);

        var result2 = PathMapping.ApplyAll(@"C:\Users\alice\Downloads\Test", mappings);
        Assert.Equal(@"C:\Users\bob\Downloads\Test", result2);
    }

    [Fact]
    public void ApplyAll_PreservesExtendedPrefix()
    {
        var mappings = new[]
        {
            new PathMapping { SourcePrefix = @"C:\Users\alice\Docs", TargetPrefix = @"D:\Docs" }
        };

        Assert.Equal(@"\\?\D:\Docs\Proj", PathMapping.ApplyAll(@"\\?\C:\Users\alice\Docs\Proj", mappings));
    }

    [Fact]
    public void ApplyAll_WindowsToLinux_DropsExtendedPrefixAndSwitchesSeparators()
    {
        var mappings = new[]
        {
            new PathMapping { SourcePrefix = @"C:\Users\alice\Documents", TargetPrefix = "/home/bob/Documents" }
        };

        Assert.Equal("/home/bob/Documents/Timeouts/App", PathMapping.ApplyAll(@"\\?\C:\Users\alice\Documents\Timeouts\App", mappings));
        Assert.Equal("/home/bob/Documents/Timeouts/App", PathMapping.ApplyAll(@"C:\Users\alice\Documents\Timeouts\App", mappings));
    }

    [Fact]
    public void ApplyAll_LinuxToWindows_SwitchesSeparators()
    {
        var mappings = new[]
        {
            new PathMapping { SourcePrefix = "/home/bob/Documents", TargetPrefix = @"C:\Users\alice\Documents" }
        };

        Assert.Equal(@"C:\Users\alice\Documents\Timeouts\App", PathMapping.ApplyAll("/home/bob/Documents/Timeouts/App", mappings));
    }

    [Fact]
    public void RemapRolloutBytes_UpdatesSessionMetaAndTurnContext_PreservesOtherLines()
    {
        var jsonl = string.Join("\n",
            """{"timestamp":"2026-12-15T22:07:56.062Z","type":"session_meta","payload":{"id":"t1","cwd":"C:\\Users\\alice\\Documents\\Repo","runtime_workspace_roots":["C:\\Users\\alice\\Documents\\Repo","C:\\Other"]}}""",
            """{"timestamp":"2026-12-15T22:08:00.000Z","type":"response_item","payload":{"role":"user","text":"Keep C:\\Users\\alice\\Documents\\Repo literal"}}""",
            """{"timestamp":"2026-12-15T22:08:01.000Z","type":"turn_context","payload":{"cwd":"C:\\Users\\alice\\Documents\\Repo\\sub"}}""") + "\n";

        var mappings = new[]
        {
            new PathMapping { SourcePrefix = @"C:\Users\alice\Documents", TargetPrefix = @"D:\Work" }
        };

        var remapped = RolloutPathRemapper.RemapRolloutBytes(Encoding.UTF8.GetBytes(jsonl), mappings, out var linesModified);
        var text = Encoding.UTF8.GetString(remapped);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(2, linesModified);
        Assert.Contains(@"D:\\Work\\Repo", lines[0]);
        Assert.Contains(@"C:\\Other", lines[0]);
        Assert.Contains(@"Keep C:\\Users\\alice\\Documents\\Repo literal", lines[1]);
        Assert.Contains(@"D:\\Work\\Repo\\sub", lines[2]);
    }
}
