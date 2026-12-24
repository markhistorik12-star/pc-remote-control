using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using PCRemote.Agent.Middleware;
using PCRemote.Agent.Services;
using Xunit;

namespace PCRemote.Agent.Tests;

public sealed class FileTransferTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _receivedDir;
    private readonly string _downloadsDir;
    private readonly FileTransferService _service;

    public FileTransferTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "PCRemoteHubFileTests_" + Guid.NewGuid().ToString("N"));
        _receivedDir = Path.Combine(_tempDir, "received");
        _downloadsDir = Path.Combine(_tempDir, "downloads");
        Directory.CreateDirectory(_receivedDir);
        Directory.CreateDirectory(_downloadsDir);

        _service = new FileTransferService(new Dictionary<string, string>
        {
            ["received"] = _receivedDir,
            ["downloads"] = _downloadsDir
        });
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

    [Theory]
    [InlineData("downloads", "../secret.txt")]
    [InlineData("downloads", "sub/../../outside.txt")]
    [InlineData("downloads", @"C:\Windows\System32\cmd.exe")]
    [InlineData("downloads", @"\\server\share\file.txt")]
    [InlineData("downloads", "/etc/passwd")]
    [InlineData("downloads", "bad\0name.txt")]
    [InlineData("unknown_root", "file.txt")]
    public void ResolveSafePath_BlocksTraversalAndInvalidRoots(string root, string relativePath)
    {
        var resolved = _service.ResolveSafePath(root, relativePath, out _);
        Assert.Null(resolved);
    }

    [Fact]
    public async Task SaveUploadedFileAsync_SavesSanitizesDeduplicatesAndEnforcesLimit()
    {
        var payload = Encoding.UTF8.GetBytes("hola desde el celular");
        await using var s1 = new MemoryStream(payload);
        var r1 = await _service.SaveUploadedFileAsync("received", "", "../evil:report?.txt", s1, payload.Length, CancellationToken.None);

        Assert.True(r1.Success);
        Assert.Equal("evil_report_.txt", r1.FileName);
        Assert.Equal(payload.Length, r1.Size);
        Assert.True(File.Exists(Path.Combine(_receivedDir, "evil_report_.txt")));

        // Duplicate filename must get a unique suffix instead of overwriting
        await using var s2 = new MemoryStream(payload);
        var r2 = await _service.SaveUploadedFileAsync("received", "", "../evil:report?.txt", s2, payload.Length, CancellationToken.None);
        Assert.True(r2.Success);
        Assert.Equal("evil_report_ (1).txt", r2.FileName);

        // Windows reserved filename must be sanitized
        await using var s3 = new MemoryStream(payload);
        var r3 = await _service.SaveUploadedFileAsync("received", "", "CON.txt", s3, payload.Length, CancellationToken.None);
        Assert.True(r3.Success);
        Assert.NotEqual("CON.txt", r3.FileName, StringComparer.OrdinalIgnoreCase);

        // Confirm MaxUploadBytes is 1 GB (1024 MB) and oversized contentLength is rejected immediately
        Assert.Equal(1024L * 1024 * 1024, FileTransferService.MaxUploadBytes);
        await using var s4 = new MemoryStream(payload);
        var oversized = await _service.SaveUploadedFileAsync(
            "received", "", "huge.bin", s4, FileTransferService.MaxUploadBytes + 1, CancellationToken.None);
        Assert.False(oversized.Success);
    }

    [Fact]
    public async Task ChunkedUploadSession_StreamsMultipleChunksAtomically_DeduplicatesAndRejectsOver1Gb()
    {
        // Reject > 1 GB at init before creating any .part file
        var tooBigInit = _service.StartChunkedUpload("received", "", "pelicula_4k.mp4", FileTransferService.MaxUploadBytes + 1);
        Assert.False(tooBigInit.Success);
        Assert.Null(tooBigInit.UploadId);

        var chunk1 = Encoding.UTF8.GetBytes("Primera parte del archivo grande - ");
        var chunk2 = Encoding.UTF8.GetBytes("Segunda parte del archivo grande - ");
        var chunk3 = Encoding.UTF8.GetBytes("Final del archivo 1GB test.");
        var totalLen = chunk1.Length + chunk2.Length + chunk3.Length;

        var init = _service.StartChunkedUpload("received", "", "video_grande.mp4", totalLen);
        Assert.True(init.Success);
        Assert.False(string.IsNullOrWhiteSpace(init.UploadId));

        await using (var ms1 = new MemoryStream(chunk1))
        {
            var r1 = await _service.AppendUploadChunkAsync(init.UploadId, 0, ms1, CancellationToken.None);
            Assert.True(r1.Success);
        }

        // Out-of-order offset must be rejected without corrupting stream
        await using (var badMs = new MemoryStream(chunk2))
        {
            var badOffset = await _service.AppendUploadChunkAsync(init.UploadId, 999, badMs, CancellationToken.None);
            Assert.False(badOffset.Success);
        }

        await using (var ms2 = new MemoryStream(chunk2))
        {
            var r2 = await _service.AppendUploadChunkAsync(init.UploadId, chunk1.Length, ms2, CancellationToken.None);
            Assert.True(r2.Success);
        }

        await using (var ms3 = new MemoryStream(chunk3))
        {
            var r3 = await _service.AppendUploadChunkAsync(init.UploadId, chunk1.Length + chunk2.Length, ms3, CancellationToken.None);
            Assert.True(r3.Success);
        }

        var done = _service.CompleteChunkedUpload(init.UploadId);
        Assert.True(done.Success);
        Assert.Equal("video_grande.mp4", done.FileName);
        Assert.Equal(totalLen, done.Size);

        var savedFullPath = Path.Combine(_receivedDir, "video_grande.mp4");
        Assert.True(File.Exists(savedFullPath));
        Assert.Equal(
            "Primera parte del archivo grande - Segunda parte del archivo grande - Final del archivo 1GB test.",
            File.ReadAllText(savedFullPath));
        // No leftover .part files
        Assert.Empty(Directory.GetFiles(_receivedDir, "*.part"));
    }

    [Fact]
    public void ListDirectory_And_TryGetDownloadFile_WorkSafely()
    {
        var subDir = Path.Combine(_downloadsDir, "Fotos");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(Path.Combine(_downloadsDir, "nota.txt"), "contenido");
        File.WriteAllText(Path.Combine(_downloadsDir, "desktop.ini"), "[.ShellClassInfo]");
        File.WriteAllText(Path.Combine(subDir, "vacaciones.jpg"), "fakeimg");

        var list = _service.ListDirectory("downloads", "");
        Assert.True(list.Success);
        Assert.Equal(2, list.Entries.Count); // Fotos + nota.txt (desktop.ini filtered out)
        Assert.True(list.Entries[0].IsDirectory);
        Assert.Equal("Fotos", list.Entries[0].Name);
        Assert.False(list.Entries[1].IsDirectory);
        Assert.Equal("nota.txt", list.Entries[1].Name);

        var (found, fullPath, fileName, contentType) = _service.TryGetDownloadFile("downloads", "Fotos/vacaciones.jpg");
        Assert.True(found);
        Assert.Equal("vacaciones.jpg", fileName);
        Assert.Equal("image/jpeg", contentType);
        Assert.True(File.Exists(fullPath));

        // Path traversal on download must fail
        var (badFound, _, _, _) = _service.TryGetDownloadFile("downloads", "../received/evil.txt");
        Assert.False(badFound);
    }

    [Fact]
    public async Task TokenAuthMiddleware_AllowsQueryTokenOnlyOnDownload_NotUpload()
    {
        var cfgDir = Path.Combine(_tempDir, "cfg");
        Directory.CreateDirectory(cfgDir);
        var cfg = new AgentConfigService(cfgDir);
        var validToken = cfg.GetToken();

        var middleware = new TokenAuthMiddleware(_ => Task.CompletedTask, cfg);

        // GET /api/files/download?token=VALID should pass
        var dlCtx = new DefaultHttpContext();
        dlCtx.Request.Method = "GET";
        dlCtx.Request.Path = "/api/files/download";
        dlCtx.Request.QueryString = new QueryString($"?token={validToken}&root=downloads&path=nota.txt");
        dlCtx.Connection.RemoteIpAddress = IPAddress.Parse("192.168.0.71");
        await middleware.InvokeAsync(dlCtx);
        Assert.Equal(200, dlCtx.Response.StatusCode);

        // POST /api/files/upload?token=VALID without Bearer header must be rejected (401)
        var ulCtx = new DefaultHttpContext();
        ulCtx.Request.Method = "POST";
        ulCtx.Request.Path = "/api/files/upload";
        ulCtx.Request.QueryString = new QueryString($"?token={validToken}");
        ulCtx.Connection.RemoteIpAddress = IPAddress.Parse("192.168.0.72");
        await middleware.InvokeAsync(ulCtx);
        Assert.Equal(StatusCodes.Status401Unauthorized, ulCtx.Response.StatusCode);
    }
}
