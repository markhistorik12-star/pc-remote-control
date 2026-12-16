using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PCRemote.Agent.Services;

public sealed record UpdateInfo(
    bool UpdateAvailable,
    string CurrentVersion,
    string LatestVersion,
    string Title,
    string ReleaseNotes,
    string? InstallerDownloadUrl,
    string HtmlUrl,
    string? ExpectedSha256 = null
);

public static class UpdateService
{
    public const string CurrentVersion = "1.9.3";
    public const string RepoOwner = "markhistorik12-star";
    public const string RepoName = "pc-remote-control";
    public const long MaxInstallerBytes = 300L * 1024 * 1024; // 300 MB hard cap

    private static readonly string CanonicalReleasesUrl =
        $"https://github.com/{RepoOwner}/{RepoName}/releases/latest";

    private static readonly string LatestReleaseApiUrl =
        $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";

    private static readonly HttpClient SharedHttp = CreateApiHttpClient();

    private static HttpClient CreateApiHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PCRemoteHub-Agent", CurrentVersion));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static int CompareVersions(string? remoteVersion, string? localVersion)
    {
        var r = ParseVersionParts(remoteVersion);
        var l = ParseVersionParts(localVersion);

        for (int i = 0; i < 3; i++)
        {
            if (r[i] != l[i]) return r[i].CompareTo(l[i]);
        }
        return 0;
    }

    private static int[] ParseVersionParts(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [0, 0, 0];
        var clean = raw.Trim();
        if (clean.StartsWith('v') || clean.StartsWith('V'))
            clean = clean[1..];

        var dashIdx = clean.IndexOf('-');
        if (dashIdx >= 0) clean = clean[..dashIdx];

        var parts = clean.Split('.');
        int major = parts.Length > 0 && int.TryParse(parts[0], out var a) ? a : 0;
        int minor = parts.Length > 1 && int.TryParse(parts[1], out var b) ? b : 0;
        int patch = parts.Length > 2 && int.TryParse(parts[2], out var c) ? c : 0;
        return [major, minor, patch];
    }

    public static bool IsAllowedDownloadUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;

        var host = uri.Host.ToLowerInvariant();
        if (host == "github.com")
        {
            return uri.AbsolutePath.StartsWith($"/{RepoOwner}/{RepoName}/releases/download/", StringComparison.OrdinalIgnoreCase);
        }

        // Only official GitHub Release binary CDN hosts (blocks raw.githubusercontent.com / gist / avatars)
        return host is "objects.githubusercontent.com" or "release-assets.githubusercontent.com";
    }

    public static bool IsAllowedReleasePageUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;

        return uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
               uri.AbsolutePath.StartsWith($"/{RepoOwner}/{RepoName}/releases", StringComparison.OrdinalIgnoreCase);
    }

    public static string SanitizeReleasePageUrl(string? candidate) =>
        IsAllowedReleasePageUrl(candidate) ? candidate!.Trim() : CanonicalReleasesUrl;

    private enum NotesSectionKind { General, WindowsOnly, AndroidOnly }

    private static NotesSectionKind ClassifyHeading(string heading)
    {
        var h = heading.Trim().ToLowerInvariant();
        bool isAndroid = h.Contains("android") || h.Contains(".apk") || h.Contains("apk") || h.Contains("móvil") || h.Contains("movil");
        bool isWindows = h.Contains("windows") || h.Contains(".exe") || h.Contains("agente") || h.Contains("instalador");

        if (isAndroid && !isWindows) return NotesSectionKind.AndroidOnly;
        if (isWindows && !isAndroid) return NotesSectionKind.WindowsOnly;
        return NotesSectionKind.General;
    }

    public static string FormatReleaseNotes(string? rawMarkdown)
    {
        if (string.IsNullOrWhiteSpace(rawMarkdown))
            return "• Mejoras generales de estabilidad y rendimiento en Windows.";

        var lines = rawMarkdown.Replace("\r\n", "\n").Split('\n');
        var windowsLines = new List<string>();
        var generalLines = new List<string>();
        bool hasPlatformSections = false;
        var currentSection = NotesSectionKind.General;

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line)) continue;
            if (line.StartsWith("## PC Remote Hub", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith("### Archivos incluidos", StringComparison.OrdinalIgnoreCase)) break;

            if (line.StartsWith("### ") || line.StartsWith("## "))
            {
                var heading = line.TrimStart('#', ' ');
                currentSection = ClassifyHeading(heading);
                if (currentSection is NotesSectionKind.WindowsOnly or NotesSectionKind.AndroidOnly)
                {
                    hasPlatformSections = true;
                    continue;
                }

                if (generalLines.Count > 0) generalLines.Add("");
                generalLines.Add(heading.ToUpperInvariant());
                continue;
            }

            if (currentSection == NotesSectionKind.AndroidOnly)
            {
                continue;
            }

            var clean = Regex.Replace(line, @"\*\*(.+?)\*\*", "$1");
            clean = Regex.Replace(clean, @"`([^`]+)`", "$1");
            clean = Regex.Replace(clean, @"\*(.+?)\*", "$1");

            if (clean.StartsWith("- ") || clean.StartsWith("* "))
            {
                clean = "• " + clean[2..].Trim();
            }

            if (currentSection == NotesSectionKind.WindowsOnly)
            {
                windowsLines.Add(clean);
            }
            else
            {
                generalLines.Add(clean);
            }
        }

        var selected = hasPlatformSections
            ? (windowsLines.Count > 0 ? windowsLines : ["• Mejoras internas y compatibilidad en el agente de Windows."])
            : generalLines;

        return selected.Count > 0
            ? string.Join(Environment.NewLine, selected)
            : "• Mejoras generales de estabilidad y rendimiento en Windows.";
    }

    public static async Task<UpdateInfo?> CheckForUpdateAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await SharedHttp.GetAsync(LatestReleaseApiUrl, ct);
            if (!resp.IsSuccessStatusCode) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;

            var tagName = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
            var latestClean = tagName.TrimStart('v', 'V');
            if (string.IsNullOrWhiteSpace(latestClean)) return null;

            var title = root.TryGetProperty("name", out var nameEl) && !string.IsNullOrWhiteSpace(nameEl.GetString())
                ? nameEl.GetString()!
                : $"PC Remote Hub v{latestClean}";

            var body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? "" : "";
            var rawHtmlUrl = root.TryGetProperty("html_url", out var htmlEl) ? htmlEl.GetString() : null;
            var htmlUrl = SanitizeReleasePageUrl(rawHtmlUrl);

            string? installerUrl = null;
            string? installerFileName = null;
            string? checksumsUrl = null;
            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var aName) ? aName.GetString() ?? "" : "";
                    var dlUrl = asset.TryGetProperty("browser_download_url", out var urlEl)
                        ? urlEl.GetString()
                        : null;
                    if (!IsAllowedDownloadUrl(dlUrl)) continue;

                    if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("SHA256SUMS", StringComparison.OrdinalIgnoreCase))
                    {
                        checksumsUrl = dlUrl;
                    }
                    else if (name.Equals("PCRemote-Setup.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        installerUrl = dlUrl;
                        installerFileName = name;
                    }
                    else if (installerUrl is null && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        installerUrl = dlUrl;
                        installerFileName = name;
                    }
                }
            }

            string? expectedSha256 = null;
            if (!string.IsNullOrWhiteSpace(installerFileName))
            {
                if (!string.IsNullOrWhiteSpace(checksumsUrl))
                {
                    var manifestText = await DownloadSmallTextAssetAsync(checksumsUrl, ct);
                    expectedSha256 = TryParseSha256Manifest(manifestText, installerFileName);
                }
                expectedSha256 ??= TryParseSha256Manifest(body, installerFileName);
            }

            var isNewer = CompareVersions(latestClean, CurrentVersion) > 0;
            return new UpdateInfo(
                UpdateAvailable: isNewer,
                CurrentVersion: CurrentVersion,
                LatestVersion: latestClean,
                Title: title,
                ReleaseNotes: FormatReleaseNotes(body),
                InstallerDownloadUrl: installerUrl,
                HtmlUrl: htmlUrl,
                ExpectedSha256: expectedSha256);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<(bool Success, string Message)> DownloadAndLaunchInstallerAsync(
        UpdateInfo info,
        IProgress<int>? progress,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.InstallerDownloadUrl) || !IsAllowedDownloadUrl(info.InstallerDownloadUrl))
        {
            return (false, "No se encontró el archivo instalador en el Release de GitHub.");
        }

        // Fail-Closed (HIGH-04): require a valid SHA-256 checksum from the Release before executing as Admin
        var expectedSha256 = NormalizeSha256Hex(info.ExpectedSha256);
        if (expectedSha256 is null)
        {
            return (false, "El Release no incluye verificación SHA-256 (SHA256SUMS.txt). Por seguridad no se ejecutará el instalador.");
        }

        var safeVer = Regex.Replace(info.LatestVersion, @"[^0-9A-Za-z._-]", "");
        if (string.IsNullOrWhiteSpace(safeVer)) safeVer = "latest";

        // Store inside user-private LocalAppData directory instead of shared world-writable %TEMP%
        var updatesDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PCRemoteHub",
            "Updates");
        Directory.CreateDirectory(updatesDir);
        AgentConfigService.TryHardenDirectoryAcl(updatesDir);

        var tempInstaller = Path.Combine(updatesDir, $"PCRemote-Setup-{safeVer}.exe");

        try
        {
            using var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(15)
            };
            using var downloadClient = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
            downloadClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PCRemoteHub-Agent", CurrentVersion));

            HttpResponseMessage? resp = null;
            var currentUrl = info.InstallerDownloadUrl.Trim();

            try
            {
                for (int hop = 0; hop < 6; hop++)
                {
                    if (!IsAllowedDownloadUrl(currentUrl))
                    {
                        return (false, "Redirección de descarga bloqueada por seguridad.");
                    }

                    resp = await downloadClient.GetAsync(currentUrl, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (resp.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                    {
                        var nextLoc = resp.Headers.Location;
                        resp.Dispose();
                        resp = null;
                        if (nextLoc is null)
                        {
                            return (false, "Redirección inválida al descargar actualización.");
                        }
                        var resolvedUri = nextLoc.IsAbsoluteUri ? nextLoc : new Uri(new Uri(currentUrl), nextLoc);
                        currentUrl = resolvedUri.AbsoluteUri;
                        continue;
                    }
                    break;
                }

                if (resp is null || !resp.IsSuccessStatusCode)
                {
                    var code = resp != null ? (int)resp.StatusCode : 0;
                    return (false, $"Error al descargar (HTTP {code}).");
                }

                var totalBytes = resp.Content.Headers.ContentLength ?? -1L;
                if (totalBytes > MaxInstallerBytes)
                {
                    return (false, "El archivo supera el tamaño máximo permitido.");
                }

                await using (var remoteStream = await resp.Content.ReadAsStreamAsync(ct))
                await using (var fileStream = new FileStream(tempInstaller, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    var buffer = new byte[81920];
                    long readTotal = 0;
                    int lastPct = -1;
                    int bytesRead;

                    while ((bytesRead = await remoteStream.ReadAsync(buffer, ct)) > 0)
                    {
                        readTotal += bytesRead;
                        if (readTotal > MaxInstallerBytes)
                        {
                            fileStream.Close();
                            TryDeleteQuietly(tempInstaller);
                            return (false, "El archivo descargado excede el tamaño máximo permitido.");
                        }

                        await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                        if (totalBytes > 0)
                        {
                            var pct = (int)Math.Min(100, (readTotal * 100L) / totalBytes);
                            if (pct != lastPct)
                            {
                                lastPct = pct;
                                progress?.Report(pct);
                            }
                        }
                    }
                }
            }
            finally
            {
                resp?.Dispose();
            }

            // Verify Windows PE 'MZ' magic bytes before executing downloaded installer
            if (!HasValidPeHeader(tempInstaller))
            {
                TryDeleteQuietly(tempInstaller);
                return (false, "El instalador descargado está corrupto o no es un ejecutable válido.");
            }

            // Verify cryptographic SHA-256 integrity (constant-time) against Release manifest
            if (!VerifyFileSha256(tempInstaller, expectedSha256))
            {
                TryDeleteQuietly(tempInstaller);
                return (false, "La verificación de integridad SHA-256 falló. El archivo descargado podría estar alterado.");
            }

            // Verify Windows Authenticode signature policy (rejects tampered signatures and publisher downgrade)
            var (sigAllowed, sigReason) = VerifyAuthenticodePolicy(tempInstaller, Environment.ProcessPath);
            if (!sigAllowed)
            {
                TryDeleteQuietly(tempInstaller);
                return (false, sigReason);
            }

            progress?.Report(100);

            // UseShellExecute = true is required by Windows to elevate a requireAdministrator installer via UAC
            var psi = new ProcessStartInfo
            {
                FileName = tempInstaller,
                Arguments = "--update",
                UseShellExecute = true
            };
            Process.Start(psi);

            return (true, "Actualización verificada (SHA-256). Instalando y reiniciando...");
        }
        catch (OperationCanceledException)
        {
            TryDeleteQuietly(tempInstaller);
            return (false, "Descarga cancelada.");
        }
        catch (Exception ex)
        {
            TryDeleteQuietly(tempInstaller);
            return (false, $"Error al descargar actualización: {ex.Message}");
        }
    }

    public static string? NormalizeSha256Hex(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var clean = raw.Trim().ToLowerInvariant();
        if (clean.Length != 64) return null;
        foreach (var c in clean)
        {
            bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
            if (!isHex) return null;
        }
        return clean;
    }

    public static string? TryParseSha256Manifest(string? manifestText, string expectedFileName)
    {
        if (string.IsNullOrWhiteSpace(manifestText) || string.IsNullOrWhiteSpace(expectedFileName))
            return null;

        var targetName = Path.GetFileName(expectedFileName.Trim());
        var lines = manifestText.Replace("\r\n", "\n").Split('\n');
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            // Standard sha256sum format: "<64-hex>  PCRemote-Setup.exe" or "<64-hex> *PCRemote-Setup.exe"
            var match = Regex.Match(line, @"^([0-9a-fA-F]{64})\s+\*?(.+)$");
            if (match.Success)
            {
                var filePart = Path.GetFileName(match.Groups[2].Value.Trim().Trim('`', '"', '\''));
                if (filePart.Equals(targetName, StringComparison.OrdinalIgnoreCase))
                {
                    return NormalizeSha256Hex(match.Groups[1].Value);
                }
            }
        }
        return null;
    }

    public static string ComputeFileSha256Hex(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool VerifyFileSha256(string filePath, string? expectedSha256)
    {
        var expected = NormalizeSha256Hex(expectedSha256);
        if (expected is null || !File.Exists(filePath)) return false;

        try
        {
            var actual = ComputeFileSha256Hex(filePath);
            return CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(actual),
                Encoding.ASCII.GetBytes(expected));
        }
        catch
        {
            return false;
        }
    }

    private static async Task<string?> DownloadSmallTextAssetAsync(string url, CancellationToken ct)
    {
        try
        {
            using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(10) };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PCRemoteHub-Agent", CurrentVersion));

            var currentUrl = url.Trim();
            HttpResponseMessage? resp = null;
            try
            {
                for (int hop = 0; hop < 6; hop++)
                {
                    if (!IsAllowedDownloadUrl(currentUrl)) return null;
                    resp = await client.GetAsync(currentUrl, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (resp.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                    {
                        var nextLoc = resp.Headers.Location;
                        resp.Dispose();
                        resp = null;
                        if (nextLoc is null) return null;
                        currentUrl = (nextLoc.IsAbsoluteUri ? nextLoc : new Uri(new Uri(currentUrl), nextLoc)).AbsoluteUri;
                        continue;
                    }
                    break;
                }

                if (resp is null || !resp.IsSuccessStatusCode) return null;
                if ((resp.Content.Headers.ContentLength ?? 0) > 65536) return null;

                var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                if (bytes.Length > 65536) return null;
                return Encoding.UTF8.GetString(bytes);
            }
            finally
            {
                resp?.Dispose();
            }
        }
        catch
        {
            return null;
        }
    }

    #region Windows Authenticode Verification (WinVerifyTrust)

    private const uint WTD_UI_NONE = 2;
    private const uint WTD_REVOKE_NONE = 0;
    private const uint WTD_CHOICE_FILE = 1;
    private const uint WTD_STATEACTION_VERIFY = 1;
    private const uint WTD_STATEACTION_CLOSE = 2;
    private const uint TRUST_E_NOSIGNATURE = 0x800B0100;

    private static readonly Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 =
        new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern uint WinVerifyTrust(IntPtr hwnd, [In] ref Guid pgActionID, [In] ref WINTRUST_DATA pWVTData);

    private static uint CheckWinTrustStatus(string filePath)
    {
        var fileInfo = new WINTRUST_FILE_INFO
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
            pcwszFilePath = filePath,
            hFile = IntPtr.Zero,
            pgKnownSubject = IntPtr.Zero
        };

        var fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = WTD_UI_NONE,
                fdwRevocationChecks = WTD_REVOKE_NONE,
                dwUnionChoice = WTD_CHOICE_FILE,
                pFile = fileInfoPtr,
                dwStateAction = WTD_STATEACTION_VERIFY
            };

            var action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
            uint status = WinVerifyTrust(IntPtr.Zero, ref action, ref data);

            // Release WinVerifyTrust state handle
            data.dwStateAction = WTD_STATEACTION_CLOSE;
            _ = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            return status;
        }
        finally
        {
            Marshal.FreeHGlobal(fileInfoPtr);
        }
    }

    private static string? TryGetSignerThumbprint(string filePath)
    {
        try
        {
#pragma warning disable SYSLIB0057
            using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(filePath));
#pragma warning restore SYSLIB0057
            return cert.Thumbprint;
        }
        catch
        {
            return null;
        }
    }

    public static (bool Allowed, string Reason) VerifyAuthenticodePolicy(string downloadedFilePath, string? currentExecutablePath)
    {
        if (!File.Exists(downloadedFilePath))
            return (false, "El archivo descargado no existe.");

        uint downloadedStatus = CheckWinTrustStatus(downloadedFilePath);
        bool currentIsSigned = !string.IsNullOrWhiteSpace(currentExecutablePath) &&
                               File.Exists(currentExecutablePath) &&
                               CheckWinTrustStatus(currentExecutablePath) == 0;

        if (downloadedStatus == 0)
        {
            if (currentIsSigned)
            {
                var currentThumb = TryGetSignerThumbprint(currentExecutablePath!);
                var downloadedThumb = TryGetSignerThumbprint(downloadedFilePath);
                if (string.IsNullOrEmpty(currentThumb) ||
                    string.IsNullOrEmpty(downloadedThumb) ||
                    !string.Equals(currentThumb, downloadedThumb, StringComparison.OrdinalIgnoreCase))
                {
                    return (false, "La firma Authenticode del instalador no coincide con el publicador actual.");
                }
            }
            return (true, "Firma Authenticode válida.");
        }

        if (downloadedStatus == TRUST_E_NOSIGNATURE)
        {
            if (currentIsSigned)
            {
                return (false, "Bloqueado por seguridad: el instalador descargado no tiene firma Authenticode.");
            }
            // Open-source unsigned build: allowed ONLY because SHA-256 verification against SHA256SUMS.txt already passed
            return (true, "Verificado por SHA-256 (compilación sin firma Authenticode).");
        }

        return (false, $"Firma Authenticode inválida o alterada (0x{downloadedStatus:X8}).");
    }

    #endregion

    private static bool HasValidPeHeader(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length < 4096) return false;
            Span<byte> header = stackalloc byte[2];
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return fs.Read(header) == 2 && header[0] == 0x4D && header[1] == 0x5A; // 'MZ'
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
