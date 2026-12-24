using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using PCRemote.Agent.Models;
using PCRemote.Agent.Services;

namespace PCRemote.Agent.Endpoints;

public static class AgentEndpoints
{
    public record AppActionRequest(string Id);
    public record SaveSelectedAppsRequest(List<string> SelectedIds);
    public record AddCustomAppRequest(string Name, string ExePath);
    public record AddCustomFolderRequest(string? FolderPath);
    public record BrowserNavigateRequest(string? BrowserId, string Query, bool? Incognito = false);
    public record BrowserActionRequest(string? BrowserId, string Action);
    public record NotepadSaveRequest(string? FileName, string? Content, string? Location, bool? OpenInNotepad);
    public record NotepadPreviewRequest(string? Content);
    public record SteamLaunchRequest(string AccountName);
    public record OpenFolderRequest(string? Root, string? Path);
    public record ChunkUploadInitRequest(string? Root, string? Path, string? FileName, long TotalSize);
    public record ChunkUploadSessionRequest(string? UploadId);

    public static void MapAgentEndpoints(this WebApplication app)
    {
        app.MapGet("/", () => Results.Ok(new ApiResponse(true, "PC Remote Hub Agent activo")));

        app.MapMethods("/health", ["GET", "HEAD", "POST"], (AgentConfigService cfg, TlsCertificateService tls) =>
            Results.Ok(new
            {
                success = true,
                message = "Conectado",
                hostname = Environment.MachineName,
                port = cfg.GetPort(),
                tls = true,
                fingerprint = tls.FingerprintSha256,
                steamInstalled = SteamService.GetSteamDir() != null,
                proofKey = cfg.GetPairingProofKey()
            }));

        app.MapGet("/api/discover", (HttpContext ctx, AgentConfigService cfg, TlsCertificateService tls) =>
        {
            var nonce = ctx.Request.Query["nonce"].FirstOrDefault();
            if (!string.IsNullOrEmpty(nonce) && !AgentConfigService.IsValidChallengeNonce(nonce))
            {
                return Results.BadRequest(new ApiResponse(false, "Nonce de verificación inválido"));
            }

            var proof = !string.IsNullOrEmpty(nonce) ? cfg.ComputeDiscoveryProof(nonce) : null;
            return Results.Ok(new
            {
                product = "PCRemoteHub",
                version = UpdateService.CurrentVersion,
                hostname = Environment.MachineName,
                ip = AgentConfigService.GetPrimaryLanIp(),
                port = cfg.GetPort(),
                tls = true,
                fingerprint = tls.FingerprintSha256,
                proof
            });
        });

        app.MapPost("/api/pair/verify", (AgentConfigService cfg, TlsCertificateService tls) =>
            Results.Ok(new
            {
                success = true,
                message = $"Vinculado con {Environment.MachineName}",
                hostname = Environment.MachineName,
                tls = true,
                fingerprint = tls.FingerprintSha256,
                proofKey = cfg.GetPairingProofKey()
            }));

        // Power endpoints
        app.MapPost("/api/shutdown", (ProcessControlService svc) =>
        {
            svc.Shutdown();
            return Results.Ok(new ApiResponse(true, "Apagando el equipo"));
        });

        app.MapPost("/api/restart", (ProcessControlService svc) =>
        {
            svc.Restart();
            return Results.Ok(new ApiResponse(true, "Reiniciando el equipo"));
        });

        app.MapPost("/api/lock", (ProcessControlService svc) =>
        {
            svc.LockWorkstation();
            return Results.Ok(new ApiResponse(true, "Equipo bloqueado"));
        });

        app.MapPost("/api/suspend", (ProcessControlService svc) =>
        {
            svc.Suspend();
            return Results.Ok(new ApiResponse(true, "Suspendiendo el equipo"));
        });

        // Dynamic Apps, Running Status & Cached Icon endpoints
        app.MapGet("/api/apps/selected", (InstalledAppsService appsSvc, ProcessControlService procSvc) =>
        {
            var apps = procSvc.AttachRunningState(appsSvc.GetSelectedAppsList());
            return Results.Ok(new { success = true, apps });
        });

        app.MapGet("/api/apps/running", (ProcessControlService procSvc) =>
        {
            var runningIds = procSvc.GetRunningAppIds();
            return Results.Ok(new { success = true, runningIds });
        });

        app.MapGet("/api/apps/catalog", (HttpContext ctx, InstalledAppsService appsSvc, ProcessControlService procSvc) =>
        {
            var refresh = ctx.Request.Query.ContainsKey("refresh");
            var apps = procSvc.AttachRunningState(appsSvc.GetFullCatalog(forceRefresh: refresh));
            return Results.Ok(new { success = true, apps });
        });

        app.MapGet("/api/apps/icon/{id}", (string id, HttpContext ctx, InstalledAppsService appsSvc) =>
        {
            var png = appsSvc.GetIconPngById(id);
            if (png is null || png.Length == 0)
            {
                return Results.NotFound();
            }
            ctx.Response.Headers.CacheControl = "private, max-age=86400";
            return Results.File(png, "image/png");
        });

        app.MapPost("/api/apps/custom", (AddCustomAppRequest req, InstalledAppsService appsSvc, ProcessControlService procSvc) =>
        {
            if (string.IsNullOrWhiteSpace(req.ExePath))
                return Results.BadRequest(new ApiResponse(false, "Ingresa la ruta del archivo .exe"));

            var (ok, msg, added) = appsSvc.AddCustomExe(req.Name ?? "", req.ExePath);
            if (!ok || added is null)
                return Results.BadRequest(new ApiResponse(false, msg));

            var enriched = procSvc.AttachRunningState([added])[0];
            return Results.Ok(new { success = true, message = msg, app = enriched });
        });

        app.MapPost("/api/apps/custom-folder", (AddCustomFolderRequest req, InstalledAppsService appsSvc, ProcessControlService procSvc) =>
        {
            if (string.IsNullOrWhiteSpace(req.FolderPath))
                return Results.BadRequest(new ApiResponse(false, "Ingresa la ruta de la carpeta"));

            var (ok, msg, catalog) = appsSvc.AddCustomFolderAndScan(req.FolderPath);
            if (!ok)
                return Results.BadRequest(new ApiResponse(false, msg));

            var enriched = procSvc.AttachRunningState(catalog);
            return Results.Ok(new { success = true, message = msg, apps = enriched });
        });

        app.MapPost("/api/apps/selected", (
            SaveSelectedAppsRequest req,
            InstalledAppsService appsSvc,
            ProcessControlService procSvc,
            AgentConfigService cfg) =>
        {
            var wanted = (req.SelectedIds ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var catalog = appsSvc.GetFullCatalog(forceRefresh: false);
            var toSave = catalog
                .Where(c => wanted.Contains(c.Id))
                .Select(c => new SavedAppEntry(c.Id, c.Name, c.LaunchTarget, c.ExePath, c.Arguments, c.Kind))
                .ToList();

            cfg.SaveSelectedApps(toSave);
            var updated = procSvc.AttachRunningState(appsSvc.GetSelectedAppsList());
            return Results.Ok(new { success = true, message = "Lista de aplicaciones actualizada", apps = updated });
        });

        app.MapPost("/api/apps/open", (AppActionRequest req, ProcessControlService svc) =>
        {
            if (string.IsNullOrWhiteSpace(req.Id))
                return Results.BadRequest(new ApiResponse(false, "Aplicación requerida"));

            var (ok, msg) = svc.OpenApp(req.Id);
            return ok
                ? Results.Ok(new ApiResponse(true, msg))
                : Results.NotFound(new ApiResponse(false, msg));
        });

        app.MapPost("/api/apps/close", (AppActionRequest req, ProcessControlService svc) =>
        {
            if (string.IsNullOrWhiteSpace(req.Id))
                return Results.BadRequest(new ApiResponse(false, "Aplicación requerida"));

            var (ok, msg) = svc.CloseApp(req.Id);
            return ok
                ? Results.Ok(new ApiResponse(true, msg))
                : Results.NotFound(new ApiResponse(false, msg));
        });

        // Universal Browser endpoints
        app.MapPost("/api/browser/navigate", (BrowserNavigateRequest req, UniversalBrowserService browserSvc) =>
        {
            if (string.IsNullOrWhiteSpace(req.Query))
                return Results.BadRequest(new ApiResponse(false, "Ingresa una URL o búsqueda"));

            var (ok, msg) = browserSvc.Navigate(req.BrowserId, req.Query, req.Incognito ?? false);
            return ok
                ? Results.Ok(new ApiResponse(true, msg))
                : Results.BadRequest(new ApiResponse(false, msg));
        });

        app.MapPost("/api/browser/action", (BrowserActionRequest req, UniversalBrowserService browserSvc) =>
        {
            if (string.IsNullOrWhiteSpace(req.Action))
                return Results.BadRequest(new ApiResponse(false, "Acción requerida"));

            var (ok, msg) = browserSvc.SendAction(req.BrowserId, req.Action);
            return ok
                ? Results.Ok(new ApiResponse(true, msg))
                : Results.BadRequest(new ApiResponse(false, msg));
        });

        // Notepad remote editor endpoints
        app.MapPost("/api/notepad/save", (NotepadSaveRequest req, NotepadService notepadSvc) =>
        {
            if (string.IsNullOrWhiteSpace(req.Content))
                return Results.BadRequest(new ApiResponse(false, "Escribe contenido antes de guardar"));

            var (ok, msg, savedPath) = notepadSvc.SaveNote(
                req.FileName,
                req.Content,
                req.Location,
                req.OpenInNotepad ?? true);

            return ok
                ? Results.Ok(new { success = true, message = msg, savedPath })
                : Results.BadRequest(new ApiResponse(false, msg));
        });

        app.MapPost("/api/notepad/preview", (NotepadPreviewRequest req, NotepadService notepadSvc) =>
        {
            if (string.IsNullOrWhiteSpace(req.Content))
                return Results.BadRequest(new ApiResponse(false, "Escribe contenido para mostrar en el PC"));

            var (ok, msg) = notepadSvc.WritePreview(req.Content);
            return ok
                ? Results.Ok(new ApiResponse(true, msg))
                : Results.BadRequest(new ApiResponse(false, msg));
        });

        app.MapPost("/api/notepad/discard", (NotepadService notepadSvc) =>
        {
            var (ok, msg) = notepadSvc.DiscardNote();
            return ok
                ? Results.Ok(new ApiResponse(true, msg))
                : Results.BadRequest(new ApiResponse(false, msg));
        });

        // Dynamic Steam endpoints
        app.MapGet("/api/steam/accounts", (SteamService steamSvc) =>
        {
            var accounts = steamSvc.GetAccounts();
            return Results.Ok(new { success = true, accounts });
        });

        app.MapPost("/api/steam/launch", (SteamLaunchRequest req, SteamService steamSvc) =>
        {
            if (string.IsNullOrWhiteSpace(req.AccountName))
                return Results.BadRequest(new ApiResponse(false, "Cuenta requerida"));

            var (ok, msg) = steamSvc.LaunchWithAccount(req.AccountName);
            return ok
                ? Results.Ok(new ApiResponse(true, msg))
                : Results.BadRequest(new ApiResponse(false, msg));
        });

        // Live Interactive Desktop endpoints
        app.MapGet("/api/desktop/monitors", (RemoteDesktopService desktopSvc) =>
        {
            var monitors = desktopSvc.GetMonitors();
            return Results.Ok(new { success = true, monitors });
        });

        app.MapPost("/api/desktop/input", (DesktopInputCommand cmd, RemoteDesktopService desktopSvc) =>
        {
            var (ok, msg) = desktopSvc.ExecuteInput(cmd);
            return ok
                ? Results.Ok(new ApiResponse(true, msg))
                : Results.BadRequest(new ApiResponse(false, msg));
        });

        app.Map("/api/desktop/ws", async (
            HttpContext ctx,
            RemoteDesktopService desktopSvc,
            Microsoft.Extensions.Hosting.IHostApplicationLifetime lifetime) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            int monitor = int.TryParse(ctx.Request.Query["monitor"], out var m) ? m : 0;
            int quality = int.TryParse(ctx.Request.Query["quality"], out var q) ? q : 60;
            int maxWidth = int.TryParse(ctx.Request.Query["maxWidth"], out var w) ? w : 1280;
            int fps = int.TryParse(ctx.Request.Query["fps"], out var f) ? f : 15;

            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await desktopSvc.HandleWebSocketSessionAsync(ws, monitor, quality, maxWidth, fps, lifetime.ApplicationStopping);
        });

        // Bidirectional File Transfer endpoints (Phone <-> PC)
        app.MapGet("/api/files/list", (HttpContext ctx, FileTransferService fileSvc) =>
        {
            var root = ctx.Request.Query["root"].FirstOrDefault() ?? "downloads";
            var path = ctx.Request.Query["path"].FirstOrDefault() ?? "";
            var result = fileSvc.ListDirectory(root, path);
            return result.Success
                ? Results.Ok(result)
                : Results.BadRequest(new ApiResponse(false, result.Message));
        });

        app.MapPost("/api/files/upload", async (HttpContext ctx, FileTransferService fileSvc, CancellationToken ct) =>
        {
            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new ApiResponse(false, "Se esperaba un archivo (multipart/form-data)"));

            var form = await ctx.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file is null || file.Length == 0)
                return Results.BadRequest(new ApiResponse(false, "Selecciona un archivo válido para enviar"));

            var root = form["root"].FirstOrDefault() ?? "received";
            var subPath = form["path"].FirstOrDefault() ?? "";

            await using var stream = file.OpenReadStream();
            var result = await fileSvc.SaveUploadedFileAsync(root, subPath, file.FileName, stream, file.Length, ct);
            Program.TrimMemory();
            return result.Success
                ? Results.Ok(result)
                : Results.BadRequest(new ApiResponse(false, result.Message));
        }).DisableAntiforgery();

        app.MapPost("/api/files/upload/init", (ChunkUploadInitRequest req, FileTransferService fileSvc) =>
        {
            var result = fileSvc.StartChunkedUpload(req.Root, req.Path, req.FileName, req.TotalSize);
            return result.Success
                ? Results.Ok(result)
                : Results.BadRequest(new ApiResponse(false, result.Message));
        });

        app.MapPost("/api/files/upload/chunk", async (HttpContext ctx, FileTransferService fileSvc, CancellationToken ct) =>
        {
            var uploadId = ctx.Request.Query["uploadId"].FirstOrDefault();
            if (!long.TryParse(ctx.Request.Query["offset"].FirstOrDefault(), out var offset) || offset < 0)
            {
                return Results.BadRequest(new ApiResponse(false, "Desplazamiento de fragmento inválido."));
            }

            var result = await fileSvc.AppendUploadChunkAsync(uploadId, offset, ctx.Request.Body, ct);
            return result.Success
                ? Results.Ok(result)
                : Results.BadRequest(new ApiResponse(false, result.Message));
        });

        app.MapPost("/api/files/upload/complete", (ChunkUploadSessionRequest req, FileTransferService fileSvc) =>
        {
            var result = fileSvc.CompleteChunkedUpload(req.UploadId);
            Program.TrimMemory();
            return result.Success
                ? Results.Ok(result)
                : Results.BadRequest(new ApiResponse(false, result.Message));
        });

        app.MapPost("/api/files/upload/cancel", (ChunkUploadSessionRequest req, FileTransferService fileSvc) =>
        {
            var cancelled = fileSvc.CancelChunkedUpload(req.UploadId);
            return Results.Ok(new ApiResponse(cancelled, cancelled ? "Transferencia cancelada" : "Sesión no activa"));
        });

        app.MapGet("/api/files/download", (HttpContext ctx, FileTransferService fileSvc) =>
        {
            var root = ctx.Request.Query["root"].FirstOrDefault() ?? "downloads";
            var path = ctx.Request.Query["path"].FirstOrDefault() ?? "";
            var (found, fullPath, fileName, contentType) = fileSvc.TryGetDownloadFile(root, path);
            if (!found || fullPath is null || fileName is null)
            {
                return Results.NotFound(new ApiResponse(false, "Archivo no encontrado"));
            }

            ctx.Response.Headers.CacheControl = "no-store";
            return Results.File(fullPath, contentType, fileDownloadName: fileName, enableRangeProcessing: true);
        });

        app.MapPost("/api/files/open-folder", (OpenFolderRequest req, FileTransferService fileSvc) =>
        {
            var (ok, msg) = fileSvc.OpenFolderInExplorer(req.Root, req.Path);
            return ok
                ? Results.Ok(new ApiResponse(true, msg))
                : Results.BadRequest(new ApiResponse(false, msg));
        });
    }
}
