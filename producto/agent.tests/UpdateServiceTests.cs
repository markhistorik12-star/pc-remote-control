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
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset/12345", true)]
    [InlineData("https://raw.githubusercontent.com/attacker/repo/main/evil.exe", false)]
    [InlineData("https://gist.githubusercontent.com/attacker/123/raw/evil.exe", false)]
    [InlineData("https://github.com/markhistorik12-star/pc-remote-control/blob/main/evil.exe", false)]
    [InlineData("http://github.com/markhistorik12-star/pc-remote-control/releases/download/v1.8.0/PCRemote-Setup.exe", false)]
    [InlineData("https://evil.example.com/PCRemote-Setup.exe", false)]
    [InlineData("https://github.com/other-user/other-repo/releases/download/v1.0.0/a.exe", false)]
    public void IsAllowedDownloadUrl_EnforcesOfficialHttpsGitHubOrigins(string url, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsAllowedDownloadUrl(url));
    }

    [Fact]
    public void SanitizeReleasePageUrl_BlocksDangerousSchemesAndExternalHosts()
    {
        Assert.Equal(
            "https://github.com/markhistorik12-star/pc-remote-control/releases/tag/v1.8.0",
            UpdateService.SanitizeReleasePageUrl("https://github.com/markhistorik12-star/pc-remote-control/releases/tag/v1.8.0"));

        var fallback = "https://github.com/markhistorik12-star/pc-remote-control/releases/latest";
        Assert.Equal(fallback, UpdateService.SanitizeReleasePageUrl(@"file://\\attacker\share\payload.exe"));
        Assert.Equal(fallback, UpdateService.SanitizeReleasePageUrl("ms-msdt:/id PCWDiagnostic"));
        Assert.Equal(fallback, UpdateService.SanitizeReleasePageUrl("https://evil.com/releases"));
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

    [Fact]
    public void FormatReleaseNotes_ShowsOnlyWindowsSection_AndExcludesAndroidSection()
    {
        var raw = """
            ## PC Remote Hub v1.8.1

            ### Novedades Windows (.exe)
            - Corrección de cierre seguro en la ventana de actualización.
            - Elevación UAC corregida para el instalador automático.

            ### Novedades Android (.apk)
            - Nuevo botón de lupa 3x y pantalla completa horizontal.

            ### Archivos incluidos
            - PCRemote-Setup.exe
            - PCRemote-Product.apk
            """;

        var formatted = UpdateService.FormatReleaseNotes(raw);
        Assert.Contains("• Corrección de cierre seguro en la ventana de actualización.", formatted);
        Assert.Contains("• Elevación UAC corregida para el instalador automático.", formatted);
        Assert.DoesNotContain("lupa 3x", formatted);
        Assert.DoesNotContain("PCRemote-Product.apk", formatted);
    }

    [Fact]
    public async Task Sha256Integrity_ParsesManifest_VerifiesFile_AndFailsClosedWithoutHash()
    {
        var manifest = """
            aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa  PCRemote-Product.apk
            bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb *PCRemote-Setup.exe
            """;

        Assert.Equal(
            "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
            UpdateService.TryParseSha256Manifest(manifest, "PCRemote-Setup.exe"));
        Assert.Null(UpdateService.TryParseSha256Manifest(manifest, "other.exe"));

        var tempFile = Path.Combine(Path.GetTempPath(), $"pcremote_sha_test_{Guid.NewGuid():N}.bin");
        try
        {
            await File.WriteAllBytesAsync(tempFile, "payload-seguro"u8.ToArray());
            var actualHash = UpdateService.ComputeFileSha256Hex(tempFile);
            Assert.True(UpdateService.VerifyFileSha256(tempFile, actualHash));
            Assert.False(UpdateService.VerifyFileSha256(tempFile, new string('0', 64)));
            Assert.False(UpdateService.VerifyFileSha256(tempFile, null));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }

        // Fail-closed: refuses to download/execute installer when Release has no SHA-256
        var infoWithoutHash = new UpdateInfo(
            UpdateAvailable: true,
            CurrentVersion: "1.8.2",
            LatestVersion: "1.9.0",
            Title: "v1.9.0",
            ReleaseNotes: "• Test",
            InstallerDownloadUrl: "https://github.com/markhistorik12-star/pc-remote-control/releases/download/v1.9.0/PCRemote-Setup.exe",
            HtmlUrl: "https://github.com/markhistorik12-star/pc-remote-control/releases/tag/v1.9.0",
            ExpectedSha256: null);

        var (ok, msg) = await UpdateService.DownloadAndLaunchInstallerAsync(infoWithoutHash, null);
        Assert.False(ok);
        Assert.Contains("SHA-256", msg);
    }

    [Fact]
    public void UpdateDialog_ScalesClientSizeAndControlsUniformlyForHighDpi_WithoutOverflow()
    {
        var info = new UpdateInfo(
            UpdateAvailable: true,
            CurrentVersion: "1.8.2",
            LatestVersion: "1.9.0",
            Title: "PC Remote Hub v1.9.0 — Actualización de seguridad",
            ReleaseNotes: "• Corrección High-DPI en UpdateDialog\n• Verificación SHA-256",
            InstallerDownloadUrl: "https://github.com/markhistorik12-star/pc-remote-control/releases/download/v1.9.0/PCRemote-Setup.exe",
            HtmlUrl: "https://github.com/markhistorik12-star/pc-remote-control/releases/tag/v1.9.0",
            ExpectedSha256: new string('a', 64));

        using var icon = PCRemote.Agent.Tray.AppIconFactory.CreateTrayIcon();
        using var dialog = new PCRemote.Agent.Tray.UpdateDialog(info, icon, () => { });

        Assert.Equal(System.Windows.Forms.AutoScaleMode.None, dialog.AutoScaleMode);
        Assert.True(dialog.ClientSize.Width >= 496);
        Assert.True(dialog.ClientSize.Height >= 468);

        // All child controls must fit cleanly inside the scaled ClientSize without clipping
        Assert.Equal(3, dialog.Controls.Count);
        foreach (System.Windows.Forms.Control ctrl in dialog.Controls)
        {
            Assert.True(ctrl.Left >= 0);
            Assert.True(ctrl.Top >= 0);
            Assert.True(ctrl.Right <= dialog.ClientSize.Width, $"Control {ctrl.Text} overflows right edge");
            Assert.True(ctrl.Bottom <= dialog.ClientSize.Height, $"Control {ctrl.Text} overflows bottom edge");
        }

        // Buttons must not overlap each other horizontally
        var buttons = dialog.Controls.Cast<System.Windows.Forms.Control>()
            .Where(c => c is not System.Windows.Forms.TextBox)
            .OrderBy(c => c.Left)
            .ToList();
        Assert.Equal(2, buttons.Count);
        Assert.True(buttons[0].Right < buttons[1].Left, "Action buttons must keep horizontal spacing");

        // Exercise OnPaint (including UiScale.Apply and UiScale.Font) without throwing
        using var bmp = new System.Drawing.Bitmap(dialog.Width, dialog.Height);
        dialog.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, dialog.Width, dialog.Height));
    }
}
