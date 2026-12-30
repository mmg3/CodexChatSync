using System.Net;
using System.Text;
using System.Text.Json;
using CodexChatSync.Core.Models;
using CodexChatSync.Core.Sync;
using Xunit;

namespace CodexChatSync.Tests;

public sealed class AppUpdateServiceTests
{
    [Theory]
    [InlineData("v1.2.3", 1, 2, 3)]
    [InlineData("2.0.0", 2, 0, 0)]
    [InlineData("v1.4.0-beta.1", 1, 4, 0)]
    public void TryParseVersionTag_ParsesValidTags(string tag, int major, int minor, int build)
    {
        Assert.True(AppUpdateService.TryParseVersionTag(tag, out var version));
        Assert.Equal(new Version(major, minor, build), version);
    }

    [Fact]
    public async Task CheckForUpdateAsync_DetectsNewerVersionAndMatchesRidAsset()
    {
        var handler = new StaticResponseHandler(HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            tag_name = "v1.3.0",
            name = "Release 1.3.0",
            body = "Mejoras de rendimiento",
            html_url = "https://github.com/me/CodexChatSync/releases/tag/v1.3.0",
            assets = new[]
            {
                new { name = "CodexChatSync-win-x64.zip", browser_download_url = "https://example.com/win.zip" },
                new { name = "CodexChatSync-linux-x64.tar.gz", browser_download_url = "https://example.com/linux.tar.gz" }
            }
        }));

        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.github.com/") };
        var settings = new AppUpdateSettings { Owner = "me", Repo = "CodexChatSync" };

        var winRes = await AppUpdateService.CheckForUpdateAsync(settings, currentVersionOverride: new Version(1, 0, 0), ridOverride: "win-x64", httpClient: http);
        Assert.True(winRes.Success);
        Assert.True(winRes.UpdateAvailable);
        Assert.Equal("CodexChatSync-win-x64.zip", winRes.AssetName);
        Assert.Equal("https://example.com/win.zip", winRes.AssetDownloadUrl);

        var linuxRes = await AppUpdateService.CheckForUpdateAsync(settings, currentVersionOverride: new Version(1, 3, 0), ridOverride: "linux-x64", httpClient: http);
        Assert.True(linuxRes.Success);
        Assert.False(linuxRes.UpdateAvailable);
        Assert.Equal("CodexChatSync-linux-x64.tar.gz", linuxRes.AssetName);
    }

    private sealed class StaticResponseHandler(HttpStatusCode status, string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
    }
}
