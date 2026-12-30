using CodexChatSync.Core.Codex;
using CodexChatSync.Core.Models;
using Xunit;

namespace CodexChatSync.Tests;

public sealed class PathMappingAutoDetectorTests
{
    [Fact]
    public void SuggestMappings_DetectsWindowsAndLinuxHomePrefixes()
    {
        var remoteCwds = new[]
        {
            @"\\?\C:\Users\alice\Documents\RepoA",
            @"C:\Users\alice\Documents\RepoB",
            "/home/bob/work/project",
            @"C:\Users\current\Documents\AlreadyLocal"
        };

        var suggestions = PathMappingAutoDetector.SuggestMappings(
            remoteCwds,
            existingMappings: null,
            localUserProfile: @"C:\Users\current");

        Assert.Equal(2, suggestions.Count);
        Assert.Contains(suggestions, m => m.SourcePrefix == @"C:\Users\alice" && m.TargetPrefix == @"C:\Users\current");
        Assert.Contains(suggestions, m => m.SourcePrefix == "/home/bob" && m.TargetPrefix == @"C:\Users\current");
    }

    [Fact]
    public void SuggestMappings_SkipsAlreadyConfiguredPrefixes()
    {
        var existing = new[]
        {
            new PathMapping { SourcePrefix = @"C:\Users\alice", TargetPrefix = @"D:\Alice" }
        };

        var suggestions = PathMappingAutoDetector.SuggestMappings(
            [@"C:\Users\alice\Documents\Repo"],
            existing,
            localUserProfile: @"C:\Users\current");

        Assert.Empty(suggestions);
    }
}
