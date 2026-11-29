using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using PCRemote.Agent.Models;

namespace PCRemote.Agent.Services;

public sealed record RunningAppsSnapshot(
    IReadOnlySet<string> ProcessNames,
    IReadOnlySet<string> VisibleWindowProcessNames,
    IReadOnlyList<string> VisibleWindowTitles,
    IReadOnlySet<string> RunningSteamAppIds,
    bool HasExplorerFolderWindow
);

public class ProcessControlService
{
    private readonly InstalledAppsService _appsService;

    private static readonly HashSet<string> ForceKillProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam", "spotify", "discord", "cmd", "powershell", "pwsh", "riotclientservices", "battle.net"
    };

    private static readonly HashSet<string> ProtectedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "idle", "smss", "csrss", "wininit", "services", "lsass", "svchost",
        "winlogon", "dwm", "fontdrvhost", "sihost", "taskhostw", "spoolsv",
        "pcremote.agent", "pccontrol.api"
    };

    private static readonly HashSet<string> BrowserProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "brave", "firefox", "opera", "vivaldi"
    };

    // Processes that Windows PLM may keep resident/suspended in RAM while closed
    private static readonly HashSet<string> PlmCloakableProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "calculatorapp", "systemsettings", "winstore.app", "photos", "microsoft.photos",
        "video.ui", "time", "hxoutlook", "applicationframehost"
    };

    #region Win32 Window & DWM Inspection

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    private const int DWMWA_CLOAKED = 14;

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

    #endregion

    public ProcessControlService(InstalledAppsService appsService)
    {
        _appsService = appsService;
    }

    public void Shutdown()
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "shutdown.exe",
            Arguments = "/s /f /t 0",
            UseShellExecute = false,
            CreateNoWindow = true
        });
    }

    public void Restart()
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "shutdown.exe",
            Arguments = "/r /f /t 0",
            UseShellExecute = false,
            CreateNoWindow = true
        });
    }

    public void LockWorkstation()
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "rundll32.exe",
            Arguments = "user32.dll,LockWorkStation",
            UseShellExecute = false,
            CreateNoWindow = true
        });
    }

    public void Suspend()
    {
        _ = Task.Delay(300).ContinueWith(_ => SetSuspendState(false, false, false));
    }

    public static RunningAppsSnapshot CaptureRunningSnapshot()
    {
        var procNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pidToName = new Dictionary<uint, string>();

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id == Environment.ProcessId) continue;
                var name = proc.ProcessName;
                if (!string.IsNullOrWhiteSpace(name) && !ProtectedProcessNames.Contains(name))
                {
                    procNames.Add(name);
                    pidToName[(uint)proc.Id] = name;
                }
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }

        var visibleWindowProcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visibleTitles = new List<string>();
        bool hasExplorerWindow = false;

        try
        {
            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd)) return true;
                if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                {
                    return true;
                }

                var classSb = new StringBuilder(64);
                if (GetClassName(hWnd, classSb, classSb.Capacity) > 0)
                {
                    var cls = classSb.ToString();
                    if (cls.Equals("CabinetWClass", StringComparison.OrdinalIgnoreCase) ||
                        cls.Equals("ExploreWClass", StringComparison.OrdinalIgnoreCase))
                    {
                        hasExplorerWindow = true;
                    }
                }

                GetWindowThreadProcessId(hWnd, out uint pid);
                if (pidToName.TryGetValue(pid, out var pName))
                {
                    visibleWindowProcs.Add(pName);
                }

                var titleSb = new StringBuilder(256);
                if (GetWindowText(hWnd, titleSb, titleSb.Capacity) > 0)
                {
                    var title = titleSb.ToString().Trim();
                    if (title.Length >= 2 && !title.Equals("Program Manager", StringComparison.OrdinalIgnoreCase))
                    {
                        visibleTitles.Add(title);
                    }
                }

                return true;
            }, IntPtr.Zero);
        }
        catch { }

        var runningSteamIds = ReadRunningSteamAppIds();

        return new RunningAppsSnapshot(
            procNames,
            visibleWindowProcs,
            visibleTitles,
            runningSteamIds,
            hasExplorerWindow);
    }

    private static HashSet<string> ReadRunningSteamAppIds()
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var steamKey = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam", false);
            if (steamKey != null)
            {
                if (steamKey.GetValue("RunningAppID") is int activeId && activeId > 0 && activeId != 228980)
                {
                    ids.Add(activeId.ToString());
                }

                using var appsKey = steamKey.OpenSubKey("Apps", false);
                if (appsKey != null)
                {
                    foreach (var subName in appsKey.GetSubKeyNames())
                    {
                        if (subName == "228980") continue;
                        using var appKey = appsKey.OpenSubKey(subName, false);
                        if (appKey?.GetValue("Running") is int runningFlag && runningFlag == 1)
                        {
                            ids.Add(subName);
                        }
                    }
                }
            }
        }
        catch { }

        return ids;
    }

    public IReadOnlyList<AppCatalogItem> AttachRunningState(IReadOnlyList<AppCatalogItem> items)
    {
        if (items.Count == 0) return items;
        var snapshot = CaptureRunningSnapshot();
        return items
            .Select(item =>
            {
                var entry = new SavedAppEntry(item.Id, item.Name, item.LaunchTarget, item.ExePath, item.Arguments, item.Kind);
                return item with { IsRunning = IsAppRunning(entry, snapshot) };
            })
            .ToList();
    }

    public IReadOnlyList<string> GetRunningAppIds()
    {
        var known = _appsService.GetAllKnownEntriesSnapshot();
        if (known.Count == 0) return [];
        var snapshot = CaptureRunningSnapshot();
        return known
            .Where(app => IsAppRunning(app, snapshot))
            .Select(app => app.Id)
            .ToList();
    }

    public static bool IsAppRunning(SavedAppEntry app, RunningAppsSnapshot snapshot)
    {
        // 1. Steam game launched via steam://rungameid/<appid>
        if (app.LaunchTarget.StartsWith("steam://rungameid/", StringComparison.OrdinalIgnoreCase))
        {
            var steamId = app.LaunchTarget["steam://rungameid/".Length..].Trim();
            if (snapshot.RunningSteamAppIds.Contains(steamId))
                return true;
        }

        var candidateNames = ResolveCandidateProcessNames(app);

        // 2. Special case: File Explorer ("Explorador de archivos") -> only open when an actual folder window is open
        if (candidateNames.Contains("explorer"))
        {
            return snapshot.HasExplorerFolderWindow;
        }

        // 3. Match against running process names
        bool isInteractiveSession = snapshot.VisibleWindowProcessNames.Count > 0 || snapshot.VisibleWindowTitles.Count > 0;
        foreach (var candidate in candidateNames)
        {
            if (!snapshot.ProcessNames.Contains(candidate)) continue;

            // Edge Startup Boost can keep headless msedge.exe in RAM while closed
            if (isInteractiveSession && candidate.Equals("msedge", StringComparison.OrdinalIgnoreCase))
            {
                if (snapshot.VisibleWindowProcessNames.Contains("msedge")) return true;
                continue;
            }

            // Windows PLM keeps suspended UWP apps (CalculatorApp, SystemSettings, Photos, etc.) in RAM while cloaked
            if (isInteractiveSession && PlmCloakableProcessNames.Contains(candidate))
            {
                if (snapshot.VisibleWindowProcessNames.Contains(candidate)) return true;
                break;
            }

            return true;
        }

        // 4. Fallback for UWP / Store / URI-launched apps without ExePath: match visible uncloaked window titles
        var searchTitle = app.Name.Trim();
        if (string.IsNullOrWhiteSpace(app.ExePath) && searchTitle.Length >= 3)
        {
            var compactSearch = searchTitle.Replace(" ", "");
            if (compactSearch.Length >= 4 && snapshot.ProcessNames.Contains(compactSearch))
            {
                if (!PlmCloakableProcessNames.Contains(compactSearch) ||
                    snapshot.VisibleWindowProcessNames.Contains(compactSearch))
                {
                    return true;
                }
            }

            if (searchTitle.Length >= 4)
            {
                foreach (var winTitle in snapshot.VisibleWindowTitles)
                {
                    if (winTitle.Equals(searchTitle, StringComparison.OrdinalIgnoreCase) ||
                        winTitle.EndsWith($" - {searchTitle}", StringComparison.OrdinalIgnoreCase) ||
                        winTitle.StartsWith($"{searchTitle} - ", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    public static HashSet<string> ResolveCandidateProcessNames(SavedAppEntry app)
    {
        var candidateNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var exeFileName = Path.GetFileName(app.ExePath ?? "");
        var args = app.Arguments ?? "";

        if (!string.IsNullOrWhiteSpace(app.ExePath))
        {
            // Electron Squirrel wrapper: Update.exe --processStart Discord.exe
            if (exeFileName.Equals("Update.exe", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(args))
            {
                var procArg = args.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .LastOrDefault(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
                if (procArg != null) candidateNames.Add(Path.GetFileNameWithoutExtension(procArg));
            }
            // Riot Client product-dispatched games: map to their actual game process instead of shared RiotClientServices
            else if (exeFileName.Equals("RiotClientServices.exe", StringComparison.OrdinalIgnoreCase) &&
                     args.Contains("--launch-product=", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Contains("valorant", StringComparison.OrdinalIgnoreCase))
                {
                    candidateNames.Add("VALORANT");
                    candidateNames.Add("VALORANT-Win64-Shipping");
                }
                else if (args.Contains("league_of_legends", StringComparison.OrdinalIgnoreCase))
                {
                    candidateNames.Add("LeagueClient");
                    candidateNames.Add("LeagueClientUx");
                    candidateNames.Add("League of Legends");
                }
                else if (args.Contains("teamfighttactics", StringComparison.OrdinalIgnoreCase))
                {
                    candidateNames.Add("TFTClient");
                    candidateNames.Add("League of Legends");
                }
            }
            else if (exeFileName.Equals("Overwatch Launcher.exe", StringComparison.OrdinalIgnoreCase))
            {
                candidateNames.Add("Overwatch");
            }
            else if (exeFileName.Equals("ProcessLassoLauncher.exe", StringComparison.OrdinalIgnoreCase))
            {
                candidateNames.Add("ProcessLasso");
                candidateNames.Add("ProcessLassoLauncher");
            }
            else
            {
                candidateNames.Add(Path.GetFileNameWithoutExtension(app.ExePath));
            }
        }

        var lowerTitle = app.Name.Trim().ToLowerInvariant();
        switch (lowerTitle)
        {
            case "calculadora" or "calculator":
                candidateNames.Add("CalculatorApp");
                candidateNames.Add("Calculator");
                break;
            case "bloc de notas" or "notepad":
                candidateNames.Add("Notepad");
                break;
            case "paint":
                candidateNames.Add("mspaint");
                break;
            case "terminal" or "windows terminal":
                candidateNames.Add("WindowsTerminal");
                break;
            case "configuración" or "settings":
                candidateNames.Add("SystemSettings");
                break;
            case "microsoft store":
                candidateNames.Add("WinStore.App");
                break;
            case "spotify":
                candidateNames.Add("Spotify");
                break;
            case "steam":
                candidateNames.Add("steam");
                break;
            case "brave":
                candidateNames.Add("brave");
                break;
            case "google chrome" or "chrome":
                candidateNames.Add("chrome");
                break;
            case "microsoft edge" or "edge":
                candidateNames.Add("msedge");
                break;
            case "mozilla firefox" or "firefox":
                candidateNames.Add("firefox");
                break;
            case "discord":
                candidateNames.Add("Discord");
                break;
            case "explorador de archivos" or "file explorer":
                candidateNames.Add("explorer");
                break;
            case "fortnite":
                candidateNames.Add("FortniteClient-Win64-Shipping");
                candidateNames.Add("FortniteLauncher");
                break;
            case "cliente de riot" or "riot client":
                candidateNames.Add("RiotClientUx");
                candidateNames.Add("Riot Client");
                candidateNames.Add("RiotClientServices");
                break;
            case "eartrumpet":
                candidateNames.Add("EarTrumpet");
                break;
            case "predatorsense":
                candidateNames.Add("PredatorSense");
                break;
            case "chatgpt":
                candidateNames.Add("ChatGPT");
                break;
            case "wallpaper engine":
                candidateNames.Add("wallpaper32");
                candidateNames.Add("wallpaper64");
                break;
        }

        candidateNames.RemoveWhere(ProtectedProcessNames.Contains);
        return candidateNames;
    }

    public (bool Success, string Message) OpenApp(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return (false, "Aplicación requerida");
        }

        var app = _appsService.FindAppById(id.Trim());
        if (app is null)
        {
            return (false, "Aplicación no registrada en el catálogo del equipo");
        }

        var displayName = app.Name;

        try
        {
            if (app.Kind == "steam")
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "steam://open/main",
                    UseShellExecute = true
                });
                return (true, $"Abriendo {displayName}");
            }

            if (!string.IsNullOrWhiteSpace(app.ExePath) &&
                app.ExePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(app.ExePath))
            {
                var workingDir = Path.GetDirectoryName(app.ExePath) ?? "";
                Process.Start(new ProcessStartInfo
                {
                    FileName = app.ExePath,
                    Arguments = app.Arguments ?? "",
                    WorkingDirectory = Directory.Exists(workingDir) ? workingDir : "",
                    UseShellExecute = true
                });
                return (true, $"Abriendo {displayName}");
            }

            if (app.LaunchTarget.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
            {
                var safeTarget = app.LaunchTarget.Replace("\"", "");
                var psi = new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    UseShellExecute = false
                };
                psi.ArgumentList.Add(safeTarget);
                Process.Start(psi);
                return (true, $"Abriendo {displayName}");
            }

            if (IsSafeAllowedLaunchUri(app.LaunchTarget))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = app.LaunchTarget,
                    UseShellExecute = true
                });
                return (true, $"Abriendo {displayName}");
            }

            return (false, $"El destino de inicio para '{displayName}' no es válido");
        }
        catch (Exception ex)
        {
            return (false, $"No se pudo abrir '{displayName}': {ex.Message}");
        }
    }

    public static bool IsSafeAllowedLaunchUri(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return false;
        if (target.Contains('"') || target.Contains('\r') || target.Contains('\n')) return false;

        if (target.StartsWith("steam://rungameid/", StringComparison.OrdinalIgnoreCase))
        {
            var gameId = target["steam://rungameid/".Length..].Trim();
            return gameId.Length > 0 && gameId.All(char.IsDigit);
        }

        string[] safeSchemes =
        [
            "googleplaygames://",
            "com.epicgames.launcher://",
            "curseforge://",
            "uplay://",
            "origin2://",
            "battlenet://"
        ];

        if (safeSchemes.Any(s => target.StartsWith(s, StringComparison.OrdinalIgnoreCase)))
        {
            return Uri.TryCreate(target, UriKind.Absolute, out _);
        }

        return File.Exists(target) &&
               (target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase));
    }

    public (bool Success, string Message) CloseApp(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return (false, "Aplicación requerida");
        }

        var app = _appsService.FindAppById(id.Trim());
        if (app is null)
        {
            return (false, "Aplicación no registrada en el catálogo del equipo");
        }

        var displayName = app.Name;
        var candidateNames = ResolveCandidateProcessNames(app);

        if (candidateNames.Contains("explorer") || candidateNames.Contains("control"))
        {
            var closedExplorer = CloseExplorerWindows();
            return closedExplorer
                ? (true, $"Ventanas de {displayName} cerradas")
                : (false, $"No hay ventanas abiertas de {displayName}");
        }

        var matched = candidateNames
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .SelectMany(Process.GetProcessesByName)
            .Where(p =>
            {
                if (p.Id == Environment.ProcessId || ProtectedProcessNames.Contains(p.ProcessName))
                {
                    p.Dispose();
                    return false;
                }
                return true;
            })
            .ToList();

        var searchTitle = app.Name.Trim();
        if (matched.Count == 0 && searchTitle.Length >= 3)
        {
            var isClosingBrowser = app.Kind == "browser";
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    if (proc.Id == Environment.ProcessId ||
                        proc.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
                        ProtectedProcessNames.Contains(proc.ProcessName) ||
                        (!isClosingBrowser && BrowserProcessNames.Contains(proc.ProcessName)))
                    {
                        proc.Dispose();
                        continue;
                    }

                    bool nameMatch = proc.ProcessName.Equals(searchTitle.Replace(" ", ""), StringComparison.OrdinalIgnoreCase);
                    bool titleMatch = searchTitle.Length >= 4 &&
                                      !string.IsNullOrWhiteSpace(proc.MainWindowTitle) &&
                                      proc.MainWindowTitle.Contains(searchTitle, StringComparison.OrdinalIgnoreCase);

                    if (nameMatch || titleMatch)
                    {
                        matched.Add(proc);
                        continue;
                    }
                }
                catch { }
                proc.Dispose();
            }
        }

        if (matched.Count == 0)
        {
            return (false, $"{displayName} no está abierto");
        }

        var forceKill = candidateNames.Any(ForceKillProcessNames.Contains);
        var anyClosed = false;

        if (!forceKill)
        {
            foreach (var proc in matched)
            {
                try
                {
                    if (proc.MainWindowHandle != IntPtr.Zero && proc.CloseMainWindow())
                    {
                        anyClosed = true;
                    }
                }
                catch { }
            }
        }

        if (!anyClosed)
        {
            foreach (var proc in matched)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        anyClosed = true;
                    }
                }
                catch { }
            }
        }

        foreach (var proc in matched) proc.Dispose();

        return anyClosed
            ? (true, $"{displayName} cerrado")
            : (false, $"No se pudo cerrar {displayName}");
    }

    private static bool CloseExplorerWindows()
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -Command \"$w = (New-Object -ComObject Shell.Application).Windows(); $c = $w.Count; foreach ($win in @($w)) { $win.Quit() }; if ($c -gt 0) { exit 0 } else { exit 1 }\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            proc?.WaitForExit(5000);
            return proc?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
