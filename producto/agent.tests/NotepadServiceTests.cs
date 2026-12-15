using PCRemote.Agent.Services;
using Xunit;

namespace PCRemote.Agent.Tests;

public sealed class NotepadServiceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _desktopDir;
    private readonly string _docsDir;
    private readonly string _draftDir;

    public NotepadServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "PCRemoteNotepadTests_" + Guid.NewGuid().ToString("N"));
        _desktopDir = Path.Combine(_tempRoot, "Desktop");
        _docsDir = Path.Combine(_tempRoot, "Documents", "Notas PC Remote");
        _draftDir = Path.Combine(_tempRoot, "Drafts");
        Directory.CreateDirectory(_desktopDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void SaveNote_WritesUtf8TxtFileToDesktopAndDocuments()
    {
        var svc = new NotepadService(_desktopDir, _docsDir, _draftDir, launchGuiProcess: false);

        var content = "¡Hola mundo!\nLista de compras:\n- Café\n- Piña";
        var (ok1, msg1, path1) = svc.SaveNote("lista_compras", content, "desktop", openInNotepad: false);

        Assert.True(ok1);
        Assert.Contains("lista_compras.txt", msg1);
        Assert.NotNull(path1);
        Assert.Equal(Path.Combine(_desktopDir, "lista_compras.txt"), path1);
        Assert.Equal(content, File.ReadAllText(path1!));

        var (ok2, _, path2) = svc.SaveNote("apuntes.txt", "Nota en documentos", "documents", openInNotepad: false);
        Assert.True(ok2);
        Assert.Equal(Path.Combine(_docsDir, "apuntes.txt"), path2);
        Assert.Equal("Nota en documentos", File.ReadAllText(path2!));
    }

    [Theory]
    [InlineData("../../Windows/System32/evil.exe", "evil.txt")]
    [InlineData(@"..\otro\script.bat", "script.txt")]
    [InlineData("CON", "Nota_CON.txt")]
    [InlineData("NUL.txt", "Nota_NUL.txt")]
    [InlineData("mi:archivo*raro?.cmd", "mi_archivo_raro_.txt")]
    public void SanitizeTxtFileName_NeutralizesTraversalExecutableExtensionsAndReservedNames(
        string maliciousInput,
        string expectedSafeName)
    {
        var actual = NotepadService.SanitizeTxtFileName(maliciousInput);
        Assert.Equal(expectedSafeName, actual);

        var svc = new NotepadService(_desktopDir, _docsDir, _draftDir, launchGuiProcess: false);
        var (ok, _, savedPath) = svc.SaveNote(maliciousInput, "contenido seguro", "desktop", openInNotepad: false);

        Assert.True(ok);
        Assert.NotNull(savedPath);
        Assert.StartsWith(Path.GetFullPath(_desktopDir), savedPath!);
        Assert.EndsWith(".txt", savedPath!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WritePreviewAndDiscardNote_CreateAndRemoveDraftFileCleanly()
    {
        var svc = new NotepadService(_desktopDir, _docsDir, _draftDir, launchGuiProcess: false);
        var draftFile = Path.Combine(_draftDir, "borrador_bloc_de_notas.txt");

        var (previewOk, _) = svc.WritePreview("Borrador temporal desde el celular");
        Assert.True(previewOk);
        Assert.True(File.Exists(draftFile));
        Assert.Equal("Borrador temporal desde el celular", File.ReadAllText(draftFile));

        var (discardOk, _) = svc.DiscardNote();
        Assert.True(discardOk);
        Assert.False(File.Exists(draftFile));
    }

    [Fact]
    public void SaveNote_NeverOverwritesExistingFiles_GeneratesUniqueNumberedNames()
    {
        var existingPath = Path.Combine(_desktopDir, "notas.txt");
        File.WriteAllText(existingPath, "Documento original importante del usuario");

        var svc = new NotepadService(_desktopDir, _docsDir, _draftDir, launchGuiProcess: false);

        var (ok1, msg1, savedPath1) = svc.SaveNote("notas", "Nueva nota 1", "desktop", openInNotepad: false);
        Assert.True(ok1);
        Assert.Equal(Path.Combine(_desktopDir, "notas (1).txt"), savedPath1);
        Assert.Contains("notas (1).txt", msg1);

        // Extension-stripped name ("notas.pdf" -> "notas.txt") must also avoid clobbering existing files
        var (ok2, msg2, savedPath2) = svc.SaveNote("notas.pdf", "Nueva nota 2", "desktop", openInNotepad: false);
        Assert.True(ok2);
        Assert.Equal(Path.Combine(_desktopDir, "notas (2).txt"), savedPath2);
        Assert.Contains("notas (2).txt", msg2);

        // Original user file on Desktop must remain 100% intact
        Assert.Equal("Documento original importante del usuario", File.ReadAllText(existingPath));
        Assert.Equal("Nueva nota 1", File.ReadAllText(savedPath1!));
        Assert.Equal("Nueva nota 2", File.ReadAllText(savedPath2!));
    }

    [Fact]
    public void DiscardNote_ClosesOnlyTrackedOrDraftNotepad_NeverKillsUnrelatedUserNotepadWindows()
    {
        var fakeRunner = new FakeNotepadProcessController();
        // Pre-existing user Notepad windows with unsaved work
        fakeRunner.SeedRunningNotepad(pid: 1001, startUtc: new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc), windowTitle: "*apuntes_universidad.txt - Bloc de notas");
        fakeRunner.SeedRunningNotepad(pid: 1002, startUtc: new DateTime(2026, 12, 15, 10, 5, 0, DateTimeKind.Utc), windowTitle: "*Sin título - Bloc de notas");

        var svc = new NotepadService(_desktopDir, _docsDir, _draftDir, launchGuiProcess: true, processController: fakeRunner);

        // 1. WritePreview launches draft Notepad (assigned PID 2001)
        var (previewOk, _) = svc.WritePreview("Borrador remoto");
        Assert.True(previewOk);
        Assert.True(fakeRunner.IsAlive(2001));

        // 2. DiscardNote must close ONLY draft PID 2001 and leave user PIDs 1001 & 1002 untouched
        var (discardOk, _) = svc.DiscardNote();
        Assert.True(discardOk);
        Assert.False(fakeRunner.IsAlive(2001));
        Assert.True(fakeRunner.IsAlive(1001));
        Assert.True(fakeRunner.IsAlive(1002));

        // 3. Even if PID was reused by a new user Notepad after draft exited, DiscardNote must NOT kill the reused PID
        fakeRunner.WritePreviewNextPid = 3001;
        fakeRunner.NextStartUtc = new DateTime(2026, 12, 15, 11, 0, 0, DateTimeKind.Utc);
        svc.WritePreview("Segundo borrador");
        // Simulate draft 3001 closed by user and OS recycled PID 3001 for an unrelated user Notepad later
        fakeRunner.ReplaceProcessAtSamePid(
            pid: 3001,
            newStartUtc: new DateTime(2026, 12, 15, 11, 30, 0, DateTimeKind.Utc),
            newWindowTitle: "*contraseñas_locales.txt - Bloc de notas");

        svc.DiscardNote();
        Assert.True(fakeRunner.IsAlive(3001));
        Assert.True(fakeRunner.IsAlive(1001));
        Assert.True(fakeRunner.IsAlive(1002));

        // 4. An orphaned draft window from a previous agent session is still cleaned up safely without touching user windows
        fakeRunner.SeedRunningNotepad(pid: 4001, startUtc: new DateTime(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc), windowTitle: "*borrador_bloc_de_notas.txt - Bloc de notas");
        svc.DiscardNote();
        Assert.False(fakeRunner.IsAlive(4001));
        Assert.True(fakeRunner.IsAlive(3001));
        Assert.True(fakeRunner.IsAlive(1001));
        Assert.True(fakeRunner.IsAlive(1002));
    }

    private sealed class FakeNotepadProcessController : INotepadProcessController
    {
        private readonly Dictionary<int, (DateTime StartUtc, string Title)> _running = new();
        public int WritePreviewNextPid { get; set; } = 2001;
        public DateTime NextStartUtc { get; set; } = new(2026, 12, 15, 10, 30, 0, DateTimeKind.Utc);

        public void SeedRunningNotepad(int pid, DateTime startUtc, string windowTitle) =>
            _running[pid] = (startUtc, windowTitle);

        public void ReplaceProcessAtSamePid(int pid, DateTime newStartUtc, string newWindowTitle) =>
            _running[pid] = (newStartUtc, newWindowTitle);

        public bool IsAlive(int pid) => _running.ContainsKey(pid);

        public (int Pid, DateTime? StartTimeUtc)? StartNotepad(string filePath)
        {
            var pid = WritePreviewNextPid++;
            var start = NextStartUtc;
            _running[pid] = (start, $"{Path.GetFileName(filePath)} - Bloc de notas");
            return (pid, start);
        }

        public IReadOnlyList<NotepadProcessSnapshot> ListNotepadProcesses() =>
            _running.Select(kv => new NotepadProcessSnapshot(kv.Key, kv.Value.StartUtc, kv.Value.Title)).ToList();

        public bool TryTerminateNotepad(int pid) => _running.Remove(pid);
    }
}
