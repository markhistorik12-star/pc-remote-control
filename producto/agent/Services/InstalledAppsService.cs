using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using PCRemote.Agent.Models;

namespace PCRemote.Agent.Services;

public class InstalledAppsService
{
    private readonly AgentConfigService _config;
    private readonly ConcurrentDictionary<string, byte[]?> _iconPngCache = new(StringComparer.OrdinalIgnoreCase);
    private List<RawDiscoveredApp>? _lastScanCache;
    private DateTime _lastScanTime = DateTime.MinValue;
    private readonly object _scanLock = new();

    private static readonly HashSet<string> BrowserNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "brave", "brave browser", "google chrome", "chrome", "chromium", "microsoft edge", "edge",
        "mozilla firefox", "firefox", "opera", "opera gx", "vivaldi", "arc", "zen", "zen browser",
        "waterfox", "librewolf", "floorp", "thorium"
    };

    private static readonly HashSet<string> BrowserExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "brave.exe", "chrome.exe", "chromium.exe", "msedge.exe", "firefox.exe",
        "opera.exe", "opera_gx.exe", "vivaldi.exe", "arc.exe", "zen.exe",
        "waterfox.exe", "librewolf.exe", "floorp.exe", "thorium.exe"
    };

    private static readonly HashSet<string> GameLaunchers = new(StringComparer.OrdinalIgnoreCase)
    {
        "battle.net", "cliente de riot", "riot client", "epic games launcher", "ea", "ea app",
        "ubisoft connect", "gog galaxy", "xbox", "compañero de la consola xbox", "playnite",
        "prism launcher", "prismlauncher", "curseforge", "thunderstore mod manager", "rpcs3",
        "pcsx2", "dolphin", "ryujinx", "yuzu", "citra", "duckstation", "retroarch", "cemu", "ppsspp"
    };

    private static readonly HashSet<string> PortableGameRootNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "jueguitos", "juegos", "games", "pc games", "mis juegos",
        "ports", "pc ports", "decomp", "emuladores", "emulators", "xboxgames"
    };

    private static readonly HashSet<string> PortableAppRootNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "portable", "portables", "softwares", "software", "programas", "apps"
    };

    private static readonly HashSet<string> PublisherContainerNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "riot games", "epic games", "electronic arts", "ubisoft", "blizzard", "rockstar games", "capcom", "bandai namco"
    };

    private static readonly HashSet<string> IgnoredScanSubdirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "resources", "redist", "_redist", "vc_redist", "vcredist", "directx", "prereq",
        "install", "installer", "installers", "setup", "tbo", "sdk", "samples", "crashreport", "errorreporting",
        "easyanticheat", "battleye", "jre", "jre-legacy", "jre_21", "java", "jdk", "plugins", "thirdparty",
        "sentry", "cache", "logs", "temp", "tmp", "downloads", "instances", "saves", "userdata", "locales",
        "swiftshader", "ranked_details", "bt4rankeddetails", "history", "build", "bundle", "ocscanner",
        "blizzardbrowser", "$recycle.bin", "system volume information"
    };

    private static readonly HashSet<string> CliAndRuntimeExeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd.exe", "powershell.exe", "pwsh.exe", "conhost.exe", "java.exe", "javaw.exe", "javaws.exe",
        "keytool.exe", "jabswitch.exe", "jfr.exe", "jrunscript.exe", "jwebserver.exe", "rmiregistry.exe",
        "kinit.exe", "klist.exe", "ktab.exe", "pack200.exe", "unpack200.exe", "orbd.exe", "rmid.exe",
        "policytool.exe", "servertool.exe", "tnameserv.exe", "jjs.exe", "java-rmi.exe",
        "jaccessinspector.exe", "jaccesswalker.exe", "node.exe", "npm.exe", "python.exe", "pythonw.exe",
        "git.exe", "gh.exe", "adb.exe", "fastboot.exe", "ffmpeg.exe", "ffprobe.exe", "7z.exe", "7za.exe",
        "unrar.exe", "esbuild.exe", "elevate.exe", "appproxy.exe",
        "tftclient.exe", "riotclientservices.exe", "fortnitelauncher.exe"
    };

    private static readonly string[] HelperExeSubstrings =
    [
        "uninstall", "unins000", "desinstalar", "setup", "installer", "installhelper", "install-",
        "updater", "update", "postupdate", "quickupgrade", "patcher", "crash", "error", "report",
        "helper", "redist", "vcredist", "vc_redist", "dxsetup", "easyanticheat", "_eac", "battleye",
        "bootstrapper", "filelink", "telemetry", "test_", "testlasso", "srvstub", "governor",
        "plactivate", "uxrender", "clientux", "blizzardbrowser", "gpu_stressor", "ocscanner",
        "cpueater", "irqcontrol", "latencytest", "logviewer", "threadracer", "tweakscheduler",
        "vistammsc", "bitsumsessionagent", "sample"
    ];

    private static readonly string[] AllowedLauncherUriPrefixes =
    [
        "steam://rungameid/",
        "com.epicgames.launcher://",
        "curseforge://",
        "googleplaygames://",
        "uplay://",
        "origin2://",
        "battlenet://"
    ];

    private static readonly string[] ExcludedNameSubstrings =
    [
        "uninstall", "desinstalar", "quitar ", "setup", "instalador", "updater",
        "readme", "leeme", "léeme", "help", "ayuda", "manual", "documentation", "documentación",
        "changelog", "release notes", "license", "licencia", "legal information", "acer documents",
        "acerca de ", "about ", "añadir texto:", "application verifier", "kits de desarrollo",
        "software development kit", "developer command", "developer powershell", "x64 native tools",
        "x86 native tools", "anaconda prompt", "anaconda powershell", "git bash", "git cmd", "git gui",
        "liberador de espacio", "administración de equipos", "administración de discos",
        "visor de eventos", "monitor de recursos", "monitor de rendimiento", "información del sistema",
        "configuración del sistema", "editor del registro", "símbolo del sistema", "windows powershell (x86)",
        "iscsi", "odbc", "servicios de componentes", "directiva de seguridad", "desfragmentar",
        "diagnóstico de memoria", "recuperación", "asistencia rápida", "acceso por voz", "lupa",
        "narrador", "teclado en pantalla", "click to do", "pc remote hub", "desinstalar pc remote"
    ];

    private static readonly string[] ExcludedAppIdSubstrings =
    [
        "http://", "https://", ".chm", ".pdf", ".txt", ".html", ".htm", ".msc", ".cpl",
        "cleanmgr.exe", "voiceaccess.exe", "appverif.exe", "msiexec.exe", "rundll32.exe",
        "regedit.exe", "iscsicpl.exe", "odbcad32.exe", "psr.exe", "charmap.exe", "magnify.exe",
        "narrator.exe", "osk.exe", "mdsched.exe", "dfrgui.exe", "msinfo32.exe", "msconfig.exe",
        "perfmon.exe", "resmon.exe", "eventvwr.exe", "compmgmt", "control.exe",
        "autogenerated.", "clicktodoapp", "pcremote"
    ];

    #region Shell COM Interop (FOLDERID_AppsFolder)

    private static readonly Guid FOLDERID_AppsFolder = new("1e87508d-89c2-42f0-8a7e-645a0f50ca58");
    private static readonly Guid BHID_EnumItems = new("94f60519-2850-4924-aa5a-d15e84868039");
    private static readonly Guid IID_IShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
    private static readonly Guid IID_IEnumShellItems = new("70629033-e363-4a28-a567-0db78006e6d7");

    private const uint SIGDN_NORMALDISPLAY = 0x00000000;
    private const uint SIGDN_PARENTRELATIVEPARSING = 0x80018001;

    [DllImport("shell32.dll", PreserveSig = true)]
    private static extern int SHGetKnownFolderItem(
        [In] ref Guid rfid,
        uint dwFlags,
        IntPtr hToken,
        [In] ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? ppv);

    [DllImport("shell32.dll", PreserveSig = true)]
    private static extern int SHGetKnownFolderPath(
        [In] ref Guid rfid,
        uint dwFlags,
        IntPtr hToken,
        out IntPtr ppszPath);

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig]
        int BindToHandler(IntPtr pbc, [In] ref Guid bhid, [In] ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IEnumShellItems? ppv);
        void GetParent(out IShellItem ppsi);
        [PreserveSig]
        int GetDisplayName(uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string? ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport]
    [Guid("70629033-e363-4a28-a567-0db78006e6d7")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumShellItems
    {
        [PreserveSig]
        int Next(uint celt, [MarshalAs(UnmanagedType.Interface)] out IShellItem? rgelt, out uint pceltFetched);
        void Skip(uint celt);
        void Reset();
        void Clone(out IEnumShellItems ppenum);
    }

    #endregion

    public InstalledAppsService(AgentConfigService config)
    {
        _config = config;
        EnsureDefaultAppsInitialized();
    }

    public void TrimIconCache()
    {
        var keepIds = _config.GetSelectedApps().Select(a => a.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in _iconPngCache.Keys)
        {
            if (!keepIds.Contains(key))
            {
                _iconPngCache.TryRemove(key, out _);
            }
        }

        lock (_scanLock)
        {
            if (_lastScanCache != null && (DateTime.UtcNow - _lastScanTime).TotalSeconds >= 60)
            {
                _lastScanCache = null;
            }
        }
    }

    private void EnsureDefaultAppsInitialized()
    {
        if (_config.HasInitializedApps()) return;

        var discovered = GetDiscoveredApps(forceRefresh: true);
        var defaults = new List<SavedAppEntry>();

        foreach (var app in discovered)
        {
            var lowerName = app.Name.ToLowerInvariant();
            if (app.Kind is "browser" or "steam" or "notepad" ||
                lowerName is "spotify" or "discord" or "chatgpt" or "calculadora" or "bloc de notas" or "explorador de archivos" or "paint")
            {
                defaults.Add(ToSavedEntry(app));
            }
        }

        _config.SaveSelectedApps(defaults.Take(10));
    }

    public IReadOnlyList<AppCatalogItem> GetSelectedAppsList()
    {
        var saved = _config.GetSelectedApps();
        return saved
            .Select(s =>
            {
                var kind = s.Kind == "standard" ? ClassifyKind(s.Name, s.LaunchTarget, s.ExePath) : s.Kind;
                return new AppCatalogItem(s.Id, s.Name, s.LaunchTarget, s.ExePath, s.Arguments, kind, true);
            })
            .ToList();
    }

    public IReadOnlyList<AppCatalogItem> GetFullCatalog(bool forceRefresh = false)
    {
        var saved = _config.GetSelectedApps();
        var selectedIds = saved.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var savedByName = new Dictionary<string, SavedAppEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in saved)
        {
            savedByName.TryAdd(s.Name.Trim(), s);
        }

        var discovered = GetDiscoveredApps(forceRefresh);

        var map = new Dictionary<string, SavedAppEntry>(StringComparer.OrdinalIgnoreCase);
        var discoveredSteamIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in discovered)
        {
            if (d.LaunchTarget.StartsWith("steam://rungameid/", StringComparison.OrdinalIgnoreCase))
            {
                discoveredSteamIds.Add(d.LaunchTarget["steam://rungameid/".Length..].Trim());
            }

            if (!selectedIds.Contains(d.Id) && savedByName.TryGetValue(d.Name.Trim(), out var existingSaved))
            {
                map[existingSaved.Id] = new SavedAppEntry(
                    existingSaved.Id,
                    existingSaved.Name,
                    !string.IsNullOrWhiteSpace(existingSaved.LaunchTarget) ? existingSaved.LaunchTarget : d.LaunchTarget,
                    !string.IsNullOrWhiteSpace(d.ExePath) ? d.ExePath : existingSaved.ExePath,
                    !string.IsNullOrWhiteSpace(d.Arguments) ? d.Arguments : existingSaved.Arguments,
                    d.Kind != "standard" ? d.Kind : existingSaved.Kind);
                continue;
            }

            map[d.Id] = ToSavedEntry(d);
        }
        foreach (var custom in _config.GetCustomApps())
        {
            if (IsEntryStillInstalled(custom, discoveredSteamIds))
                map[custom.Id] = custom;
        }
        foreach (var s in saved)
        {
            if (!map.ContainsKey(s.Id) && IsEntryStillInstalled(s, discoveredSteamIds))
                map[s.Id] = s;
        }

        return map.Values
            .Select(e => new AppCatalogItem(
                e.Id,
                e.Name,
                e.LaunchTarget,
                e.ExePath,
                e.Arguments,
                e.Kind,
                selectedIds.Contains(e.Id)))
            .OrderByDescending(a => a.Selected)
            .ThenBy(a => a.Kind switch { "browser" => 0, "notepad" => 1, "steam" => 2, "port" => 3, "game" => 4, _ => 5 })
            .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static bool IsSafeLocalWindowsPath(string? candidatePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath)) return false;
        var clean = candidatePath.Trim().Trim('"');
        if (clean.Contains('\0') || clean.Contains('\r') || clean.Contains('\n')) return false;

        // Block UNC / SMB paths (\\server\share, //server/share, \\?\UNC\...) to prevent outbound NetNTLMv2 leaks
        if (clean.StartsWith(@"\\", StringComparison.Ordinal) ||
            clean.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        // Must start with a local drive letter like C:\ or G:/
        if (clean.Length < 3 || !char.IsAsciiLetter(clean[0]) || clean[1] != ':' || (clean[2] != '\\' && clean[2] != '/'))
        {
            return false;
        }

        return true;
    }

    public (bool Success, string Message, AppCatalogItem? Added) AddCustomExe(string name, string exePath)
    {
        var cleanPath = exePath.Trim().Trim('"');
        if (!IsSafeLocalWindowsPath(cleanPath) ||
            !cleanPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(cleanPath))
        {
            return (false, "Ingresa una ruta local válida a un archivo .exe en este PC.", null);
        }

        var cleanName = string.IsNullOrWhiteSpace(name)
            ? GetFriendlyExeDisplayName(cleanPath, Path.GetDirectoryName(cleanPath) ?? "")
            : name.Trim();

        var id = ComputeId(cleanPath);
        var kind = ClassifyKind(cleanName, cleanPath, cleanPath, isFromPortFolder: true);
        var entry = new SavedAppEntry(id, cleanName, cleanPath, cleanPath, "", kind);
        _config.AddCustomApp(entry);

        return (true, $"{cleanName} agregada a tus aplicaciones",
            new AppCatalogItem(id, cleanName, cleanPath, cleanPath, "", kind, true));
    }

    public (bool Success, string Message, IReadOnlyList<AppCatalogItem> Catalog) AddCustomFolderAndScan(string folderPath)
    {
        var cleanFolder = folderPath.Trim().Trim('"');
        if (!IsSafeLocalWindowsPath(cleanFolder))
        {
            return (false, "Ingresa una carpeta local válida del disco (ej: D:\\Juegos).", []);
        }

        string fullDir;
        try { fullDir = Path.GetFullPath(cleanFolder); }
        catch { return (false, "Ruta de carpeta no válida.", []); }

        var rootDir = Path.GetPathRoot(fullDir) ?? "";
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (fullDir.Equals(rootDir, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(winDir) && fullDir.StartsWith(winDir, StringComparison.OrdinalIgnoreCase)))
        {
            return (false, "Por seguridad no se permite escanear la raíz del disco ni la carpeta Windows.", []);
        }

        if (!Directory.Exists(fullDir))
        {
            return (false, "No se encontró esa carpeta en el PC.", []);
        }

        _config.AddCustomScanFolder(fullDir);
        var updatedCatalog = GetFullCatalog(forceRefresh: true);
        return (true, $"Carpeta escaneada: {Path.GetFileName(fullDir.TrimEnd('\\', '/'))}", updatedCatalog);
    }

    public SavedAppEntry? FindAppById(string id)
    {
        var selected = _config.GetSelectedApps()
            .FirstOrDefault(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (selected != null) return selected;

        var custom = _config.GetCustomApps()
            .FirstOrDefault(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (custom != null) return custom;

        var disc = GetDiscoveredApps(forceRefresh: false)
            .FirstOrDefault(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        return disc != null ? ToSavedEntry(disc) : null;
    }

    public IReadOnlyList<SavedAppEntry> GetAllKnownEntriesSnapshot()
    {
        var dict = new Dictionary<string, SavedAppEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in _config.GetSelectedApps())
        {
            dict[s.Id] = s;
        }
        foreach (var c in _config.GetCustomApps())
        {
            dict.TryAdd(c.Id, c);
        }

        List<RawDiscoveredApp>? cached;
        lock (_scanLock)
        {
            cached = _lastScanCache;
        }
        if (cached != null)
        {
            foreach (var d in cached)
            {
                dict.TryAdd(d.Id, ToSavedEntry(d));
            }
        }
        return dict.Values.ToList();
    }

    public byte[]? GetIconPngById(string id)
    {
        if (_iconPngCache.TryGetValue(id, out var cached))
        {
            return cached;
        }

        byte[]? png = null;
        var disc = GetDiscoveredApps(forceRefresh: false)
            .FirstOrDefault(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

        if (disc != null)
        {
            foreach (var source in disc.IconSources)
            {
                png = TryExtractOrReadIcon(source);
                if (png is { Length: > 100 }) break;
            }
        }
        else
        {
            var saved = FindAppById(id);
            if (saved != null)
            {
                if (!string.IsNullOrWhiteSpace(saved.LaunchTarget))
                    png = TryExtractOrReadIcon(saved.LaunchTarget);
                if (png is null && !string.IsNullOrWhiteSpace(saved.ExePath))
                    png = TryExtractOrReadIcon(saved.ExePath);
            }
        }

        _iconPngCache[id] = png;
        return png;
    }

    private static byte[]? TryExtractOrReadIcon(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;

        if ((source.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
             source.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) &&
            File.Exists(source))
        {
            try
            {
                using var img = System.Drawing.Image.FromFile(source);
                using var bmp = new System.Drawing.Bitmap(64, 64, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawImage(img, 0, 0, 64, 64);
                }
                using var ms = new MemoryStream();
                bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                return ms.ToArray();
            }
            catch { }
        }

        if (source.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) && File.Exists(source))
        {
            try
            {
                using var ico = new System.Drawing.Icon(source, 64, 64);
                using var bmp = new System.Drawing.Bitmap(64, 64, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    g.Clear(System.Drawing.Color.Transparent);
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawIcon(ico, new System.Drawing.Rectangle(0, 0, 64, 64));
                }
                using var ms = new MemoryStream();
                bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                return ms.ToArray();
            }
            catch { }
        }

        return ShellIconExtractor.ExtractPngBytes(source, 64);
    }

    private record RawDiscoveredApp(
        string Id,
        string Name,
        string LaunchTarget,
        string ExePath,
        string Arguments,
        string Kind,
        List<string> IconSources
    );

    private static SavedAppEntry ToSavedEntry(RawDiscoveredApp d) =>
        new(d.Id, d.Name, d.LaunchTarget, d.ExePath, d.Arguments, d.Kind);

    private List<RawDiscoveredApp> GetDiscoveredApps(bool forceRefresh)
    {
        lock (_scanLock)
        {
            if (!forceRefresh && _lastScanCache != null && (DateTime.UtcNow - _lastScanTime).TotalSeconds < 45)
            {
                return _lastScanCache;
            }

            _lastScanCache = ScanAllSources(_config.GetCustomScanFolders());
            _lastScanTime = DateTime.UtcNow;
            return _lastScanCache;
        }
    }

    private static readonly Regex KnownFolderAppIdRegex = new(
        @"^\{(?<guid>[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12})\}\\(?<rel>.+)$",
        RegexOptions.Compiled);

    public static string? TryResolveAppsFolderFilePath(string? appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return null;
        var trimmed = appId.Trim();

        var m = KnownFolderAppIdRegex.Match(trimmed);
        if (m.Success && Guid.TryParse(m.Groups["guid"].Value, out var folderGuid))
        {
            IntPtr pPath = IntPtr.Zero;
            try
            {
                if (SHGetKnownFolderPath(ref folderGuid, 0, IntPtr.Zero, out pPath) == 0 && pPath != IntPtr.Zero)
                {
                    var baseDir = Marshal.PtrToStringUni(pPath);
                    if (!string.IsNullOrWhiteSpace(baseDir))
                    {
                        return Path.Combine(baseDir, m.Groups["rel"].Value);
                    }
                }
            }
            catch { }
            finally
            {
                if (pPath != IntPtr.Zero) Marshal.FreeCoTaskMem(pPath);
            }
            return null;
        }

        if (Path.IsPathRooted(trimmed) && !trimmed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return trimmed;
        }

        return null;
    }

    public static bool IsSteamManifestInstalled(string acfContent, string steamAppsDir)
    {
        if (string.IsNullOrWhiteSpace(acfContent)) return false;

        var stateMatch = Regex.Match(acfContent, @"""StateFlags""\s+""(\d+)""");
        if (stateMatch.Success && int.TryParse(stateMatch.Groups[1].Value, out var flags))
        {
            if ((flags & 4) == 0) return false;
        }

        var dirMatch = Regex.Match(acfContent, @"""installdir""\s+""([^""]+)""");
        if (dirMatch.Success)
        {
            var installDir = dirMatch.Groups[1].Value.Trim();
            if (string.IsNullOrWhiteSpace(installDir)) return false;
            var fullGameDir = Path.Combine(steamAppsDir, "common", installDir);
            if (!Directory.Exists(fullGameDir)) return false;
            try
            {
                if (!Directory.EnumerateFileSystemEntries(fullGameDir).Any()) return false;
            }
            catch
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsEntryStillInstalled(SavedAppEntry entry, IReadOnlySet<string> installedSteamIds)
    {
        if (!string.IsNullOrWhiteSpace(entry.ExePath) &&
            Path.IsPathRooted(entry.ExePath) &&
            !File.Exists(entry.ExePath))
        {
            return false;
        }

        if (entry.LaunchTarget.StartsWith("steam://rungameid/", StringComparison.OrdinalIgnoreCase))
        {
            var appId = entry.LaunchTarget["steam://rungameid/".Length..].Trim();
            return installedSteamIds.Contains(appId);
        }

        if (AllowedLauncherUriPrefixes.Any(p =>
            !p.Equals("steam://rungameid/", StringComparison.OrdinalIgnoreCase) &&
            entry.LaunchTarget.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (entry.LaunchTarget.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
        {
            var rawId = entry.LaunchTarget["shell:AppsFolder\\".Length..];
            var resolved = TryResolveAppsFolderFilePath(rawId);
            if (resolved != null && !File.Exists(resolved))
            {
                return false;
            }
        }
        else if (!string.IsNullOrWhiteSpace(entry.LaunchTarget) &&
                 Path.IsPathRooted(entry.LaunchTarget) &&
                 !File.Exists(entry.LaunchTarget))
        {
            return false;
        }

        return true;
    }

    private static List<RawDiscoveredApp> ScanAllSources(IReadOnlyList<string> customFolders)
    {
        var (lnkLookup, brokenShortcutNames) = BuildShortcutLookup();
        var installedSteamGames = new List<(string Name, string AppId, List<string> Icons)>();
        var installedSteamIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ScanSteamInstalledGames((gameName, steamAppId, iconList) =>
        {
            installedSteamGames.Add((gameName, steamAppId, iconList));
            installedSteamIds.Add(steamAppId);
        });

        var results = new Dictionary<string, RawDiscoveredApp>(StringComparer.OrdinalIgnoreCase);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenPlainExes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(
            string rawName,
            string launchTarget,
            string exePath,
            string args,
            List<string> iconSources,
            string? forcedKind = null,
            bool isFromPortFolder = false)
        {
            var cleanName = rawName.Replace('\u00A0', ' ').Trim();
            if (cleanName.Length < 2) return;
            if (IsNoiseApp(cleanName, launchTarget, exePath)) return;
            if (seenNames.Contains(cleanName)) return;

            var normalizedExe = NormalizeFilePath(exePath);
            if (!string.IsNullOrEmpty(normalizedExe) && string.IsNullOrWhiteSpace(args) && seenPlainExes.Contains(normalizedExe))
            {
                return;
            }

            var keySource = !string.IsNullOrWhiteSpace(exePath)
                ? (string.IsNullOrWhiteSpace(args) ? exePath : $"{exePath} {args}")
                : launchTarget;
            var id = ComputeId(keySource);
            if (results.ContainsKey(id)) return;

            var kind = forcedKind ?? ClassifyKind(cleanName, launchTarget, exePath, isFromPortFolder);
            results[id] = new RawDiscoveredApp(id, cleanName, launchTarget, exePath, args, kind, iconSources);
            seenNames.Add(cleanName);
            if (!string.IsNullOrEmpty(normalizedExe) && string.IsNullOrWhiteSpace(args))
            {
                seenPlainExes.Add(normalizedExe);
            }
        }

        // 1. Primary source: Windows 11 Start Menu AppsFolder (Win32 + Microsoft Store UWP + Launchers + Games)
        var folderId = FOLDERID_AppsFolder;
        var shellItemGuid = IID_IShellItem;
        if (SHGetKnownFolderItem(ref folderId, 0, IntPtr.Zero, ref shellItemGuid, out var appsFolder) == 0 && appsFolder != null)
        {
            try
            {
                var enumGuid = BHID_EnumItems;
                var ienumGuid = IID_IEnumShellItems;
                if (appsFolder.BindToHandler(IntPtr.Zero, ref enumGuid, ref ienumGuid, out var enumerator) == 0 && enumerator != null)
                {
                    try
                    {
                        while (enumerator.Next(1, out var item, out var fetched) == 0 && fetched == 1 && item != null)
                        {
                            try
                            {
                                item.GetDisplayName(SIGDN_NORMALDISPLAY, out var displayName);
                                item.GetDisplayName(SIGDN_PARENTRELATIVEPARSING, out var appId);

                                if (string.IsNullOrWhiteSpace(displayName) || string.IsNullOrWhiteSpace(appId))
                                    continue;

                                var cleanName = displayName.Replace('\u00A0', ' ').Trim();

                                if (appId.StartsWith("steam://rungameid/", StringComparison.OrdinalIgnoreCase))
                                {
                                    var steamAppId = appId["steam://rungameid/".Length..].Trim();
                                    if (!installedSteamIds.Contains(steamAppId))
                                    {
                                        continue;
                                    }

                                    var steamIcons = new List<string>();
                                    var cacheIcon = GetSteamGameIconCandidate(steamAppId);
                                    if (!string.IsNullOrEmpty(cacheIcon)) steamIcons.Add(cacheIcon);
                                    steamIcons.Add($"shell:AppsFolder\\{appId}");
                                    AddCandidate(cleanName, appId, "", "", steamIcons, "game");
                                    continue;
                                }

                                var resolvedAppFile = TryResolveAppsFolderFilePath(appId);
                                if (resolvedAppFile != null && !File.Exists(resolvedAppFile))
                                {
                                    continue;
                                }

                                var shellLaunch = $"shell:AppsFolder\\{appId}";
                                var exePath = "";
                                var args = "";
                                var iconSources = new List<string>();

                                if (lnkLookup.TryGetValue(cleanName, out var lnkInfo))
                                {
                                    exePath = lnkInfo.ExePath;
                                    args = lnkInfo.Args;
                                    if (!string.IsNullOrWhiteSpace(lnkInfo.IconPath)) iconSources.Add(lnkInfo.IconPath);
                                    iconSources.Add(lnkInfo.LnkPath);
                                    if (!string.IsNullOrWhiteSpace(exePath)) iconSources.Add(exePath);
                                }
                                else if (resolvedAppFile != null && resolvedAppFile.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                                {
                                    exePath = resolvedAppFile;
                                    iconSources.Add(resolvedAppFile);
                                }
                                else if (brokenShortcutNames.Contains(cleanName) && !appId.Contains('!'))
                                {
                                    continue;
                                }

                                iconSources.Add(shellLaunch);
                                AddCandidate(cleanName, shellLaunch, exePath, args, iconSources);
                            }
                            finally
                            {
                                Marshal.ReleaseComObject(item);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(enumerator);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(appsFolder);
            }
        }

        // 2. Standalone Desktop & Start Menu shortcuts (.lnk and game launcher .url shortcuts)
        foreach (var kv in lnkLookup)
        {
            var icons = new List<string>();
            if (!string.IsNullOrWhiteSpace(kv.Value.IconPath)) icons.Add(kv.Value.IconPath);
            icons.Add(kv.Value.LnkPath);
            icons.Add(kv.Value.ExePath);

            var isPortPath = IsInsideGameOrPortPath(kv.Value.ExePath);
            AddCandidate(
                kv.Key,
                kv.Value.ExePath,
                kv.Value.ExePath,
                kv.Value.Args,
                icons,
                forcedKind: null,
                isFromPortFolder: isPortPath);
        }

        ScanDesktopUrlShortcuts((name, url, iconList) =>
        {
            AddCandidate(name, url, "", "", iconList, "game");
        });

        // 3. Installed Steam Games from libraryfolders.vdf / appmanifest_*.acf
        foreach (var (gameName, steamAppId, iconList) in installedSteamGames)
        {
            AddCandidate(gameName, $"steam://rungameid/{steamAppId}", "", "", iconList, "game");
        }

        // 4. PC Ports, Decomp Builds (e.g. Jueguitos\BT4decomp, BT3Rebuild, Play3\rpcs3) & Portable App Folders
        ScanPortableAndPortFolders(customFolders, (portName, exePath, isGamePort, iconList) =>
        {
            AddCandidate(
                portName,
                exePath,
                exePath,
                "",
                iconList,
                forcedKind: isGamePort ? "port" : null,
                isFromPortFolder: isGamePort);
        });

        // 5. Core Windows essentials
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var explorerExe = Path.Combine(winDir, "explorer.exe");
        AddCandidate("Explorador de archivos", explorerExe, explorerExe, "", [explorerExe], "standard");

        return results.Values.ToList();
    }

    private static string NormalizeFilePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try
        {
            return Path.GetFullPath(path.Trim());
        }
        catch
        {
            return path.Trim();
        }
    }

    private static bool IsInsideGameOrPortPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var segments = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return segments.Any(s => PortableGameRootNames.Contains(s));
    }

    private static (Dictionary<string, (string LnkPath, string ExePath, string Args, string IconPath)> Valid, HashSet<string> BrokenNames) BuildShortcutLookup()
    {
        var dict = new Dictionary<string, (string, string, string, string)>(StringComparer.OrdinalIgnoreCase);
        var broken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var shortcutDirs = new List<(string Path, SearchOption Depth)>
        {
            (Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), SearchOption.TopDirectoryOnly),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), SearchOption.TopDirectoryOnly),
            (Environment.GetFolderPath(Environment.SpecialFolder.Programs), SearchOption.AllDirectories),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), SearchOption.AllDirectories)
        };

        foreach (var (dir, depth) in shortcutDirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*.lnk", depth); }
            catch { continue; }

            foreach (var lnk in files)
            {
                var name = Path.GetFileNameWithoutExtension(lnk).Trim();
                if (string.IsNullOrWhiteSpace(name) || dict.ContainsKey(name)) continue;

                if (name.Contains(" - Edge", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains(" - Chrome", StringComparison.OrdinalIgnoreCase))
                    continue;

                var resolved = ShortcutResolver.Resolve(lnk);
                if (resolved != null)
                {
                    if (File.Exists(resolved.Value.TargetPath) &&
                        resolved.Value.TargetPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        dict[name] = (lnk, resolved.Value.TargetPath, resolved.Value.Arguments, resolved.Value.IconPath);
                        broken.Remove(name);
                    }
                    else if (Path.IsPathRooted(resolved.Value.TargetPath))
                    {
                        broken.Add(name);
                    }
                }
            }
        }
        return (dict, broken);
    }

    private static void ScanDesktopUrlShortcuts(Action<string, string, List<string>> onUrlShortcut)
    {
        var desktopDirs = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
        };

        foreach (var dir in desktopDirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            IEnumerable<string> urlFiles;
            try { urlFiles = Directory.EnumerateFiles(dir, "*.url", SearchOption.TopDirectoryOnly); }
            catch { continue; }

            foreach (var urlFile in urlFiles)
            {
                try
                {
                    var name = Path.GetFileNameWithoutExtension(urlFile).Trim();
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    string? targetUrl = null;
                    string? iconFile = null;
                    foreach (var line in File.ReadLines(urlFile))
                    {
                        if (line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase))
                            targetUrl = line[4..].Trim();
                        else if (line.StartsWith("IconFile=", StringComparison.OrdinalIgnoreCase))
                            iconFile = line[9..].Trim().Trim('"').Replace('/', Path.DirectorySeparatorChar);
                    }

                    if (string.IsNullOrWhiteSpace(targetUrl)) continue;
                    if (!AllowedLauncherUriPrefixes.Any(p => targetUrl.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    var icons = new List<string>();
                    if (!string.IsNullOrWhiteSpace(iconFile) && File.Exists(iconFile))
                        icons.Add(iconFile);
                    icons.Add(urlFile);

                    onUrlShortcut(name, targetUrl, icons);
                }
                catch { }
            }
        }
    }

    private static void ScanPortableAndPortFolders(
        IReadOnlyList<string> customFolders,
        Action<string, string, bool, List<string>> onDiscoveredExe)
    {
        var roots = new List<(string Dir, bool IsGameRoot)>();
        var visitedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddRoot(string dir, bool isGameRoot)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
            var full = NormalizeFilePath(dir);
            if (!string.IsNullOrEmpty(full) && visitedRoots.Add(full))
            {
                roots.Add((full, isGameRoot));
            }
        }

        foreach (var cf in customFolders)
        {
            AddRoot(cf, isGameRoot: true);
        }

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed) continue;

                IEnumerable<string> topDirs;
                try { topDirs = Directory.EnumerateDirectories(drive.RootDirectory.FullName); }
                catch { continue; }

                foreach (var dir in topDirs)
                {
                    var folderName = Path.GetFileName(dir);
                    if (PortableGameRootNames.Contains(folderName))
                        AddRoot(dir, isGameRoot: true);
                    else if (PortableAppRootNames.Contains(folderName))
                        AddRoot(dir, isGameRoot: false);
                }
            }
        }
        catch { }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            foreach (var sub in PortableGameRootNames)
                AddRoot(Path.Combine(userProfile, sub), isGameRoot: true);
            foreach (var sub in PortableAppRootNames)
                AddRoot(Path.Combine(userProfile, sub), isGameRoot: false);
        }

        foreach (var (rootDir, isGameRoot) in roots)
        {
            IEnumerable<string> appFolders;
            try { appFolders = Directory.EnumerateDirectories(rootDir); }
            catch { continue; }

            foreach (var appFolder in appFolders)
            {
                var folderName = Path.GetFileName(appFolder);
                if (IgnoredScanSubdirs.Contains(folderName) || folderName.StartsWith('.'))
                    continue;

                if (PublisherContainerNames.Contains(folderName))
                {
                    IEnumerable<string> pubSubDirs;
                    try { pubSubDirs = Directory.EnumerateDirectories(appFolder); }
                    catch { continue; }

                    foreach (var sub in pubSubDirs)
                    {
                        var subName = Path.GetFileName(sub);
                        if (PublisherContainerNames.Contains(subName))
                        {
                            try
                            {
                                foreach (var nested in Directory.EnumerateDirectories(sub))
                                    ScanSingleAppOrPortDirectory(nested, isGameRoot, onDiscoveredExe);
                            }
                            catch { }
                        }
                        else
                        {
                            ScanSingleAppOrPortDirectory(sub, isGameRoot, onDiscoveredExe);
                        }
                    }
                    continue;
                }

                ScanSingleAppOrPortDirectory(appFolder, isGameRoot, onDiscoveredExe);
            }
        }
    }

    private static void ScanSingleAppOrPortDirectory(
        string appFolder,
        bool isGameRoot,
        Action<string, string, bool, List<string>> onDiscoveredExe)
    {
        var folderName = Path.GetFileName(appFolder);
        if (IgnoredScanSubdirs.Contains(folderName) ||
            folderName.StartsWith("modpack", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var candidates = new List<(string ExePath, int Depth, long Size)>();
        CollectCandidateExes(appFolder, currentDepth: 0, maxDepth: 3, candidates);

        if (candidates.Count == 0) return;

        var cleanFolderToken = NormalizeTokenForMatch(folderName);

        var best = candidates
            .Select(c =>
            {
                var exeBase = Path.GetFileNameWithoutExtension(c.ExePath);
                var cleanExeToken = NormalizeTokenForMatch(exeBase);
                var parentName = Path.GetFileName(Path.GetDirectoryName(c.ExePath) ?? "");
                var cleanParentToken = NormalizeTokenForMatch(parentName);

                int score = 0;

                if (!string.IsNullOrEmpty(cleanExeToken))
                {
                    if (cleanExeToken.Equals(cleanFolderToken, StringComparison.OrdinalIgnoreCase) ||
                        cleanExeToken.Equals(cleanParentToken, StringComparison.OrdinalIgnoreCase))
                    {
                        score += 120;
                    }
                    else if (cleanFolderToken.Contains(cleanExeToken, StringComparison.OrdinalIgnoreCase) ||
                             cleanExeToken.Contains(cleanFolderToken, StringComparison.OrdinalIgnoreCase))
                    {
                        score += 75;
                    }
                }

                score += Math.Max(0, (3 - c.Depth) * 20);

                if (c.Size >= 2 * 1024 * 1024) score += 25;
                else if (c.Size >= 300 * 1024) score += 10;

                if (exeBase.EndsWith("-Shipping", StringComparison.OrdinalIgnoreCase))
                    score -= 10;

                return (c.ExePath, Score: score, c.Size);
            })
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Size)
            .First();

        var displayName = GetFriendlyExeDisplayName(best.ExePath, folderName);
        var icons = new List<string> { best.ExePath };

        try
        {
            var customIco = Directory.EnumerateFiles(Path.GetDirectoryName(best.ExePath) ?? appFolder, "*.ico")
                .FirstOrDefault();
            if (customIco != null) icons.Insert(0, customIco);
        }
        catch { }

        onDiscoveredExe(displayName, best.ExePath, isGameRoot, icons);
    }

    private static void CollectCandidateExes(
        string dir,
        int currentDepth,
        int maxDepth,
        List<(string ExePath, int Depth, long Size)> output)
    {
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(dir, "*.exe", SearchOption.TopDirectoryOnly); }
        catch { return; }

        foreach (var exe in files)
        {
            if (IsHelperOrInstallerExe(exe)) continue;
            try
            {
                var info = new FileInfo(exe);
                if (info.Length < 40 * 1024) continue;
                output.Add((exe, currentDepth, info.Length));
            }
            catch { }
        }

        if (currentDepth >= maxDepth) return;

        IEnumerable<string> subDirs;
        try { subDirs = Directory.EnumerateDirectories(dir); }
        catch { return; }

        foreach (var sub in subDirs)
        {
            var subName = Path.GetFileName(sub);
            if (IgnoredScanSubdirs.Contains(subName) || subName.StartsWith('.')) continue;
            CollectCandidateExes(sub, currentDepth + 1, maxDepth, output);
        }
    }

    public static bool IsHelperOrInstallerExe(string exePath)
    {
        var fileName = Path.GetFileName(exePath);
        if (CliAndRuntimeExeNames.Contains(fileName)) return true;

        var baseName = Path.GetFileNameWithoutExtension(exePath);
        if (HelperExeSubstrings.Any(sub => baseName.Contains(sub, StringComparison.OrdinalIgnoreCase)))
            return true;

        return false;
    }

    private static string NormalizeTokenForMatch(string raw)
    {
        var stripped = Regex.Replace(raw, @"(?i)(-windows|-win64|-x64|-x86|_x64|portable)", "");
        return Regex.Replace(stripped, @"[^a-zA-Z0-9]", "");
    }

    private static string GetFriendlyExeDisplayName(string exePath, string fallbackFolderName)
    {
        var exeBase = Path.GetFileNameWithoutExtension(exePath).Trim();

        try
        {
            var vi = FileVersionInfo.GetVersionInfo(exePath);
            var prod = (vi.ProductName ?? "").Trim();
            var desc = (vi.FileDescription ?? "").Trim();

            var candidate = !string.IsNullOrWhiteSpace(prod) &&
                            !prod.Equals("Application", StringComparison.OrdinalIgnoreCase) &&
                            !prod.Contains("Microsoft® Windows®", StringComparison.OrdinalIgnoreCase) &&
                            !prod.Contains("Bootstrap", StringComparison.OrdinalIgnoreCase)
                ? prod
                : desc;

            if (!string.IsNullOrWhiteSpace(candidate) &&
                candidate.Length >= 2 &&
                candidate.Length <= 55 &&
                !candidate.Contains("Bootstrap", StringComparison.OrdinalIgnoreCase) &&
                !candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }
        catch { }

        if (!exeBase.EndsWith("-Shipping", StringComparison.OrdinalIgnoreCase) &&
            !exeBase.Equals("Launcher", StringComparison.OrdinalIgnoreCase) &&
            !exeBase.Equals("Game", StringComparison.OrdinalIgnoreCase))
        {
            return exeBase;
        }

        return !string.IsNullOrWhiteSpace(fallbackFolderName) ? fallbackFolderName : exeBase;
    }

    private static void ScanSteamInstalledGames(Action<string, string, List<string>> onGame)
    {
        var steamDir = SteamService.GetSteamDir();
        if (steamDir is null) return;

        var steamFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { steamDir };
        var libVdf = Path.Combine(steamDir, "steamapps", "libraryfolders.vdf");
        if (File.Exists(libVdf))
        {
            try
            {
                var vdfText = File.ReadAllText(libVdf);
                foreach (Match m in Regex.Matches(vdfText, @"""path""\s+""([^""]+)"""))
                {
                    var p = m.Groups[1].Value.Replace(@"\\", @"\");
                    if (Directory.Exists(p)) steamFolders.Add(p);
                }
            }
            catch { }
        }

        foreach (var lib in steamFolders)
        {
            var appsDir = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(appsDir)) continue;

            IEnumerable<string> manifests;
            try { manifests = Directory.EnumerateFiles(appsDir, "appmanifest_*.acf"); }
            catch { continue; }

            foreach (var acf in manifests)
            {
                try
                {
                    var txt = File.ReadAllText(acf);
                    if (!IsSteamManifestInstalled(txt, appsDir)) continue;

                    var idMatch = Regex.Match(txt, @"""appid""\s+""(\d+)""");
                    var nameMatch = Regex.Match(txt, @"""name""\s+""([^""]+)""");
                    if (!idMatch.Success || !nameMatch.Success) continue;

                    var appId = idMatch.Groups[1].Value;
                    var name = nameMatch.Groups[1].Value.Trim();

                    if (appId == "228980" ||
                        name.Contains("Redistributable", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Soundtrack", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Dedicated Server", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var icons = new List<string>();
                    var cacheIcon = GetSteamGameIconCandidate(appId);
                    if (!string.IsNullOrEmpty(cacheIcon)) icons.Add(cacheIcon);
                    icons.Add(Path.Combine(steamDir, "steam.exe"));

                    onGame(name, appId, icons);
                }
                catch { }
            }
        }
    }

    private static string GetSteamGameIconCandidate(string steamAppId)
    {
        var steamDir = SteamService.GetSteamDir();
        if (steamDir is null) return "";

        var libCacheDir = Path.Combine(steamDir, "appcache", "librarycache");
        if (Directory.Exists(libCacheDir))
        {
            var flatIcon = Path.Combine(libCacheDir, $"{steamAppId}_icon.jpg");
            if (File.Exists(flatIcon)) return flatIcon;

            var subDir = Path.Combine(libCacheDir, steamAppId);
            if (Directory.Exists(subDir))
            {
                try
                {
                    var iconFile = Directory.EnumerateFiles(subDir, "*.jpg")
                        .OrderBy(f => f.Contains("icon", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                        .FirstOrDefault();
                    if (iconFile != null) return iconFile;
                }
                catch { }
            }
        }
        return "";
    }

    private static bool IsNoiseApp(string name, string launchTarget, string exePath)
    {
        if (ExcludedNameSubstrings.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase)))
            return true;

        var rawTarget = launchTarget.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase)
            ? launchTarget["shell:AppsFolder\\".Length..]
            : launchTarget;

        if (ExcludedAppIdSubstrings.Any(k => rawTarget.Contains(k, StringComparison.OrdinalIgnoreCase)))
            return true;

        if (!string.IsNullOrWhiteSpace(exePath) &&
            ExcludedAppIdSubstrings.Any(k => exePath.Contains(k, StringComparison.OrdinalIgnoreCase)))
            return true;

        return false;
    }

    private static string ClassifyKind(string name, string launchTarget, string exePath, bool isFromPortFolder = false)
    {
        var exeName = Path.GetFileName(exePath);
        if (BrowserExes.Contains(exeName) || BrowserNames.Contains(name.Trim()))
            return "browser";

        if (exeName.Equals("notepad.exe", StringComparison.OrdinalIgnoreCase) ||
            launchTarget.Contains("Microsoft.WindowsNotepad", StringComparison.OrdinalIgnoreCase) ||
            name.Trim().Equals("Bloc de notas", StringComparison.OrdinalIgnoreCase) ||
            name.Trim().Equals("Notepad", StringComparison.OrdinalIgnoreCase))
            return "notepad";

        if (exeName.Equals("steam.exe", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Steam", StringComparison.OrdinalIgnoreCase))
            return "steam";

        if (isFromPortFolder ||
            IsInsideGameOrPortPath(exePath) ||
            name.Contains("decomp", StringComparison.OrdinalIgnoreCase) ||
            exeName.Contains("decomp", StringComparison.OrdinalIgnoreCase))
            return "port";

        if (AllowedLauncherUriPrefixes.Any(p => launchTarget.StartsWith(p, StringComparison.OrdinalIgnoreCase)) ||
            GameLaunchers.Contains(name.Trim()) ||
            GameLaunchers.Contains(Path.GetFileNameWithoutExtension(exePath)))
            return "game";

        return "standard";
    }

    private static string ComputeId(string keySource)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(keySource.Trim().ToLowerInvariant()));
        return Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }
}
