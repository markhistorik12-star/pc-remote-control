using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PCRemote.Agent.Endpoints;
using PCRemote.Agent.Middleware;
using PCRemote.Agent.Services;
using PCRemote.Agent.Tray;

namespace PCRemote.Agent;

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
            k.Limits.MaxRequestBodySize = FileTransferService.MaxUploadBytes + (4 * 1024 * 1024);
        });
        builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o =>
        {
            o.MultipartBodyLengthLimit = FileTransferService.MaxUploadBytes + (4 * 1024 * 1024);
        });

        builder.Services.AddSingleton(configService);
        builder.Services.AddSingleton(appsService);
        builder.Services.AddSingleton(processService);
        builder.Services.AddSingleton(browserService);
        builder.Services.AddSingleton(notepadService);
        builder.Services.AddSingleton(steamService);
        builder.Services.AddSingleton(desktopService);
        builder.Services.AddSingleton(fileTransferService);

        builder.Services.AddCors(options =>
        {
            options.AddDefaultPolicy(policy =>
                policy
                    .SetIsOriginAllowed(IsTrustedClientOrigin)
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
        webApp.Urls.Add($"http://0.0.0.0:{configService.GetPort()}");

        using var cts = new CancellationTokenSource();

        // Start Kestrel HTTP server in background
        var serverTask = webApp.StartAsync(cts.Token);

        // Background memory optimizer (runs 1.5s after start and every 3 minutes)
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

        if (headless)
        {
            serverTask.GetAwaiter().GetResult();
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
            showEvent,
            cts.Token,
            showQrOnStart,
            () =>
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            });

        System.Windows.Forms.Application.Run(trayContext);

        try
        {
            webApp.StopAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        }
        catch
        {
            // Ignore shutdown timeout
        }
    }

    public static bool IsTrustedClientOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin)) return false;
        if (origin.Equals("capacitor://localhost", StringComparison.OrdinalIgnoreCase) ||
            origin.Equals("ionic://localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                   uri.Host.Equals("127.0.0.1", StringComparison.Ordinal);
        }

        return false;
    }
}
