using PCRemote.Agent.Services;
using Xunit;

namespace PCRemote.Agent.Tests;

public sealed class UpdateServiceTests
{
    [Theory]
    [InlineData("v1.8.0", "1.7.0", 1)]
    [InlineData("2.0.0", "1.7.0", 1)]
    [InlineData("1.7.1", "1.7.0", 1)]
    [InlineData("v1.7.0", "1.7.0", 0)]
    [InlineData("1.6.9", "1.7.0", -1)]
    public void CompareVersions_OrdersSemverCorrectly(string remote, string local, int expectedSign)
    {
        var cmp = UpdateService.CompareVersions(remote, local);
        Assert.Equal(expectedSign, Math.Sign(cmp));
    }

    [Theory]
    [InlineData("https://github.com/markhistorik12-star/pc-remote-control/releases/download/v1.8.0/PCRemote-Setup.exe", true)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset/12345", true)]
    [InlineData("http://github.com/markhistorik12-star/pc-remote-control/releases/download/v1.8.0/PCRemote-Setup.exe", false)]
    [InlineData("https://evil.example.com/PCRemote-Setup.exe", false)]
    [InlineData("https://github.com/other-user/other-repo/releases/download/v1.0.0/a.exe", false)]
    public void IsAllowedDownloadUrl_EnforcesOfficialHttpsGitHubOrigins(string url, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsAllowedDownloadUrl(url));
    }

    [Fact]
    public void FormatReleaseNotes_CleansMarkdownAndStopsBeforeAssetFooter()
    {
        var raw = """
            ## PC Remote Hub v1.8.0

            ### Novedades principales
            - **Auto-actualización:** descarga directa desde GitHub.
            - Corrección de `Firewall` en Windows 11.

            ### Archivos incluidos
            - PCRemote-Setup.exe
            """;

        var formatted = UpdateService.FormatReleaseNotes(raw);
        Assert.Contains("NOVEDADES PRINCIPALES", formatted);
        Assert.Contains("• Auto-actualización: descarga directa desde GitHub.", formatted);
        Assert.Contains("• Corrección de Firewall en Windows 11.", formatted);
        Assert.DoesNotContain("PCRemote-Setup.exe", formatted);
    }
}
