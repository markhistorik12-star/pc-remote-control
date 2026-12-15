using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace PCRemote.Agent.Services;

public sealed record NotepadProcessSnapshot(int Pid, DateTime? StartTimeUtc, string MainWindowTitle);

public interface INotepadProcessController
{
    (int Pid, DateTime? StartTimeUtc)? StartNotepad(string filePath);
    IReadOnlyList<NotepadProcessSnapshot> ListNotepadProcesses();
    bool TryTerminateNotepad(int pid);
}

public class NotepadService
{
    private const int MaxContentLength = 2 * 1024 * 1024; // 2 MB
    private const int SW_RESTORE = 9;
    private const string DraftBaseName = "borrador_bloc_de_notas";
    private const string DraftFileName = DraftBaseName + ".txt";

    private static readonly HashSet<string> ReservedDosNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private readonly string _desktopDir;
    private readonly string _documentsNotesDir;
    private readonly string _draftFilePath;
    private readonly bool _launchGuiProcess;
    private readonly INotepadProcessController _processController;
    private readonly object _procLock = new();
    private int? _draftNotepadPid;
    private DateTime? _draftNotepadStartUtc;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    public NotepadService()
        : this(null, null, null, launchGuiProcess: true, processController: null)
    {
    }

    public NotepadService(
        string? customDesktopDir,
        string? customDocumentsNotesDir,
        string? customDraftDir,
        bool launchGuiProcess = true,
        INotepadProcessController? processController = null)
    {
        _desktopDir = !string.IsNullOrWhiteSpace(customDesktopDir)
            ? customDesktopDir
            : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

        _documentsNotesDir = !string.IsNullOrWhiteSpace(customDocumentsNotesDir)
            ? customDocumentsNotesDir
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "Notas PC Remote");

        var draftDir = !string.IsNullOrWhiteSpace(customDraftDir)
            ? customDraftDir
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PCRemoteHub");

        Directory.CreateDirectory(draftDir);
        _draftFilePath = Path.Combine(draftDir, DraftFileName);
        _launchGuiProcess = launchGuiProcess;
        _processController = processController ?? new Win32NotepadProcessController();
    }

    public static string SanitizeTxtFileName(string? rawName)
    {
        var trimmed = (rawName ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return $"Nota_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.txt";
        }

        // Normalize slashes and keep only the leaf segment to block directory traversal
        var normalized = trimmed.Replace('/', '\\');
        var leaf = Path.GetFileName(normalized).Trim().Trim('.');

        var invalidChars = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(leaf.Length);
        foreach (var ch in leaf)
        {
            if (Array.IndexOf(invalidChars, ch) >= 0 || char.IsControl(ch))
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }

        var cleaned = sb.ToString().Trim().Trim('.');
        if (cleaned.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[..^4].Trim().Trim('.');
        }
        else if (Path.HasExtension(cleaned))
        {
            // Force .txt extension by stripping any other extension (.bat, .cmd, .exe, etc.)
            cleaned = Path.GetFileNameWithoutExtension(cleaned).Trim().Trim('.');
        }

        while (cleaned.Contains("..", StringComparison.Ordinal))
        {
            cleaned = cleaned.Replace("..", "_");
        }

        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return $"Nota_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.txt";
        }

        if (ReservedDosNames.Contains(cleaned))
        {
            cleaned = "Nota_" + cleaned;
        }

        if (cleaned.Length > 80)
        {
            cleaned = cleaned[..80].Trim().Trim('.');
        }

        return cleaned + ".txt";
    }

    public (bool Success, string Message, string? SavedPath) SaveNote(
        string? fileName,
        string? content,
        string? location = "desktop",
        bool openInNotepad = true)
    {
        var text = content ?? "";
        if (text.Length > MaxContentLength)
        {
            return (false, "El texto supera el tamaño máximo permitido (2 MB).", null);
        }

        var useDocs = string.Equals(location?.Trim(), "documents", StringComparison.OrdinalIgnoreCase);
        var baseDir = useDocs ? _documentsNotesDir : _desktopDir;

        try
        {
            Directory.CreateDirectory(baseDir);
            var fullBaseDir = Path.GetFullPath(baseDir);
            if (!fullBaseDir.EndsWith(Path.DirectorySeparatorChar))
            {
                fullBaseDir += Path.DirectorySeparatorChar;
            }

            var safeFileName = SanitizeTxtFileName(fileName);
            var (savedFileName, fullPath) = CreateUniqueNoteFileAtomically(fullBaseDir, safeFileName, text);
            if (savedFileName is null || fullPath is null)
            {
                return (false, "Nombre de archivo no permitido.", null);
            }

            CleanupDraftFile();
            if (_launchGuiProcess)
            {
                CloseTrackedDraftProcess();
                if (openInNotepad)
                {
                    LaunchNotepadWithFile(fullPath, trackAsDraft: false);
                }
            }

            var folderLabel = useDocs ? "Documentos\\Notas PC Remote" : "Escritorio";
            return (true, $"Guardado en {folderLabel}: {savedFileName}", fullPath);
        }
        catch (Exception ex)
        {
            return (false, $"No se pudo guardar el archivo: {ex.Message}", null);
        }
    }

    private static (string? SavedFileName, string? FullPath) CreateUniqueNoteFileAtomically(
        string fullBaseDir,
        string safeFileName,
        string text)
    {
        var stem = Path.GetFileNameWithoutExtension(safeFileName);
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        for (var attempt = 0; attempt <= 1000; attempt++)
        {
            var candidateName = attempt switch
            {
                0 => safeFileName,
                < 1000 => $"{stem} ({attempt}).txt",
                _ => $"{stem}_{Guid.NewGuid().ToString("N")[..8]}.txt"
            };

            var candidatePath = Path.GetFullPath(Path.Combine(fullBaseDir, candidateName));
            if (!candidatePath.StartsWith(fullBaseDir, StringComparison.OrdinalIgnoreCase))
            {
                return (null, null);
            }

            if (File.Exists(candidatePath))
            {
                continue;
            }

            try
            {
                using var fs = new FileStream(candidatePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var writer = new StreamWriter(fs, utf8NoBom);
                writer.Write(text);
                writer.Flush();
                return (candidateName, candidatePath);
            }
            catch (IOException) when (File.Exists(candidatePath))
            {
                // Another process created the file concurrently; try next numbered suffix
            }
        }

        throw new IOException("No se pudo generar un nombre de archivo único.");
    }

    public (bool Success, string Message) WritePreview(string? content)
    {
        var text = content ?? "";
        if (text.Length > MaxContentLength)
        {
            return (false, "El texto supera el tamaño máximo permitido (2 MB).");
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_draftFilePath)!);
            File.WriteAllText(_draftFilePath, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            if (_launchGuiProcess)
            {
                CloseTrackedDraftProcess();
                LaunchNotepadWithFile(_draftFilePath, trackAsDraft: true);
            }

            return (true, "Borrador abierto en el Bloc de notas del PC");
        }
        catch (Exception ex)
        {
            return (false, $"No se pudo abrir el Bloc de notas: {ex.Message}");
        }
    }

    public (bool Success, string Message) DiscardNote()
    {
        try
        {
            CleanupDraftFile();

            if (_launchGuiProcess)
            {
                CloseTrackedDraftProcess();
            }

            return (true, "Nota descartada y Bloc de notas cerrado");
        }
        catch (Exception ex)
        {
            return (false, $"Error al descartar la nota: {ex.Message}");
        }
    }

    private void CleanupDraftFile()
    {
        try
        {
            if (File.Exists(_draftFilePath))
            {
                File.Delete(_draftFilePath);
            }
        }
        catch
        {
            // Ignore file lock / delete errors
        }
    }

    private void LaunchNotepadWithFile(string filePath, bool trackAsDraft)
    {
        var started = _processController.StartNotepad(filePath);
        if (trackAsDraft && started is not null)
        {
            lock (_procLock)
            {
                _draftNotepadPid = started.Value.Pid;
                _draftNotepadStartUtc = started.Value.StartTimeUtc;
            }
        }
    }

    private void CloseTrackedDraftProcess()
    {
        int? pid;
        DateTime? startUtc;
        lock (_procLock)
        {
            pid = _draftNotepadPid;
            startUtc = _draftNotepadStartUtc;
            _draftNotepadPid = null;
            _draftNotepadStartUtc = null;
        }

        var runningNotepads = _processController.ListNotepadProcesses();
        foreach (var snap in runningNotepads)
        {
            var isTrackedDraft =
                pid.HasValue &&
                snap.Pid == pid.Value &&
                startUtc.HasValue &&
                snap.StartTimeUtc.HasValue &&
                Math.Abs((snap.StartTimeUtc.Value - startUtc.Value).TotalSeconds) < 2.0;

            var isOrphanDraftWindow =
                !string.IsNullOrWhiteSpace(snap.MainWindowTitle) &&
                snap.MainWindowTitle.Contains(DraftBaseName, StringComparison.OrdinalIgnoreCase);

            if (isTrackedDraft || isOrphanDraftWindow)
            {
                _processController.TryTerminateNotepad(snap.Pid);
            }
        }
    }

    private sealed class Win32NotepadProcessController : INotepadProcessController
    {
        public (int Pid, DateTime? StartTimeUtc)? StartNotepad(string filePath)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "notepad.exe",
                UseShellExecute = false
            };
            psi.ArgumentList.Add(filePath);

            var proc = Process.Start(psi);
            if (proc is null) return null;

            var pid = proc.Id;
            var startUtc = TryGetStartTimeUtc(proc);

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(220);
                    proc.Refresh();
                    if (!proc.HasExited && proc.MainWindowHandle != IntPtr.Zero)
                    {
                        if (IsIconic(proc.MainWindowHandle))
                        {
                            ShowWindow(proc.MainWindowHandle, SW_RESTORE);
                        }
                        SetForegroundWindow(proc.MainWindowHandle);
                    }
                }
                catch
                {
                    // Ignore window focus errors
                }
                finally
                {
                    proc.Dispose();
                }
            });

            return (pid, startUtc);
        }

        public IReadOnlyList<NotepadProcessSnapshot> ListNotepadProcesses()
        {
            var procs = Process.GetProcessesByName("notepad");
            var snapshots = new List<NotepadProcessSnapshot>(procs.Length);
            try
            {
                foreach (var proc in procs)
                {
                    try
                    {
                        if (proc.HasExited) continue;
                        snapshots.Add(new NotepadProcessSnapshot(
                            proc.Id,
                            TryGetStartTimeUtc(proc),
                            TryGetMainWindowTitle(proc)));
                    }
                    catch
                    {
                        // Process exited or inaccessible while inspecting
                    }
                }
            }
            finally
            {
                foreach (var proc in procs) proc.Dispose();
            }

            return snapshots;
        }

        public bool TryTerminateNotepad(int pid)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (!proc.HasExited && proc.ProcessName.Contains("notepad", StringComparison.OrdinalIgnoreCase))
                {
                    proc.Kill(entireProcessTree: true);
                    return true;
                }
            }
            catch
            {
                // Already exited or inaccessible
            }

            return false;
        }

        private static DateTime? TryGetStartTimeUtc(Process proc)
        {
            try
            {
                return proc.StartTime.ToUniversalTime();
            }
            catch
            {
                return null;
            }
        }

        private static string TryGetMainWindowTitle(Process proc)
        {
            try
            {
                return proc.MainWindowTitle ?? "";
            }
            catch
            {
                return "";
            }
        }
    }
}
