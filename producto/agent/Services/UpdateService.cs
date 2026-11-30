using System.Diagnostics;
using System.Net.Http.Headers;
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
    string HtmlUrl
);

public static class UpdateService
{
    public const string CurrentVersion = "1.7.0";
    public const string RepoOwner = "markhistorik12-star";
    public const string RepoName = "pc-remote-control";

    private static readonly string LatestReleaseApiUrl =
        $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";

    private static readonly HttpClient SharedHttp = CreateHttpClient();

    private static HttpClient CreateHttpClient()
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
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;

        var host = uri.Host.ToLowerInvariant();
        if (host == "github.com")
        {
            return uri.AbsolutePath.StartsWith($"/{RepoOwner}/{RepoName}/", StringComparison.OrdinalIgnoreCase);
        }
        return host == "objects.githubusercontent.com" ||
               host == "release-assets.githubusercontent.com" ||
               host.EndsWith(".githubusercontent.com", StringComparison.Ordinal);
    }

    public static string FormatReleaseNotes(string? rawMarkdown)
    {
        if (string.IsNullOrWhiteSpace(rawMarkdown))
            return "• Mejoras generales de estabilidad y rendimiento.";

        var lines = rawMarkdown.Replace("\r\n", "\n").Split('\n');
        var formatted = new List<string>();

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line)) continue;
            if (line.StartsWith("## PC Remote Hub", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith("### Archivos incluidos", StringComparison.OrdinalIgnoreCase)) break;

            // Convert markdown headings into clean section titles
            if (line.StartsWith("### ") || line.StartsWith("## "))
            {
                var heading = line.TrimStart('#', ' ');
                if (formatted.Count > 0) formatted.Add("");
                formatted.Add(heading.ToUpperInvariant());
                continue;
            }

            // Strip markdown bold/italic/backticks cleanly
            var clean = Regex.Replace(line, @"\*\*(.+?)\*\*", "$1");
            clean = Regex.Replace(clean, @"`([^`]+)`", "$1");
            clean = Regex.Replace(clean, @"\*(.+?)\*", "$1");

            if (clean.StartsWith("- ") || clean.StartsWith("* "))
            {
                clean = "• " + clean[2..].Trim();
            }

            formatted.Add(clean);
        }

        return formatted.Count > 0
            ? string.Join(Environment.NewLine, formatted)
            : "• Mejoras generales de estabilidad y rendimiento.";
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
            var htmlUrl = root.TryGetProperty("html_url", out var htmlEl)
                ? htmlEl.GetString() ?? $"https://github.com/{RepoOwner}/{RepoName}/releases/latest"
                : $"https://github.com/{RepoOwner}/{RepoName}/releases/latest";

            string? installerUrl = null;
            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var aName) ? aName.GetString() ?? "" : "";
                    if (name.Equals("PCRemote-Setup.exe", StringComparison.OrdinalIgnoreCase) ||
                        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        var dlUrl = asset.TryGetProperty("browser_download_url", out var urlEl)
                            ? urlEl.GetString()
                            : null;
                        if (IsAllowedDownloadUrl(dlUrl))
                        {
                            installerUrl = dlUrl;
                            if (name.Equals("PCRemote-Setup.exe", StringComparison.OrdinalIgnoreCase))
                                break;
                        }
                    }
                }
            }

            var isNewer = CompareVersions(latestClean, CurrentVersion) > 0;
            return new UpdateInfo(
                UpdateAvailable: isNewer,
                CurrentVersion: CurrentVersion,
                LatestVersion: latestClean,
                Title: title,
                ReleaseNotes: FormatReleaseNotes(body),
                InstallerDownloadUrl: installerUrl,
                HtmlUrl: htmlUrl);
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

        var safeVer = Regex.Replace(info.LatestVersion, @"[^0-9A-Za-z._-]", "");
        var tempInstaller = Path.Combine(Path.GetTempPath(), $"PCRemote-Setup-{safeVer}.exe");

        try
        {
            using var downloadClient = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            downloadClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PCRemoteHub-Agent", CurrentVersion));

            using var resp = await downloadClient.GetAsync(info.InstallerDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return (false, $"Error al descargar (HTTP {(int)resp.StatusCode}).");
            }

            var totalBytes = resp.Content.Headers.ContentLength ?? -1L;
            await using (var remoteStream = await resp.Content.ReadAsStreamAsync(ct))
            await using (var fileStream = new FileStream(tempInstaller, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long readTotal = 0;
                int lastPct = -1;
                int bytesRead;

                while ((bytesRead = await remoteStream.ReadAsync(buffer, ct)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                    readTotal += bytesRead;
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

            progress?.Report(100);

            Process.Start(new ProcessStartInfo
            {
                FileName = tempInstaller,
                Arguments = "--update",
                UseShellExecute = true
            });

            return (true, "Actualización descargada. Instalando y reiniciando...");
        }
        catch (OperationCanceledException)
        {
            try { if (File.Exists(tempInstaller)) File.Delete(tempInstaller); } catch { }
            return (false, "Descarga cancelada.");
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tempInstaller)) File.Delete(tempInstaller); } catch { }
            return (false, $"Error al descargar actualización: {ex.Message}");
        }
    }
}
