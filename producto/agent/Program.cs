using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PCRemote.Agent.Endpoints;
using PCRemote.Agent.Middleware;
using PCRemote.Agent.Services;
using PCRemote.Agent.Tray;

namespace PCRemote.Agent;

public sealed record ServerStartupResult(
    bool IsListening,
    int Port,
    bool IsPortInUse,
    string? UserMessage
);

public static class Program
{
    private const string MutexName = @"Local\PCRemoteHub_SingleInstance_Mutex";
    private const string ShowEventName = @"Local\PCRemoteHub_ShowPairing_Event";

    [DllImport("psapi.dll")]
    private static extern int EmptyWorkingSet(IntPtr hwProc);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr proc, IntPtr min, IntPtr max);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    public static void TrimMemory()
    {
        try
        {
            GC.Collect(2, GCCollectionMode.Aggressive, true, true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Aggressive, true, true);
            var handle = Process.GetCurrentProcess().Handle;
            SetProcessWorkingSetSize(handle, new IntPtr(-1), new IntPtr(-1));
            EmptyWorkingSet(handle);
        }
        catch
        {
            // Ignore
        }
    }

    [STAThread]
    public static void Main(string[] args)
    {
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        using var mutex = new Mutex(true, MutexName, out var createdNew);

        if (!createdNew)
        {
            // Another instance is already running: signal it to open the QR pairing window and exit
            showEvent.Set();
            return;
        }

        var headless = args.Any(a => a.Equals("--headless", StringComparison.OrdinalIgnoreCase));
        var firstRunFlagPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PCRemoteHub", "qr_shown.flag");
        var isFirstGuiRun = !headless && !File.Exists(firstRunFlagPath);
        if (isFirstGuiRun)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(firstRunFlagPath)!);
            File.WriteAllText(firstRunFlagPath, "1");
        }
        var showQrOnStart = isFirstGuiRun || args.Any(a => a.Equals("--show-qr", StringComparison.OrdinalIgnoreCase));

        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }

        var configService = new AgentConfigService();
        using var tlsService = new TlsCertificateService();
        var appsService = new InstalledAppsService(configService);
        var processService = new ProcessControlService(appsService);
        var browserService = new UniversalBrowserService(appsService);
        var notepadService = new NotepadService();
        var steamService = new SteamService();
        var desktopService = new RemoteDesktopService();
        var fileTransferService = new FileTransferService();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Logging.ClearProviders();

        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Limits.MaxRequestBodySize = FileTransferService.MaxUploadBytes + (16L * 1024 * 1024);
            k.ListenAnyIP(configService.GetPort(), listenOptions =>
            {
                listenOptions.UseHttps(tlsService.Certificate, httpsOptions =>
                {
                    httpsOptions.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                });
            });
        });
        builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o =>
        {
            o.MultipartBodyLengthLimit = FileTransferService.MaxUploadBytes + (16L * 1024 * 1024);
        });

        builder.Services.AddSingleton(configService);
        builder.Services.AddSingleton(tlsService);
        builder.Services.AddSingleton(appsService);
        builder.Services.AddSingleton(processService);
        builder.Services.AddSingleton(browserService);
        builder.Services.AddSingleton(notepadService);
        builder.Services.AddSingleton(steamService);
        builder.Services.AddSingleton(desktopService);
        builder.Services.AddSingleton(fileTransferService);

#if DEBUG
        const bool allowDevOrigins = true;
#else
        const bool allowDevOrigins = false;
#endif
        builder.Services.AddCors(options =>
        {
            options.AddDefaultPolicy(policy =>
                policy
                    .SetIsOriginAllowed(origin => IsTrustedClientOrigin(origin, allowDevOrigins))
                    .AllowAnyMethod()
                    .AllowAnyHeader());
        });

        var webApp = builder.Build();
        webApp.UseCors();
        webApp.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(20)
        });
        webApp.UseMiddleware<TokenAuthMiddleware>();
        webApp.MapAgentEndpoints();

        using var cts = new CancellationTokenSource();

        // Start Kestrel HTTPS/WSS server and verify socket bind before reporting online status
        var port = configService.GetPort();
        var startupResult = TryStartServerAsync(ct => webApp.StartAsync(ct), port, cts.Token)
            .GetAwaiter()
            .GetResult();

        // Background memory optimizer (runs 1.5s after start and every 3 minutes)
        if (startupResult.IsListening)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(1500, cts.Token);
                    appsService.TrimIconCache();
                    TrimMemory();
                    using var timer = new PeriodicTimer(TimeSpan.FromMinutes(3));
                    while (await timer.WaitForNextTickAsync(cts.Token))
                    {
                        appsService.TrimIconCache();
                        TrimMemory();
                    }
                }
                catch (OperationCanceledException)
                {
                }
            });
        }

        if (headless)
        {
            if (!startupResult.IsListening)
            {
                Console.Error.WriteLine(startupResult.UserMessage);
                Environment.ExitCode = 1;
                return;
            }
            webApp.WaitForShutdownAsync(cts.Token).GetAwaiter().GetResult();
            return;
        }

        System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
        System.Windows.Forms.Application.EnableVisualStyles();
        System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);
        System.Windows.Forms.Application.SetUnhandledExceptionMode(System.Windows.Forms.UnhandledExceptionMode.CatchException);
        System.Windows.Forms.Application.ThreadException += (_, _) => { /* Prevent raw WinForms crash dialogs on teardown */ };

        using var trayContext = new TrayApplicationContext(
            configService,
            tlsService.FingerprintSha256,
            showEvent,
            cts.Token,
            showOnStartup: showQrOnStart || !startupResult.IsListening,
            onShutdownRequested: () =>
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            },
            isServerOnline: startupResult.IsListening,
            serverErrorMessage: startupResult.UserMessage);

        System.Windows.Forms.Application.Run(trayContext);

        if (startupResult.IsListening)
        {
            try
            {
                webApp.StopAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            }
            catch
            {
                // Ignore shutdown timeout
            }
        }
    }

    public static bool IsTrustedClientOrigin(string? origin, bool allowDevOrigins = false)
    {
        if (string.IsNullOrWhiteSpace(origin)) return false;
        var trimmed = origin.Trim();

        // Production: strictly allow only Capacitor WebView HTTPS / native schemes (no arbitrary localhost ports)
        if (trimmed.Equals("https://localhost", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("capacitor://localhost", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("ionic://localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Local Vite dev server is permitted strictly in DEBUG builds
        if (allowDevOrigins &&
            (trimmed.Equals("http://localhost:5173", StringComparison.OrdinalIgnoreCase) ||
             trimmed.Equals("http://127.0.0.1:5173", StringComparison.Ordinal)))
        {
            return true;
        }

        return false;
    }

    public static async Task<ServerStartupResult> TryStartServerAsync(
        Func<CancellationToken, Task> startAction,
        int port,
        CancellationToken ct)
    {
        if (port > 0 && !IsIpv4PortExclusivelyAvailable(port))
        {
            return new ServerStartupResult(
                IsListening: false,
                Port: port,
                IsPortInUse: true,
                UserMessage: $"El puerto TCP {port} ya está ocupado por otra aplicación. Cierra ese programa y reinicia PC Remote Hub.");
        }

        try
        {
            await startAction(ct).ConfigureAwait(false);
            return new ServerStartupResult(true, port, false, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new ServerStartupResult(false, port, false, "Inicio del servidor cancelado.");
        }
        catch (Exception ex)
        {
            var isPortConflict = IsAddressInUseException(ex);
            var msg = isPortConflict
                ? $"El puerto TCP {port} ya está ocupado por otra aplicación. Cierra ese programa y reinicia PC Remote Hub."
                : $"No se pudo iniciar el servidor local en el puerto {port}: {UnwrapExceptionMessage(ex)}";
            return new ServerStartupResult(false, port, isPortConflict, msg);
        }
    }

    private static bool IsIpv4PortExclusivelyAvailable(int port)
    {
        try
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                ExclusiveAddressUse = true
            };
            probe.Bind(new IPEndPoint(IPAddress.Any, port));
            return true;
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            return false;
        }
    }

    private static bool IsAddressInUseException(Exception ex)
    {
        var pending = new Stack<Exception>();
        pending.Push(ex);

        while (pending.Count > 0)
        {
            var cur = pending.Pop();
            if (cur is AddressInUseException ||
                cur is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } ||
                cur.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase) ||
                cur.Message.Contains("solo se permite un uso", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (cur is AggregateException agg)
            {
                foreach (var inner in agg.InnerExceptions)
                {
                    pending.Push(inner);
                }
            }
            else if (cur.InnerException != null)
            {
                pending.Push(cur.InnerException);
            }
        }

        return false;
    }

    private static string UnwrapExceptionMessage(Exception ex)
    {
        var cur = ex;
        while (cur is AggregateException { InnerException: not null } && cur.InnerException != null)
        {
            cur = cur.InnerException;
        }
        return cur.Message;
    }
}
