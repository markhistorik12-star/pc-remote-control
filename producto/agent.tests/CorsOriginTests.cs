using Xunit;

namespace PCRemote.Agent.Tests;

public class CorsOriginTests
{
    [Theory]
    [InlineData("https://localhost")]
    [InlineData("HTTPS://LOCALHOST")]
    [InlineData("capacitor://localhost")]
    [InlineData("ionic://localhost")]
    public void IsTrustedClientOrigin_AllowsOfficialCapacitorOriginsInRelease(string origin)
    {
        Assert.True(Program.IsTrustedClientOrigin(origin, allowDevOrigins: false));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("http://localhost")]
    [InlineData("http://localhost:80")]
    [InlineData("http://localhost:3000")]
    [InlineData("http://localhost:5173")]
    [InlineData("http://localhost:8080")]
    [InlineData("https://localhost:8443")]
    [InlineData("https://localhost:443")]
    [InlineData("https://localhost/path")]
    [InlineData("http://127.0.0.1")]
    [InlineData("http://127.0.0.1:5173")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://127.0.0.1:5050")]
    [InlineData("https://localhost.attacker.com")]
    [InlineData("https://evil.example")]
    public void IsTrustedClientOrigin_RejectsCleartextAndArbitraryLocalhostPortsInRelease(string? origin)
    {
        Assert.False(Program.IsTrustedClientOrigin(origin, allowDevOrigins: false));
    }

    [Theory]
    [InlineData("http://localhost:5173", true)]
    [InlineData("http://127.0.0.1:5173", true)]
    [InlineData("http://localhost:3000", false)]
    [InlineData("http://localhost", false)]
    [InlineData("https://localhost:9000", false)]
    public void IsTrustedClientOrigin_AllowsOnlyViteDevPortWhenDevModeEnabled(string origin, bool expected)
    {
        Assert.Equal(expected, Program.IsTrustedClientOrigin(origin, allowDevOrigins: true));
    }
}
