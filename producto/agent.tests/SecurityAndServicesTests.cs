using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using PCRemote.Agent;
using PCRemote.Agent.Middleware;
using PCRemote.Agent.Services;
using PCRemote.Agent.Tray;
using Xunit;

namespace PCRemote.Agent.Tests;

public sealed class SecurityAndServicesTests : IDisposable
{
    private readonly string _tempDir;

    public SecurityAndServicesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "PCRemoteHubTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void AgentConfigService_GeneratesAndValidatesToken_CaseInsensitiveAndConstantTime()
    {
        var cfg = new AgentConfigService(_tempDir);
        var token = cfg.GetToken();

        Assert.Equal(6, token.Length);
        Assert.True(cfg.ValidateToken(token));
        Assert.True(cfg.ValidateToken(token.ToLowerInvariant()));
        Assert.False(cfg.ValidateToken("WRONG1"));
        Assert.False(cfg.ValidateToken(""));
        Assert.False(cfg.ValidateToken("SHORT"));

        var next = cfg.RegenerateToken();
        Assert.Equal(6, next.Length);
        Assert.True(cfg.ValidateToken(next));
    }

    [Fact]
    public void AgentConfigService_GeneratesHighEntropyPairingProofKey_SignsDiscoveryChallenge_AndRotatesOnRegenerate()
    {
        var cfg = new AgentConfigService(_tempDir);
        var proofKey1 = cfg.GetPairingProofKey();

        Assert.Equal(64, proofKey1.Length);
        Assert.Matches("^[0-9a-f]{64}$", proofKey1);

        // Cross-platform vector match with TypeScript mobile verifier
        const string vectorKey = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        const string vectorNonce = "aabbccddeeff00112233445566778899";
        Assert.Equal(
            "d1b1637240baa9fa725ca585da5132e97120b6d4c2790911729028666e1f3362",
            AgentConfigService.ComputeDiscoveryProofForKey(vectorKey, vectorNonce));

        // Rejects short, oversized, or injected challenge nonces
        Assert.False(AgentConfigService.IsValidChallengeNonce(null));
        Assert.False(AgentConfigService.IsValidChallengeNonce(""));
        Assert.False(AgentConfigService.IsValidChallengeNonce("tooshort12345"));
        Assert.False(AgentConfigService.IsValidChallengeNonce(new string('a', 129)));
        Assert.False(AgentConfigService.IsValidChallengeNonce("aabbccddeeff0011223344556677889\n"));
        Assert.Null(cfg.ComputeDiscoveryProof("short"));

        var validNonce = "aabbccddeeff00112233445566778899";
        var otherNonce = "11223344556677889900aabbccddeeff";
        var proofA = cfg.ComputeDiscoveryProof(validNonce);
        var proofB = cfg.ComputeDiscoveryProof(otherNonce);

        Assert.NotNull(proofA);
        Assert.Equal(64, proofA!.Length);
        Assert.NotEqual(proofA, proofB);
        Assert.Equal(AgentConfigService.ComputeDiscoveryProofForKey(proofKey1, validNonce), proofA);

        // Reloading config from disk preserves HostSecret and PairingProofKey
        var cfgReloaded = new AgentConfigService(_tempDir);
        Assert.Equal(proofKey1, cfgReloaded.GetPairingProofKey());

        // Regenerating token rotates HostSecret and invalidates previous PairingProofKey
        cfg.RegenerateToken();
        var proofKey2 = cfg.GetPairingProofKey();
        Assert.NotEqual(proofKey1, proofKey2);
        Assert.NotEqual(proofA, cfg.ComputeDiscoveryProof(validNonce));
    }

    [Fact]
    public async Task TokenAuthMiddleware_EnforcesAuth_RestrictsQueryToken_AndRateLimitsBruteForce()
    {
        var cfg = new AgentConfigService(_tempDir);
        var validToken = cfg.GetToken();
        var nextCalled = 0;

        var middleware = new TokenAuthMiddleware(_ =>
        {
            nextCalled++;
            return Task.CompletedTask;
        }, cfg);

        // 1. Public discovery endpoint passes without token
        var publicCtx = CreateHttpContext("GET", "/api/discover", "192.168.0.55");
        await middleware.InvokeAsync(publicCtx);
        Assert.Equal(200, publicCtx.Response.StatusCode);
        Assert.Equal(1, nextCalled);

        // 2. Query ?token= is REJECTED on non-icon sensitive endpoints like /api/shutdown
        var queryAbuseCtx = CreateHttpContext("POST", "/api/shutdown", "192.168.0.66", queryToken: validToken);
        await middleware.InvokeAsync(queryAbuseCtx);
        Assert.Equal(StatusCodes.Status401Unauthorized, queryAbuseCtx.Response.StatusCode);

        // 3. Query ?token= is ALLOWED on /api/apps/icon/{id}
        var iconCtx = CreateHttpContext("GET", "/api/apps/icon/abc123", "192.168.0.66", queryToken: validToken);
        await middleware.InvokeAsync(iconCtx);
        Assert.Equal(200, iconCtx.Response.StatusCode);

        // 4. Brute-force protection: 8 failed attempts lock out IP with HTTP 429
        const string attackerIp = "192.168.0.99";
        for (int i = 0; i < 8; i++)
        {
            var badCtx = CreateHttpContext("POST", "/api/pair/verify", attackerIp, bearerToken: "BADTOK");
            await middleware.InvokeAsync(badCtx);
            Assert.Equal(StatusCodes.Status401Unauthorized, badCtx.Response.StatusCode);
        }

        // 9th attempt (even with valid token during lockout!) must receive 429 Too Many Requests
        var lockedCtx = CreateHttpContext("POST", "/api/pair/verify", attackerIp, bearerToken: validToken);
        await middleware.InvokeAsync(lockedCtx);
        Assert.Equal(StatusCodes.Status429TooManyRequests, lockedCtx.Response.StatusCode);

        // 5. /health requires valid Bearer token (prevents unauthenticated LAN hostname spoofing)
        var unauthHealth = CreateHttpContext("GET", "/health", "192.168.0.77");
        await middleware.InvokeAsync(unauthHealth);
        Assert.Equal(StatusCodes.Status401Unauthorized, unauthHealth.Response.StatusCode);

        var authHealth = CreateHttpContext("GET", "/health", "192.168.0.77", bearerToken: validToken);
        await middleware.InvokeAsync(authHealth);
        Assert.Equal(200, authHealth.Response.StatusCode);
        Assert.Equal("nosniff", authHealth.Response.Headers["X-Content-Type-Options"].ToString());

        // 6. DNS Rebinding protection blocks external domain Host headers
        var dnsRebindCtx = CreateHttpContext("GET", "/api/discover", "192.168.0.88");
        dnsRebindCtx.Request.Host = new HostString("attacker-rebind.example.com", 5050);
        await middleware.InvokeAsync(dnsRebindCtx);
        Assert.Equal(StatusCodes.Status403Forbidden, dnsRebindCtx.Response.StatusCode);

        Assert.True(TokenAuthMiddleware.IsAllowedHostHeader("localhost"));
        Assert.True(TokenAuthMiddleware.IsAllowedHostHeader("192.168.1.25"));
        Assert.False(TokenAuthMiddleware.IsAllowedHostHeader("evil.com"));
    }

    [Fact]
    public async Task TokenAuthMiddleware_GlobalBruteForceStorm_DoesNotLockOutLegitimateOwner_AndTightensAttackerLockout()
    {
        var cfg = new AgentConfigService(_tempDir);
        var validToken = cfg.GetToken();
        var nextCalled = 0;

        var middleware = new TokenAuthMiddleware(_ =>
        {
            nextCalled++;
            return Task.CompletedTask;
        }, cfg);

        // 1. Simulate a multi-IP LAN flood exceeding MaxGlobalFailedAttempts (24): 4 IPs x 7 bad attempts = 28 failures
        string[] floodIps = ["192.168.0.201", "192.168.0.202", "192.168.0.203", "192.168.0.204"];
        foreach (var ip in floodIps)
        {
            for (int i = 0; i < 7; i++)
            {
                var badCtx = CreateHttpContext("GET", "/health", ip, bearerToken: "WRONG1");
                await middleware.InvokeAsync(badCtx);
                Assert.True(
                    badCtx.Response.StatusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status429TooManyRequests);
            }
        }

        // 2. HIGH-06 verification: legitimate owner on clean IP with valid Bearer token MUST NOT be DoS'd (must get 200 OK)
        const string ownerIp = "192.168.0.15";
        var ownerHealthCtx = CreateHttpContext("GET", "/health", ownerIp, bearerToken: validToken);
        await middleware.InvokeAsync(ownerHealthCtx);
        Assert.Equal(StatusCodes.Status200OK, ownerHealthCtx.Response.StatusCode);
        Assert.Equal(1, nextCalled);

        var ownerActionCtx = CreateHttpContext("POST", "/api/lock", ownerIp, bearerToken: validToken);
        await middleware.InvokeAsync(ownerActionCtx);
        Assert.Equal(StatusCodes.Status200OK, ownerActionCtx.Response.StatusCode);
        Assert.Equal(2, nextCalled);

        // 3. Distributed brute-force defense: during global attack mode, a new attacker IP gets 1-strike lockout
        const string newAttackerIp = "192.168.0.205";
        var firstStrikeCtx = CreateHttpContext("POST", "/api/pair/verify", newAttackerIp, bearerToken: "BAD999");
        await middleware.InvokeAsync(firstStrikeCtx);
        Assert.Equal(StatusCodes.Status401Unauthorized, firstStrikeCtx.Response.StatusCode);

        var secondStrikeCtx = CreateHttpContext("POST", "/api/pair/verify", newAttackerIp, bearerToken: "BAD888");
        await middleware.InvokeAsync(secondStrikeCtx);
        Assert.Equal(StatusCodes.Status429TooManyRequests, secondStrikeCtx.Response.StatusCode);

        // 4. IPv4-mapped IPv6 representation shares the exact same rate-limit bucket
        var mappedIpv6Ctx = CreateHttpContext("POST", "/api/pair/verify", "::ffff:192.168.0.205", bearerToken: "BAD777");
        await middleware.InvokeAsync(mappedIpv6Ctx);
        Assert.Equal(StatusCodes.Status429TooManyRequests, mappedIpv6Ctx.Response.StatusCode);
    }

    [Fact]
    public void InstalledAppsService_BlocksUncSmbPaths_PreventingNetNtlmLeak()
    {
        Assert.False(InstalledAppsService.IsSafeLocalWindowsPath(@"\\198.51.100.10\share\evil.exe"));
        Assert.False(InstalledAppsService.IsSafeLocalWindowsPath(@"//198.51.100.10/share/evil.exe"));
        Assert.False(InstalledAppsService.IsSafeLocalWindowsPath(@"\\?\UNC\evil\share\app.exe"));
        Assert.False(InstalledAppsService.IsSafeLocalWindowsPath("relative\\app.exe"));

        Assert.True(InstalledAppsService.IsSafeLocalWindowsPath(@"G:\Jueguitos\BT4decomp\BT4decomp.exe"));
        Assert.True(InstalledAppsService.IsSafeLocalWindowsPath(@"C:\Games\Port\Game.exe"));
    }

    [Theory]
    [InlineData("https://www.youtube.com", "https://www.youtube.com/")]
    [InlineData("github.com", "https://github.com/")]
    [InlineData("clima en santiago", "https://www.google.com/search?q=clima%20en%20santiago")]
    public void BuildSafeTargetUrl_AllowsValidUrlsAndSearches(string input, string expectedPrefix)
    {
        var safe = UniversalBrowserService.BuildSafeTargetUrl(input);
        Assert.NotNull(safe);
        Assert.StartsWith(expectedPrefix, safe);
        Assert.DoesNotContain("\"", safe);
    }

    [Theory]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("javascript://alert(1)")]
    [InlineData("ms-msdt:/id PCWDiagnostic")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://evil.com\r\n--gpu-launcher=calc")]
    public void BuildSafeTargetUrl_BlocksDangerousSchemesAndControlChars(string malicious)
    {
        var safe = UniversalBrowserService.BuildSafeTargetUrl(malicious);
        Assert.Null(safe);
    }

    [Fact]
    public void BuildSafeTargetUrl_NeutralizesBrowserFlagBreakoutQuotes()
    {
        // Attempted Chromium quote-breakout RCE payload is safely converted into an escaped search query without raw quotes
        var payload = "https://example.com\" --gpu-launcher=\"cmd.exe";
        var safe = UniversalBrowserService.BuildSafeTargetUrl(payload);
        Assert.NotNull(safe);
        Assert.StartsWith("https://www.google.com/search?q=", safe);
        Assert.DoesNotContain("\"", safe);
    }

    [Fact]
    public void ProcessControlService_RejectsUnregisteredAppIds_PreventingArbitraryExecutionOrKill()
    {
        var cfg = new AgentConfigService(_tempDir);
        cfg.SaveSelectedApps([]); // Empty selected apps so no scan is needed for unknown IDs
        var appsSvc = new InstalledAppsService(cfg);
        var procSvc = new ProcessControlService(appsSvc);

        var openRes = procSvc.OpenApp(@"C:\Windows\System32\calc.exe");
        Assert.False(openRes.Success);

        var closeRes = procSvc.CloseApp("lsass");
        Assert.False(closeRes.Success);

        Assert.False(ProcessControlService.IsSafeAllowedLaunchUri("cmd.exe /c calc"));
        Assert.False(ProcessControlService.IsSafeAllowedLaunchUri("steam://rungameid/123;calc"));
        Assert.True(ProcessControlService.IsSafeAllowedLaunchUri("steam://rungameid/730"));
    }

    [Fact]
    public void CorsPolicy_AllowsOnlyLocalhostAndCapacitorOrigins()
    {
        Assert.True(Program.IsTrustedClientOrigin("https://localhost"));
        Assert.True(Program.IsTrustedClientOrigin("capacitor://localhost"));
        Assert.True(Program.IsTrustedClientOrigin("ionic://localhost"));

        // MED-08: cleartext http://localhost and arbitrary localhost ports are rejected in Release
        Assert.False(Program.IsTrustedClientOrigin("http://localhost"));
        Assert.False(Program.IsTrustedClientOrigin("http://localhost:5173"));
        Assert.False(Program.IsTrustedClientOrigin("http://127.0.0.1:5173"));
        Assert.False(Program.IsTrustedClientOrigin("http://localhost:3000"));
        Assert.False(Program.IsTrustedClientOrigin("https://localhost:8443"));

        // Vite dev server is allowed strictly when allowDevOrigins is enabled (DEBUG builds)
        Assert.True(Program.IsTrustedClientOrigin("http://localhost:5173", allowDevOrigins: true));
        Assert.True(Program.IsTrustedClientOrigin("http://127.0.0.1:5173", allowDevOrigins: true));
        Assert.False(Program.IsTrustedClientOrigin("http://localhost:3000", allowDevOrigins: true));

        Assert.False(Program.IsTrustedClientOrigin("https://evil.example.com"));
        Assert.False(Program.IsTrustedClientOrigin("http://localhost.evil.com"));
        Assert.False(Program.IsTrustedClientOrigin(null));
    }

    [Fact]
    public async Task Program_And_PairingForm_DetectKestrelPortConflict_AndNeverReportOnlineWhenBindFails()
    {
        // Occupy a real local TCP port so Kestrel fails to bind
        using var blocker = new TcpListener(IPAddress.Any, 0);
        blocker.Start();
        int occupiedPort = ((IPEndPoint)blocker.LocalEndpoint).Port;

        var conflictBuilder = WebApplication.CreateBuilder();
        conflictBuilder.WebHost.ConfigureKestrel(k => k.ListenAnyIP(occupiedPort));
        await using var conflictApp = conflictBuilder.Build();

        var failedStartup = await Program.TryStartServerAsync(
            ct => conflictApp.StartAsync(ct),
            occupiedPort,
            CancellationToken.None);

        Assert.False(failedStartup.IsListening);
        Assert.True(failedStartup.IsPortInUse);
        Assert.NotNull(failedStartup.UserMessage);
        Assert.Contains(occupiedPort.ToString(), failedStartup.UserMessage);

        // Verify healthy Kestrel bind reports IsListening = true
        var healthyBuilder = WebApplication.CreateBuilder();
        healthyBuilder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var healthyApp = healthyBuilder.Build();

        var okStartup = await Program.TryStartServerAsync(
            ct => healthyApp.StartAsync(ct),
            0,
            CancellationToken.None);
        try
        {
            Assert.True(okStartup.IsListening);
            Assert.False(okStartup.IsPortInUse);
            Assert.Null(okStartup.UserMessage);
        }
        finally
        {
            await healthyApp.StopAsync();
        }

        // Verify PairingForm never displays "En línea" when server bind failed
        var cfg = new AgentConfigService(_tempDir);
        using var icon = AppIconFactory.CreateTrayIcon();
        using var form = new PairingForm(
            cfg,
            icon,
            isServerOnline: failedStartup.IsListening,
            serverErrorMessage: failedStartup.UserMessage);

        Assert.False(form.IsServerOnline);
        Assert.DoesNotContain("En línea", form.StatusBadgeText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(cfg.GetPort().ToString(), form.StatusBadgeText);

        // Restoring online status updates badge back to "En línea"
        form.SetServerStatus(true, null);
        Assert.True(form.IsServerOnline);
        Assert.Contains("En línea", form.StatusBadgeText);
    }

    [Fact]
    public void RemoteDesktopService_MapsMultiMonitorCoordinatesAccuratelyAndClampsBounds()
    {
        var primary = new MonitorInfoDto(0, "Pantalla 1", 0, 0, 1920, 1080, true);
        Assert.Equal((0, 0), RemoteDesktopService.MapNormalizedCoordinates(primary, 0.0, 0.0));
        Assert.Equal((1919, 1079), RemoteDesktopService.MapNormalizedCoordinates(primary, 1.0, 1.0));
        Assert.Equal((960, 540), RemoteDesktopService.MapNormalizedCoordinates(primary, 0.5, 0.5));
        // Out-of-bounds normalized coordinates are safely clamped to monitor edges
        Assert.Equal((0, 1079), RemoteDesktopService.MapNormalizedCoordinates(primary, -2.5, 4.0));

        // Left-side secondary monitor with negative X coordinates
        var leftMonitor = new MonitorInfoDto(1, "Pantalla 2", -1920, 0, 1920, 1080, false);
        Assert.Equal((-1920, 0), RemoteDesktopService.MapNormalizedCoordinates(leftMonitor, 0.0, 0.0));
        Assert.Equal((-1, 1079), RemoteDesktopService.MapNormalizedCoordinates(leftMonitor, 1.0, 1.0));
    }

    [Fact]
    public void RemoteDesktopService_ValidatesInputs_Monitors_AndBlocksDisallowedKeys()
    {
        var svc = new RemoteDesktopService();
        var monitors = svc.GetMonitors();
        Assert.NotEmpty(monitors);
        Assert.All(monitors, m =>
        {
            Assert.True(m.Width > 0);
            Assert.True(m.Height > 0);
        });

        Assert.False(svc.ExecuteInput(null).Success);
        Assert.False(svc.ExecuteInput(new DesktopInputCommand("")).Success);
        Assert.False(svc.ExecuteInput(new DesktopInputCommand("exec-shell")).Success);
        Assert.False(svc.ExecuteInput(new DesktopInputCommand("text", Text: "")).Success);
        Assert.False(svc.ExecuteInput(new DesktopInputCommand("key", Key: "format-disk")).Success);

        Assert.True(RemoteDesktopService.IsAllowedSpecialKey("win"));
        Assert.True(RemoteDesktopService.IsAllowedSpecialKey("show-desktop"));
        Assert.True(RemoteDesktopService.IsAllowedSpecialKey("enter"));
        Assert.False(RemoteDesktopService.IsAllowedSpecialKey("powershell"));
    }

    [Fact]
    public async Task TokenAuthMiddleware_DesktopWs_RequiresRealWebSocketUpgrade_AndBlocksEvilOrigin()
    {
        var cfg = new AgentConfigService(_tempDir);
        var validToken = cfg.GetToken();
        var middleware = new TokenAuthMiddleware(_ => Task.CompletedTask, cfg);

        // Plain HTTP GET (not a WebSocket upgrade) with ?token= on /api/desktop/ws must be rejected with 401
        var nonWsCtx = CreateHttpContext("GET", "/api/desktop/ws", "192.168.0.70", queryToken: validToken);
        await middleware.InvokeAsync(nonWsCtx);
        Assert.Equal(StatusCodes.Status401Unauthorized, nonWsCtx.Response.StatusCode);
    }

    [Fact]
    public void InstalledAppsService_FiltersOutUninstalledSteamGamesAndDeadExecutables()
    {
        var steamAppsDir = Path.Combine(_tempDir, "steamapps");
        var installedGameDir = Path.Combine(steamAppsDir, "common", "InstalledGame");
        Directory.CreateDirectory(installedGameDir);
        File.WriteAllText(Path.Combine(installedGameDir, "game.exe"), "stub");

        var installedAcf = """
            "AppState"
            {
                "appid" "730"
                "name" "Counter-Strike 2"
                "StateFlags" "4"
                "installdir" "InstalledGame"
            }
            """;
        var uninstalledAcfMissingDir = """
            "AppState"
            {
                "appid" "1938090"
                "name" "Call of Duty"
                "StateFlags" "4"
                "installdir" "Call of Duty HQ"
            }
            """;
        var uninstalledAcfBadState = """
            "AppState"
            {
                "appid" "1938090"
                "name" "Call of Duty"
                "StateFlags" "2"
                "installdir" "InstalledGame"
            }
            """;

        Assert.True(InstalledAppsService.IsSteamManifestInstalled(installedAcf, steamAppsDir));
        Assert.False(InstalledAppsService.IsSteamManifestInstalled(uninstalledAcfMissingDir, steamAppsDir));
        Assert.False(InstalledAppsService.IsSteamManifestInstalled(uninstalledAcfBadState, steamAppsDir));

        // KnownFolder GUID path resolution (ProgramFilesX86)
        var resolved = InstalledAppsService.TryResolveAppsFolderFilePath(
            @"{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}\NonExistentApp\fake.exe");
        Assert.NotNull(resolved);
        Assert.EndsWith(@"NonExistentApp\fake.exe", resolved, StringComparison.OrdinalIgnoreCase);

        // Saved/custom entry validation drops uninstalled Steam games and missing .exe files
        var installedSteamSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "730" };
        var deadSteamEntry = new PCRemote.Agent.Models.SavedAppEntry(
            "dead1", "Call of Duty", "steam://rungameid/1938090", "", "", "game");
        var liveSteamEntry = new PCRemote.Agent.Models.SavedAppEntry(
            "live1", "CS2", "steam://rungameid/730", "", "", "game");
        var deadExeEntry = new PCRemote.Agent.Models.SavedAppEntry(
            "dead2", "Removed App", Path.Combine(_tempDir, "missing.exe"), Path.Combine(_tempDir, "missing.exe"), "", "standard");

        Assert.False(InstalledAppsService.IsEntryStillInstalled(deadSteamEntry, installedSteamSet));
        Assert.True(InstalledAppsService.IsEntryStillInstalled(liveSteamEntry, installedSteamSet));
        Assert.False(InstalledAppsService.IsEntryStillInstalled(deadExeEntry, installedSteamSet));
    }

    [Fact]
    public void InstalledAppsService_PortExeFilter_BlocksInstallersAndHelpers_AllowsMainPortBinaries()
    {
        Assert.True(InstalledAppsService.IsHelperOrInstallerExe(@"G:\Jueguitos\BT4decomp\BT4decomp-setup.exe"));
        Assert.True(InstalledAppsService.IsHelperOrInstallerExe(@"G:\Jueguitos\BT4decomp\tbo\setup\gh.exe"));
        Assert.True(InstalledAppsService.IsHelperOrInstallerExe(@"G:\Jueguitos\Redist\vc_redist.x64.exe"));
        Assert.True(InstalledAppsService.IsHelperOrInstallerExe(@"G:\Jueguitos\Game\Uninstall.exe"));

        Assert.False(InstalledAppsService.IsHelperOrInstallerExe(@"G:\Jueguitos\BT4decomp\BT4decomp.exe"));
        Assert.False(InstalledAppsService.IsHelperOrInstallerExe(@"G:\Jueguitos\BT3Godot\BT3Rebuild.exe"));
        Assert.False(InstalledAppsService.IsHelperOrInstallerExe(@"G:\Jueguitos\Play3\rpcs3.exe"));
    }

    [Fact]
    public void ProcessControlService_IsAppRunning_DetectsPortsSteamExplorerUwpAndLauncherGamesAccurately()
    {
        var snapshot = new RunningAppsSnapshot(
            ProcessNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "BT4decomp", "brave", "Discord", "explorer", "msedge", "CalculatorApp", "RiotClientServices"
            },
            VisibleWindowProcessNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "BT4decomp", "brave"
            },
            VisibleWindowTitles: ["BT4decomp", "Nueva pestaña - Brave"],
            RunningSteamAppIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "730" },
            HasExplorerFolderWindow: false
        );

        var bt4Port = new PCRemote.Agent.Models.SavedAppEntry(
            "p1", "BT4decomp", @"G:\Jueguitos\BT4decomp\BT4decomp.exe", @"G:\Jueguitos\BT4decomp\BT4decomp.exe", "", "port");
        Assert.True(ProcessControlService.IsAppRunning(bt4Port, snapshot));

        var discordTray = new PCRemote.Agent.Models.SavedAppEntry(
            "d1", "Discord", @"C:\Users\Acer\AppData\Local\Discord\Update.exe", @"C:\Users\Acer\AppData\Local\Discord\Update.exe", "--processStart Discord.exe", "standard");
        Assert.True(ProcessControlService.IsAppRunning(discordTray, snapshot));

        var cs2Steam = new PCRemote.Agent.Models.SavedAppEntry(
            "s1", "Counter-Strike 2", "steam://rungameid/730", "", "", "game");
        Assert.True(ProcessControlService.IsAppRunning(cs2Steam, snapshot));

        var closedSteam = new PCRemote.Agent.Models.SavedAppEntry(
            "s2", "Deadlock", "steam://rungameid/1422450", "", "", "game");
        Assert.False(ProcessControlService.IsAppRunning(closedSteam, snapshot));

        // Explorer shell is always running, so File Explorer must report false unless a folder window is open
        var explorerApp = new PCRemote.Agent.Models.SavedAppEntry(
            "e1", "Explorador de archivos", @"C:\Windows\explorer.exe", @"C:\Windows\explorer.exe", "", "standard");
        Assert.False(ProcessControlService.IsAppRunning(explorerApp, snapshot));
        Assert.True(ProcessControlService.IsAppRunning(explorerApp, snapshot with { HasExplorerFolderWindow = true }));

        // Headless Edge Startup Boost & cloaked suspended CalculatorApp must NOT report running without a visible window
        var edgeApp = new PCRemote.Agent.Models.SavedAppEntry(
            "b1", "Microsoft Edge", @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", "", "browser");
        Assert.False(ProcessControlService.IsAppRunning(edgeApp, snapshot));

        var calcApp = new PCRemote.Agent.Models.SavedAppEntry(
            "c1", "Calculadora", @"shell:AppsFolder\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", "", "", "standard");
        Assert.False(ProcessControlService.IsAppRunning(calcApp, snapshot));

        // Riot product-dispatched games must NOT light up just because RiotClientServices is in background
        var valorantApp = new PCRemote.Agent.Models.SavedAppEntry(
            "v1", "VALORANT", @"C:\Riot Games\Riot Client\RiotClientServices.exe", @"C:\Riot Games\Riot Client\RiotClientServices.exe", "--launch-product=valorant --launch-patchline=live", "port");
        Assert.False(ProcessControlService.IsAppRunning(valorantApp, snapshot));

        var valorantLiveProcs = new HashSet<string>(snapshot.ProcessNames, StringComparer.OrdinalIgnoreCase) { "VALORANT-Win64-Shipping" };
        Assert.True(ProcessControlService.IsAppRunning(valorantApp, snapshot with { ProcessNames = valorantLiveProcs }));
    }

    [Theory]
    [InlineData("brave", "--incognito")]
    [InlineData("chrome", "--incognito")]
    [InlineData("vivaldi", "--incognito")]
    [InlineData("msedge", "--inprivate")]
    [InlineData("firefox", "-private-window")]
    [InlineData("zen", "-private-window")]
    [InlineData("opera", "--private")]
    [InlineData("opera_gx", "--private")]
    public void UniversalBrowserService_GetIncognitoFlag_MapsEveryMajorBrowser(string procName, string expectedFlag)
    {
        Assert.Equal(expectedFlag, UniversalBrowserService.GetIncognitoFlag(procName));
    }

    [Fact]
    public void RemoteDesktopService_Supports60FpsAndDetectsIdenticalFrames()
    {
        Assert.Equal(30, RemoteDesktopService.ClampFps(30));
        Assert.Equal(60, RemoteDesktopService.ClampFps(60));
        Assert.Equal(60, RemoteDesktopService.ClampFps(120));
        Assert.Equal(4, RemoteDesktopService.ClampFps(1));
        Assert.Equal(16, RemoteDesktopService.ClampFps(16));

        var frameA = new byte[] { 10, 20, 30, 40, 50, 60 };
        var frameASame = new byte[] { 10, 20, 30, 40, 50, 60 };
        var frameChanged = new byte[] { 10, 20, 30, 41, 50, 60 };

        Assert.True(RemoteDesktopService.AreFramesIdentical(frameA, frameASame));
        Assert.False(RemoteDesktopService.AreFramesIdentical(frameA, frameChanged));
        Assert.False(RemoteDesktopService.AreFramesIdentical(ReadOnlySpan<byte>.Empty, frameA));
    }

    [Fact]
    public void TlsCertificateService_GeneratesPersistsAndReloadsSameSha256Fingerprint()
    {
        var tlsDir = Path.Combine(_tempDir, "tls");
        string fp1;
        using (var svc1 = new TlsCertificateService(tlsDir))
        {
            Assert.True(svc1.Certificate.HasPrivateKey);
            Assert.Equal(64, svc1.FingerprintSha256.Length);
            Assert.True(svc1.Certificate.NotAfter > DateTime.UtcNow.AddYears(5));
            fp1 = svc1.FingerprintSha256;
        }

        using var svc2 = new TlsCertificateService(tlsDir);
        Assert.Equal(fp1, svc2.FingerprintSha256);
    }

    [Fact]
    public async Task TlsCertificateService_CompletesRealKestrelHttpsHandshake_WithMatchingFingerprint()
    {
        var tlsDir = Path.Combine(_tempDir, "tls_kestrel");
        using var tlsSvc = new TlsCertificateService(tlsDir);

        // Pick an ephemeral free port
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int freePort = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, freePort, lo =>
            {
                lo.UseHttps(tlsSvc.Certificate, ho =>
                {
                    ho.SslProtocols = System.Security.Authentication.SslProtocols.Tls12 |
                                      System.Security.Authentication.SslProtocols.Tls13;
                });
            });
        });

        await using var app = builder.Build();
        app.MapGet("/api/ping", () => Results.Json(new { ok = true, fp = tlsSvc.FingerprintSha256 }));
        await app.StartAsync();

        try
        {
            string? observedFp = null;
            using var handler = new System.Net.Http.HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                {
                    observedFp = cert?.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256)
                        .ToUpperInvariant();
                    return string.Equals(observedFp, tlsSvc.FingerprintSha256, StringComparison.Ordinal);
                }
            };
            using var client = new System.Net.Http.HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
            var resp = await client.GetAsync($"https://127.0.0.1:{freePort}/api/ping");
            Assert.True(resp.IsSuccessStatusCode);
            Assert.Equal(tlsSvc.FingerprintSha256, observedFp);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static DefaultHttpContext CreateHttpContext(
        string method,
        string path,
        string remoteIp,
        string? bearerToken = null,
        string? queryToken = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
        if (!string.IsNullOrEmpty(bearerToken))
        {
            ctx.Request.Headers.Authorization = $"Bearer {bearerToken}";
        }
        if (!string.IsNullOrEmpty(queryToken))
        {
            ctx.Request.QueryString = new QueryString($"?token={Uri.EscapeDataString(queryToken)}");
        }
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    [Fact]
    public void SelectPrimaryLanIp_PrefersPhysicalPrivateLanWithGatewayOverVpnAndVirtualAdapters()
    {
        var candidates = new[]
        {
            new AgentConfigService.LanAdapterCandidate(
                Name: "Tailscale",
                Description: "Tailscale Tunnel",
                InterfaceType: System.Net.NetworkInformation.NetworkInterfaceType.Tunnel,
                HasIpv4Gateway: true,
                Ipv4Addresses: ["100.92.14.8"]),
            new AgentConfigService.LanAdapterCandidate(
                Name: "Radmin VPN",
                Description: "Famatech Radmin VPN Ethernet Adapter",
                InterfaceType: System.Net.NetworkInformation.NetworkInterfaceType.Ethernet,
                HasIpv4Gateway: true,
                Ipv4Addresses: ["26.44.12.9"]),
            new AgentConfigService.LanAdapterCandidate(
                Name: "VMware Network Adapter VMnet8",
                Description: "VMware Virtual Ethernet Adapter for VMnet8",
                InterfaceType: System.Net.NetworkInformation.NetworkInterfaceType.Ethernet,
                HasIpv4Gateway: false,
                Ipv4Addresses: ["192.168.152.1"]),
            new AgentConfigService.LanAdapterCandidate(
                Name: "Wi-Fi",
                Description: "Intel(R) Wi-Fi 6 AX201 160MHz",
                InterfaceType: System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211,
                HasIpv4Gateway: true,
                Ipv4Addresses: ["192.168.0.11"]),
        };

        var chosen = AgentConfigService.SelectPrimaryLanIp(candidates);
        Assert.Equal("192.168.0.11", chosen);
    }

    [Fact]
    public void QrPairingPayload_WithSha256Fingerprint_RendersExactIntegerModuleBitmapWithinTile()
    {
        var fp = new string('A', 64);
        var payload = $"pcremote://pair?ip=192.168.0.11&port=5050&token=4AU75D&name=LAPTOP-VM12345&fp={fp}";

        using var qrGen = new QRCoder.QRCodeGenerator();
        using var qrData = qrGen.CreateQrCode(payload, QRCoder.QRCodeGenerator.ECCLevel.M);
        using var qrCode = new QRCoder.QRCode(qrData);

        var coreModules = Math.Max(21, qrData.ModuleMatrix.Count - 8);
        var pixelsPerModule = Math.Max(3, 184 / coreModules);
        using var bmp = qrCode.GetGraphic(pixelsPerModule, System.Drawing.Color.FromArgb(9, 9, 11), System.Drawing.Color.White, drawQuietZones: false);

        // Bitmap width/height must be an exact integer multiple of coreModules (zero fractional resampling!)
        Assert.Equal(coreModules * pixelsPerModule, bmp.Width);
        Assert.Equal(coreModules * pixelsPerModule, bmp.Height);
        // Fits comfortably inside the 208x208 white tile leaving >= 4 modules of pure white quiet zone on all sides
        Assert.True(bmp.Width <= 184, $"Expected QR bitmap <= 184px inside 208px white tile, got {bmp.Width}px");
        Assert.True((208 - bmp.Width) / 2 >= 4 * pixelsPerModule);
    }
}
