using CodexChatSync.Core.Security;
using Xunit;

namespace CodexChatSync.Tests;

public sealed class SecretProtectorTests
{
    [Fact]
    public void ProtectAndUnprotect_RoundTripsToken()
    {
        const string token = "github_pat_1234567890_EXAMPLE";
        var protectedValue = SecretProtector.Protect(token);

        Assert.NotEqual(token, protectedValue);
        Assert.Equal(token, SecretProtector.Unprotect(protectedValue));
    }
}
