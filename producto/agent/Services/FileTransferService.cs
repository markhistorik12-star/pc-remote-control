using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PCRemote.Agent.Services;

public record FileEntryDto(
    string Name,
    string RelativePath,
    bool IsDirectory,
    long Size,
    long ModifiedAt
);

public record FileListResult(
    bool Success,
    string Message,
    string Root,
    string CurrentPath,
    IReadOnlyList<FileEntryDto> Entries
);

public record UploadedFileResult(
    bool Success,
    string Message,
    string? FileName = null,
    string? RelativePath = null,
    long Size = 0
);

public sealed class FileTransferService
{
    public const long MaxUploadBytes = 250L * 1024 * 1024; // 250 MB

    private static readonly Guid FOLDERID_Downloads = new("374DE290-123F-4565-9164-39C4925E467B");

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly HashSet<string> HiddenNoiseNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktop.ini", "thumbs.db", ".ds_store"
    };

    private readonly Dictionary<string, string> _roots;

    [DllImport("shell32.dll", PreserveSig = true)]
    private static extern int SHGetKnownFolderPath(
        [In] ref Guid rfid,
        uint dwFlags,
        IntPtr hToken,
        out IntPtr ppszPath);

    public FileTransferService(Dictionary<string, string>? customRoots = null)
    {
        if (customRoots != null && customRoots.Count > 0)
        {
            _roots = new Dictionary<string, string>(customRoots, StringComparer.OrdinalIgnoreCase);
            return;
        }

        var downloads = GetDownloadsFolder();
        var received = Path.Combine(downloads, "PC Remote Hub");
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);

        _roots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["received"] = received,
            ["downloads"] = downloads,
            ["desktop"] = desktop,
            ["documents"] = documents,
            ["pictures"] = pictures
        };
    }

    public string? ResolveSafePath(string? rootKey, string? relativeSubPath, out string normalizedRoot)
    {
        normalizedRoot = (rootKey ?? "downloads").Trim().ToLowerInvariant();
        if (!_roots.TryGetValue(normalizedRoot, out var rootDir) || string.IsNullOrWhiteSpace(rootDir))
        {
            return null;
        }

        var fullRoot = Path.GetFullPath(rootDir);
        if (normalizedRoot == "received" && !Directory.Exists(fullRoot))
        {
            try { Directory.CreateDirectory(fullRoot); } catch { }
        }

        var cleanSub = (relativeSubPath ?? "").Trim();
        if (string.IsNullOrEmpty(cleanSub))
        {
            return fullRoot;
        }

        if (cleanSub.Contains('\0') ||
            cleanSub.Contains(':') ||
            cleanSub.StartsWith('\\') ||
            cleanSub.StartsWith('/'))
        {
            return null;
        }

        var segments = cleanSub.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg == "." || seg == "..") return null;
        }

        var combined = Path.GetFullPath(Path.Combine([fullRoot, .. segments]));
        var rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;

        if (!combined.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) &&
            !combined.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (ContainsReparsePoint(fullRoot, combined))
        {
            return null;
        }

        return combined;
    }

    private static bool ContainsReparsePoint(string fullRoot, string fullTarget)
    {
        try
        {
            var current = fullRoot;
            if (Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }

            var rel = Path.GetRelativePath(fullRoot, fullTarget);
            if (rel == "." || string.IsNullOrEmpty(rel)) return false;

            foreach (var part in rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if (File.Exists(current) || Directory.Exists(current))
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    {
                        return true;
                    }
                }
            }
        }
        catch
        {
            return true;
        }

        return false;
    }

    public FileListResult ListDirectory(string? rootKey, string? relativeSubPath)
    {
        var fullPath = ResolveSafePath(rootKey, relativeSubPath, out var normalizedRoot);
        if (fullPath is null)
        {
            return new FileListResult(false, "Carpeta no permitida o ruta inválida", normalizedRoot, "", []);
        }

        if (!Directory.Exists(fullPath))
        {
            return new FileListResult(true, "Carpeta vacía", normalizedRoot, NormalizeRelative(relativeSubPath), []);
        }

        var rootFull = Path.GetFullPath(_roots[normalizedRoot]);
        var entries = new List<FileEntryDto>();

        try
        {
            var dirInfo = new DirectoryInfo(fullPath);

            foreach (var sub in dirInfo.EnumerateDirectories())
            {
                if ((sub.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0) continue;
                var rel = Path.GetRelativePath(rootFull, sub.FullName).Replace('\\', '/');
                entries.Add(new FileEntryDto(
                    sub.Name,
                    rel,
                    IsDirectory: true,
                    Size: 0,
                    ModifiedAt: new DateTimeOffset(sub.LastWriteTimeUtc).ToUnixTimeMilliseconds()));
            }

            foreach (var file in dirInfo.EnumerateFiles())
            {
                if ((file.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0) continue;
                if (HiddenNoiseNames.Contains(file.Name)) continue;
                var rel = Path.GetRelativePath(rootFull, file.FullName).Replace('\\', '/');
                entries.Add(new FileEntryDto(
                    file.Name,
                    rel,
                    IsDirectory: false,
                    Size: file.Length,
                    ModifiedAt: new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeMilliseconds()));
            }
        }
        catch (Exception ex)
        {
            return new FileListResult(false, $"No se pudo leer la carpeta: {ex.Message}", normalizedRoot, NormalizeRelative(relativeSubPath), []);
        }

        var ordered = entries
            .OrderByDescending(e => e.IsDirectory)
            .ThenByDescending(e => e.ModifiedAt)
            .Take(250)
            .ToList();

        return new FileListResult(true, "OK", normalizedRoot, NormalizeRelative(relativeSubPath), ordered);
    }

    public async Task<UploadedFileResult> SaveUploadedFileAsync(
        string? rootKey,
        string? relativeSubPath,
        string? originalFileName,
        Stream contentStream,
        long contentLength,
        CancellationToken ct)
    {
        if (contentLength > MaxUploadBytes)
        {
            return new UploadedFileResult(false, "El archivo supera el límite máximo permitido (250 MB).");
        }

        var targetDir = ResolveSafePath(string.IsNullOrWhiteSpace(rootKey) ? "received" : rootKey, relativeSubPath, out var normalizedRoot);
        if (targetDir is null)
        {
            return new UploadedFileResult(false, "Carpeta de destino no permitida.");
        }

        Directory.CreateDirectory(targetDir);

        var safeName = SanitizeFileName(originalFileName);
        var finalPath = GetUniqueFilePath(targetDir, safeName);

        long totalWritten = 0;
        try
        {
            await using var fs = new FileStream(finalPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            var buffer = new byte[81920];
            int read;
            while ((read = await contentStream.ReadAsync(buffer, ct)) > 0)
            {
                totalWritten += read;
                if (totalWritten > MaxUploadBytes)
                {
                    fs.Close();
                    TryDeleteQuietly(finalPath);
                    return new UploadedFileResult(false, "El archivo supera el límite máximo permitido (250 MB).");
                }
                await fs.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }
        catch (Exception ex)
        {
            TryDeleteQuietly(finalPath);
            return new UploadedFileResult(false, $"Error al guardar el archivo: {ex.Message}");
        }

        var rootFull = Path.GetFullPath(_roots[normalizedRoot]);
        var rel = Path.GetRelativePath(rootFull, finalPath).Replace('\\', '/');
        var savedName = Path.GetFileName(finalPath);

        return new UploadedFileResult(true, $"Guardado en el PC: {savedName}", savedName, rel, totalWritten);
    }

    public (bool Found, string? FullPath, string? FileName, string ContentType) TryGetDownloadFile(string? rootKey, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return (false, null, null, "application/octet-stream");
        }

        var fullPath = ResolveSafePath(rootKey, relativePath, out _);
        if (fullPath is null || !File.Exists(fullPath))
        {
            return (false, null, null, "application/octet-stream");
        }

        var fileName = Path.GetFileName(fullPath);
        return (true, fullPath, fileName, GetContentType(fileName));
    }

    public (bool Success, string Message) OpenFolderInExplorer(string? rootKey, string? relativeSubPath)
    {
        var fullPath = ResolveSafePath(string.IsNullOrWhiteSpace(rootKey) ? "received" : rootKey, relativeSubPath, out _);
        if (fullPath is null)
        {
            return (false, "Carpeta no permitida.");
        }

        Directory.CreateDirectory(fullPath);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                UseShellExecute = false
            };
            psi.ArgumentList.Add(fullPath);
            Process.Start(psi);
            return (true, "Carpeta abierta en el PC");
        }
        catch (Exception ex)
        {
            return (false, $"No se pudo abrir la carpeta: {ex.Message}");
        }
    }

    public static string SanitizeFileName(string? rawName)
    {
        var baseName = Path.GetFileName((rawName ?? "").Replace('\\', '/')).Trim();
        if (string.IsNullOrWhiteSpace(baseName))
        {
            return $"archivo_{DateTime.Now:yyyyMMdd_HHmmss}.bin";
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        var cleaned = new string(baseName.Select(c => invalidChars.Contains(c) || c < 32 ? '_' : c).ToArray()).Trim(' ', '.');
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            cleaned = $"archivo_{DateTime.Now:yyyyMMdd_HHmmss}.bin";
        }

        var stem = Path.GetFileNameWithoutExtension(cleaned);
        var ext = Path.GetExtension(cleaned);
        if (ReservedWindowsNames.Contains(stem))
        {
            stem = "_" + stem;
        }
        if (stem.Length > 120) stem = stem[..120];
        if (ext.Length > 20) ext = ext[..20];

        return stem + ext;
    }

    private static string GetUniqueFilePath(string dir, string fileName)
    {
        var candidate = Path.Combine(dir, fileName);
        if (!File.Exists(candidate)) return candidate;

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (int i = 1; i < 1000; i++)
        {
            var next = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(next)) return next;
        }
        return Path.Combine(dir, $"{stem}_{Guid.NewGuid().ToString("N")[..6]}{ext}");
    }

    private static string NormalizeRelative(string? rel)
    {
        if (string.IsNullOrWhiteSpace(rel)) return "";
        return string.Join('/', rel.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries));
    }

    private static string GetDownloadsFolder()
    {
        var guid = FOLDERID_Downloads;
        IntPtr pPath = IntPtr.Zero;
        try
        {
            if (SHGetKnownFolderPath(ref guid, 0, IntPtr.Zero, out pPath) == 0 && pPath != IntPtr.Zero)
            {
                var path = Marshal.PtrToStringUni(pPath);
                if (!string.IsNullOrWhiteSpace(path)) return path;
            }
        }
        catch { }
        finally
        {
            if (pPath != IntPtr.Zero) Marshal.FreeCoTaskMem(pPath);
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    private static void TryDeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static string GetContentType(string fileName) =>
        Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".pdf" => "application/pdf",
            ".txt" or ".log" or ".md" => "text/plain; charset=utf-8",
            ".mp4" => "video/mp4",
            ".mp3" => "audio/mpeg",
            ".zip" => "application/zip",
            ".apk" => "application/vnd.android.package-archive",
            _ => "application/octet-stream"
        };
}
