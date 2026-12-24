using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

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

public record ChunkUploadInitResult(
    bool Success,
    string Message,
    string? UploadId = null
);

public record ChunkAppendResult(
    bool Success,
    string Message,
    long BytesWritten = 0
);

public sealed class FileTransferService
{
    public const long MaxUploadBytes = 1024L * 1024 * 1024; // 1 GB (1024 MB)
    private const int MaxConcurrentUploadSessions = 8;
    private static readonly TimeSpan UploadSessionIdleTimeout = TimeSpan.FromMinutes(15);

    private sealed class ActiveChunkUploadSession
    {
        public required string UploadId { get; init; }
        public required string NormalizedRoot { get; init; }
        public required string TargetDir { get; init; }
        public required string SafeFileName { get; init; }
        public required string PartFilePath { get; init; }
        public required long TotalSize { get; init; }
        public long BytesWritten { get; set; }
        public bool Aborted { get; set; }
        public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;
        public SemaphoreSlim Lock { get; } = new(1, 1);
    }

    private readonly ConcurrentDictionary<string, ActiveChunkUploadSession> _uploadSessions =
        new(StringComparer.OrdinalIgnoreCase);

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
                if (file.Name.StartsWith(".pcremote_", StringComparison.OrdinalIgnoreCase) &&
                    file.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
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
            return new UploadedFileResult(false, "El archivo supera el límite máximo permitido (1 GB).");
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
                    return new UploadedFileResult(false, "El archivo supera el límite máximo permitido (1 GB).");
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

    public ChunkUploadInitResult StartChunkedUpload(
        string? rootKey,
        string? relativeSubPath,
        string? originalFileName,
        long totalSize)
    {
        PurgeExpiredSessions();

        if (totalSize <= 0)
        {
            return new ChunkUploadInitResult(false, "Selecciona un archivo válido para enviar.");
        }
        if (totalSize > MaxUploadBytes)
        {
            return new ChunkUploadInitResult(false, "El archivo supera el límite máximo permitido (1 GB).");
        }

        var targetDir = ResolveSafePath(
            string.IsNullOrWhiteSpace(rootKey) ? "received" : rootKey,
            relativeSubPath,
            out var normalizedRoot);
        if (targetDir is null)
        {
            return new ChunkUploadInitResult(false, "Carpeta de destino no permitida.");
        }

        if (_uploadSessions.Count >= MaxConcurrentUploadSessions)
        {
            return new ChunkUploadInitResult(false, "Demasiadas transferencias simultáneas en curso.");
        }

        try
        {
            Directory.CreateDirectory(targetDir);
            var uploadId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var safeName = SanitizeFileName(originalFileName);
            var partPath = Path.Combine(targetDir, $".pcremote_{uploadId}.part");

            using (new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                // Reserve temporary .part file exclusively
            }

            var session = new ActiveChunkUploadSession
            {
                UploadId = uploadId,
                NormalizedRoot = normalizedRoot,
                TargetDir = targetDir,
                SafeFileName = safeName,
                PartFilePath = partPath,
                TotalSize = totalSize,
                BytesWritten = 0,
                LastActivityUtc = DateTime.UtcNow
            };

            if (!_uploadSessions.TryAdd(uploadId, session))
            {
                TryDeleteQuietly(partPath);
                session.Lock.Dispose();
                return new ChunkUploadInitResult(false, "No se pudo iniciar la sesión de transferencia.");
            }

            return new ChunkUploadInitResult(true, "Sesión iniciada", uploadId);
        }
        catch (Exception ex)
        {
            return new ChunkUploadInitResult(false, $"No se pudo preparar el archivo en el PC: {ex.Message}");
        }
    }

    public async Task<ChunkAppendResult> AppendUploadChunkAsync(
        string? uploadId,
        long offset,
        Stream chunkStream,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(uploadId) || !_uploadSessions.TryGetValue(uploadId, out var session))
        {
            return new ChunkAppendResult(false, "Sesión de transferencia no encontrada o expirada.");
        }

        await session.Lock.WaitAsync(ct);
        var shouldCleanup = false;
        try
        {
            if (session.Aborted)
            {
                return new ChunkAppendResult(false, "La sesión de transferencia fue cancelada.");
            }

            if (offset != session.BytesWritten)
            {
                return new ChunkAppendResult(
                    false,
                    $"Fragmento fuera de secuencia (esperado {session.BytesWritten}, recibido {offset}).",
                    session.BytesWritten);
            }

            await using var fs = new FileStream(
                session.PartFilePath,
                FileMode.Open,
                FileAccess.Write,
                FileShare.None,
                81920,
                useAsync: true);
            fs.Seek(offset, SeekOrigin.Begin);

            var buffer = new byte[81920];
            int read;
            while ((read = await chunkStream.ReadAsync(buffer, ct)) > 0)
            {
                var nextTotal = session.BytesWritten + read;
                if (nextTotal > session.TotalSize || nextTotal > MaxUploadBytes)
                {
                    session.Aborted = true;
                    shouldCleanup = true;
                    return new ChunkAppendResult(false, "El archivo supera el tamaño declarado o el límite de 1 GB.");
                }

                await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                session.BytesWritten = nextTotal;
            }

            session.LastActivityUtc = DateTime.UtcNow;
            return new ChunkAppendResult(true, "OK", session.BytesWritten);
        }
        catch (Exception ex)
        {
            session.Aborted = true;
            shouldCleanup = true;
            return new ChunkAppendResult(false, $"Error al escribir fragmento: {ex.Message}", session.BytesWritten);
        }
        finally
        {
            session.Lock.Release();
            if (shouldCleanup)
            {
                CancelChunkedUpload(uploadId);
            }
        }
    }

    public UploadedFileResult CompleteChunkedUpload(string? uploadId)
    {
        if (string.IsNullOrWhiteSpace(uploadId) || !_uploadSessions.TryRemove(uploadId, out var session))
        {
            return new UploadedFileResult(false, "Sesión de transferencia no encontrada o ya finalizada.");
        }

        session.Lock.Wait();
        try
        {
            if (session.Aborted || session.BytesWritten != session.TotalSize || !File.Exists(session.PartFilePath))
            {
                TryDeleteQuietly(session.PartFilePath);
                return new UploadedFileResult(false, "La transferencia del archivo quedó incompleta.");
            }

            string? finalPath = null;
            for (var attempt = 0; attempt < 20; attempt++)
            {
                var candidate = GetUniqueFilePath(session.TargetDir, session.SafeFileName);
                try
                {
                    File.Move(session.PartFilePath, candidate, overwrite: false);
                    finalPath = candidate;
                    break;
                }
                catch (IOException) when (File.Exists(candidate))
                {
                    // Concurrent file created with same name; retry next unique suffix
                }
            }

            if (finalPath is null)
            {
                TryDeleteQuietly(session.PartFilePath);
                return new UploadedFileResult(false, "No se pudo asignar un nombre único al archivo recibido.");
            }

            var rootFull = Path.GetFullPath(_roots[session.NormalizedRoot]);
            var rel = Path.GetRelativePath(rootFull, finalPath).Replace('\\', '/');
            var savedName = Path.GetFileName(finalPath);
            return new UploadedFileResult(true, $"Guardado en el PC: {savedName}", savedName, rel, session.BytesWritten);
        }
        catch (Exception ex)
        {
            TryDeleteQuietly(session.PartFilePath);
            return new UploadedFileResult(false, $"Error al finalizar el archivo: {ex.Message}");
        }
        finally
        {
            session.Lock.Release();
            session.Lock.Dispose();
        }
    }

    public bool CancelChunkedUpload(string? uploadId)
    {
        if (string.IsNullOrWhiteSpace(uploadId) || !_uploadSessions.TryRemove(uploadId, out var session))
        {
            return false;
        }

        session.Lock.Wait();
        try
        {
            session.Aborted = true;
            TryDeleteQuietly(session.PartFilePath);
            return true;
        }
        finally
        {
            session.Lock.Release();
            session.Lock.Dispose();
        }
    }

    private void PurgeExpiredSessions()
    {
        var cutoff = DateTime.UtcNow - UploadSessionIdleTimeout;
        foreach (var kv in _uploadSessions)
        {
            if (kv.Value.LastActivityUtc < cutoff)
            {
                CancelChunkedUpload(kv.Key);
            }
        }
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
