using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PCRemote.Installer;

internal static class Program
{
    private const string FirewallRuleName = "PC Remote Hub (TCP 5050)";
    private const string RunRegistryValueName = "PCRemoteHub";

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void ApplyDarkTitleBar(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return;
        try
        {
            int dark = 1;
            _ = DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
            int roundCorners = 2;
            _ = DwmSetWindowAttribute(handle, 33, ref roundCorners, sizeof(int));
            int captionColor = 0x000B0909;
            _ = DwmSetWindowAttribute(handle, 35, ref captionColor, sizeof(int));
            int borderColor = 0x00352927;
            _ = DwmSetWindowAttribute(handle, 34, ref borderColor, sizeof(int));
        }
        catch { }
    }

    public static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static string GetInstallDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "PCRemoteHub");

    [STAThread]
    private static void Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        if (args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)))
        {
            RunUninstall();
            return;
        }

        if (args.Any(a => a.Equals("--update", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                PerformInstall(enableFirewall: false, enableAutoStart: true, launchAfter: true, null);
            }
            catch (Exception ex)
            {
                try
                {
                    var logDir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "PCRemoteHub");
                    Directory.CreateDirectory(logDir);
                    File.WriteAllText(Path.Combine(logDir, "update-error.log"), $"[{DateTime.Now:O}] {ex}");
                }
                catch { }

                MessageBox.Show(
                    $"No se pudo completar la actualización automática:\n{ex.Message}",
                    "Error al actualizar PC Remote Hub",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            return;
        }

        if (args.Any(a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase)))
        {
            PerformInstall(enableFirewall: true, enableAutoStart: true, launchAfter: false, null);
            return;
        }

        Application.Run(new InstallerForm());
    }

    public static void PerformInstall(bool enableFirewall, bool enableAutoStart, bool launchAfter, Action<int, string>? onProgress)
    {
        var installDir = GetInstallDir();
        Directory.CreateDirectory(installDir);

        onProgress?.Invoke(15, "Cerrando instancias previas...");
        StopRunningAgentProcesses();

        onProgress?.Invoke(45, "Extrayendo PC Remote Hub...");
        var targetExe = Path.Combine(installDir, "PCRemote.Agent.exe");
        var stagingExe = Path.Combine(installDir, "PCRemote.Agent.exe.new");
        var backupOldExe = Path.Combine(installDir, "PCRemote.Agent.exe.old");

        using (var resStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("PCRemote.Agent.exe.gz"))
        {
            if (resStream is null)
                throw new InvalidOperationException("No se encontró el paquete embebido de PCRemote.Agent.exe.");

            using var gz = new GZipStream(resStream, CompressionMode.Decompress);
            using var outFile = File.Create(stagingExe);
            gz.CopyTo(outFile);
            outFile.Flush(flushToDisk: true);
        }

        ReplaceFileWithRetries(stagingExe, targetExe, backupOldExe);

        var currentExe = Environment.ProcessPath;
        var uninstallerExe = Path.Combine(installDir, "Uninstall-PCRemoteHub.exe");
        if (!string.IsNullOrWhiteSpace(currentExe) && File.Exists(currentExe) &&
            !string.Equals(currentExe, uninstallerExe, StringComparison.OrdinalIgnoreCase))
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    File.Copy(currentExe, uninstallerExe, overwrite: true);
                    break;
                }
                catch (IOException) when (attempt < 4)
                {
                    Thread.Sleep(250);
                }
                catch
                {
                    break;
                }
            }
        }

        if (enableFirewall)
        {
            onProgress?.Invoke(72, "Configurando regla en Firewall de Windows (red local)...");
            RunNetsh($"advfirewall firewall delete rule name=\"{FirewallRuleName}\"");
            RunNetsh($"advfirewall firewall add rule name=\"{FirewallRuleName}\" dir=in action=allow protocol=TCP localport=5050 remoteip=localsubnet profile=private,public");
        }

        onProgress?.Invoke(88, "Configurando accesos directos e inicio...");
        using (var runKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
        {
            if (enableAutoStart)
                runKey.SetValue(RunRegistryValueName, $"\"{targetExe}\"");
            else
                runKey.DeleteValue(RunRegistryValueName, false);
        }

        CreateStartMenuShortcuts(targetExe, uninstallerExe);

        var flagPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PCRemoteHub", "qr_shown.flag");
        if (File.Exists(flagPath)) File.Delete(flagPath);

        onProgress?.Invoke(100, "¡Instalación completada! Abriendo ventana QR...");
        if (launchAfter)
        {
            Thread.Sleep(350);
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{targetExe}\"",
                    UseShellExecute = true
                });
            }
            catch
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = targetExe,
                    WorkingDirectory = installDir,
                    UseShellExecute = true
                });
            }
        }
    }

    private static void StopRunningAgentProcesses()
    {
        for (int pass = 0; pass < 10; pass++)
        {
            var procs = Process.GetProcessesByName("PCRemote.Agent");
            if (procs.Length == 0) break;

            foreach (var proc in procs)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(3000);
                    }
                }
                catch { }
                finally { proc.Dispose(); }
            }

            Thread.Sleep(250);
        }
    }

    private static void ReplaceFileWithRetries(string stagingExe, string targetExe, string backupOldExe)
    {
        try { if (File.Exists(backupOldExe)) File.Delete(backupOldExe); } catch { }

        Exception? lastError = null;
        for (int attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                if (File.Exists(targetExe))
                {
                    // Renaming an existing .exe works on Windows even if Defender/OS briefly holds a read lock
                    try
                    {
                        if (File.Exists(backupOldExe)) File.Delete(backupOldExe);
                        File.Move(targetExe, backupOldExe, overwrite: true);
                    }
                    catch
                    {
                        File.Delete(targetExe);
                    }
                }

                File.Move(stagingExe, targetExe, overwrite: true);
                try { if (File.Exists(backupOldExe)) File.Delete(backupOldExe); } catch { }
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lastError = ex;
                StopRunningAgentProcesses();
                Thread.Sleep(300);
            }
        }

        try { if (File.Exists(stagingExe)) File.Delete(stagingExe); } catch { }
        throw new IOException($"No se pudo reemplazar {targetExe} tras varios intentos.", lastError);
    }

    private static void RunUninstall()
    {
        var confirm = MessageBox.Show(
            "¿Deseas desinstalar PC Remote Hub de este equipo?",
            "Desinstalar PC Remote Hub",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);

        if (confirm != DialogResult.Yes) return;

        foreach (var proc in Process.GetProcessesByName("PCRemote.Agent"))
        {
            try
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(3000);
            }
            catch { }
            finally { proc.Dispose(); }
        }

        RunNetsh($"advfirewall firewall delete rule name=\"{FirewallRuleName}\"");

        using (var runKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
        {
            runKey.DeleteValue(RunRegistryValueName, false);
        }

        var startFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            "PC Remote Hub");
        if (Directory.Exists(startFolder))
        {
            try { Directory.Delete(startFolder, recursive: true); } catch { }
        }

        var installDir = GetInstallDir();
        var cleanPsi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c ping 127.0.0.1 -n 3 > nul & rmdir /s /q \"%PCREMOTE_UNINSTALL_DIR%\"",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        cleanPsi.Environment["PCREMOTE_UNINSTALL_DIR"] = installDir;
        Process.Start(cleanPsi);

        MessageBox.Show(
            "PC Remote Hub fue desinstalado correctamente.",
            "Desinstalación completada",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink
    {
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, int fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    private static void SaveShortcut(string lnkPath, string targetPath, string arguments, string? workingDirectory)
    {
        IShellLinkW? link = null;
        try
        {
            link = (IShellLinkW)new ShellLink();
            link.SetPath(targetPath);
            link.SetArguments(arguments);
            if (!string.IsNullOrWhiteSpace(workingDirectory))
            {
                link.SetWorkingDirectory(workingDirectory);
            }
            ((IPersistFile)link).Save(lnkPath, true);
        }
        finally
        {
            if (link != null && Marshal.IsComObject(link))
            {
                Marshal.ReleaseComObject(link);
            }
        }
    }

    private static void CreateStartMenuShortcuts(string targetExe, string uninstallerExe)
    {
        try
        {
            var folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                "PC Remote Hub");
            Directory.CreateDirectory(folder);

            SaveShortcut(
                Path.Combine(folder, "PC Remote Hub.lnk"),
                targetExe,
                "--show-qr",
                Path.GetDirectoryName(targetExe));

            SaveShortcut(
                Path.Combine(folder, "Desinstalar PC Remote Hub.lnk"),
                uninstallerExe,
                "--uninstall",
                Path.GetDirectoryName(uninstallerExe));
        }
        catch { }
    }

    private static void RunNetsh(string arguments)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "netsh.exe",
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            proc?.WaitForExit(5000);
        }
        catch { }
    }
}

/// <summary>Escala uniforme por DPI: el diseño se define en píxeles lógicos (96 DPI).</summary>
internal static class UiScale
{
    public static readonly float S = Detect();

    private static float Detect()
    {
        try
        {
            using var g = Graphics.FromHwnd(IntPtr.Zero);
            var f = g.DpiX / 96f;
            return f < 1f ? 1f : f;
        }
        catch { return 1f; }
    }

    public static int P(int v) => (int)Math.Round(v * S);
    public static Rectangle R(int x, int y, int w, int h) => new(P(x), P(y), P(w), P(h));
    public static Size Sz(int w, int h) => new(P(w), P(h));
    public static Font Font(string name, float pt, FontStyle style = FontStyle.Regular)
        => new(name, pt * 96f / 72f, style, GraphicsUnit.Pixel);
    public static void Apply(Graphics g) => g.ScaleTransform(S, S);
}

internal sealed class InstallerForm : Form
{
    private const int FormW = 540;
    private const int FormH = 528;
    private const int Pad = 32;
    private const int ContentW = FormW - Pad * 2; // 476

    private readonly Icon? _exeIcon;
    private readonly Bitmap? _brandBitmap;
    private readonly ToggleOptionRow _firewallToggle;
    private readonly ToggleOptionRow _autoStartToggle;
    private readonly PrimaryActionButton _installBtn;
    private int _progress = 0;
    private string _statusText = "Instalación rápida en 1 clic • Sin dependencias externas";
    private bool _installing;

    private static readonly Color BgCanvas = Color.FromArgb(9, 9, 11);       // #09090B
    private static readonly Color BgCard = Color.FromArgb(18, 19, 24);       // #121318
    private static readonly Color BorderSubtle = Color.FromArgb(39, 41, 53); // #272935
    private static readonly Color TextPrimary = Color.FromArgb(248, 250, 252);
    private static readonly Color TextMuted = Color.FromArgb(148, 163, 184);

    public InstallerForm()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw,
            true);

        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
            {
                _exeIcon = Icon.ExtractAssociatedIcon(exePath);
                if (_exeIcon != null)
                {
                    Icon = _exeIcon;
                    _brandBitmap = _exeIcon.ToBitmap();
                }
            }
        }
        catch { }

        AutoScaleMode = AutoScaleMode.None;
        Text = "Instalador — PC Remote Hub";
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = UiScale.Sz(FormW, FormH);
        BackColor = BgCanvas;
        ForeColor = TextPrimary;

        _firewallToggle = new ToggleOptionRow(
            "Configurar Firewall automáticamente",
            "Permite la conexión Wi-Fi local (puerto TCP 5050)",
            defaultChecked: true)
        {
            Bounds = UiScale.R(Pad, 262, ContentW, 62)
        };

        _autoStartToggle = new ToggleOptionRow(
            "Iniciar automáticamente con Windows",
            "Se ejecuta en segundo plano al encender el PC",
            defaultChecked: true)
        {
            Bounds = UiScale.R(Pad, 334, ContentW, 62)
        };

        _installBtn = new PrimaryActionButton
        {
            Text = "Instalar y mostrar código QR",
            Bounds = UiScale.R(Pad, 448, ContentW, 48)
        };
        _installBtn.Click += OnInstallClick;

        Controls.AddRange([_firewallToggle, _autoStartToggle, _installBtn]);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Program.ApplyDarkTitleBar(Handle);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        UiScale.Apply(g);

        using var nowrap = new StringFormat { FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter };
        using var tight = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap };

        // Brillo ambiental
        using (var glowPath = new GraphicsPath())
        {
            glowPath.AddEllipse(-60, -110, 460, 270);
            using var pgb = new PathGradientBrush(glowPath)
            {
                CenterColor = Color.FromArgb(38, 59, 130, 246),
                SurroundColors = [Color.FromArgb(0, 9, 9, 11)]
            };
            g.FillPath(pgb, glowPath);
        }

        // Encabezado
        if (_brandBitmap != null)
        {
            g.DrawImage(_brandBitmap, new Rectangle(Pad, 24, 48, 48));
        }

        int textX = Pad + 48 + 14; // 94
        using (var titleFont = UiScale.Font("Segoe UI Semibold", 15.5f, FontStyle.Bold))
        using (var whiteBrush = new SolidBrush(TextPrimary))
        {
            var title = "PC Remote Hub";
            g.DrawString(title, titleFont, whiteBrush, textX, 22, tight);
            var titleW = g.MeasureString(title, titleFont, PointF.Empty, tight).Width;

            using var verFont = UiScale.Font("Segoe UI Semibold", 8.2f, FontStyle.Bold);
            var verLabel = "v1.8.2";
            var verTextW = g.MeasureString(verLabel, verFont, PointF.Empty, tight).Width;
            var verRect = new Rectangle(textX + (int)Math.Ceiling(titleW) + 10, 28, (int)Math.Ceiling(verTextW) + 18, 22);
            using var verPath = Program.RoundedRect(verRect, 11);
            using var verFill = new SolidBrush(Color.FromArgb(30, 56, 189, 248));
            using var verBorder = new Pen(Color.FromArgb(75, 56, 189, 248), 1f);
            using var verText = new SolidBrush(Color.FromArgb(125, 211, 252));
            g.FillPath(verFill, verPath);
            g.DrawPath(verBorder, verPath);
            using var sfCenter = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            g.DrawString(verLabel, verFont, verText, verRect, sfCenter);
        }

        using (var subFont = UiScale.Font("Segoe UI", 8.8f))
        using (var subBrush = new SolidBrush(TextMuted))
        {
            g.DrawString("Controla tu PC desde el móvil Android", subFont, subBrush,
                new RectangleF(textX, 54, FormW - textX - Pad, 20), nowrap);
        }

        using (var sepPen = new Pen(Color.FromArgb(30, 32, 42), 1f))
        {
            g.DrawLine(sepPen, Pad, 92, FormW - Pad, 92);
        }

        // Cuadrícula 2x2 de características
        var features = new (string Title, string Desc)[]
        {
            ("Escritorio en vivo", "Pantalla, ratón, teclado y zoom"),
            ("Archivos PC ↔ móvil", "Envío directo y puente PC a PC"),
            ("Control de navegadores", "Búsqueda, pestañas e incógnito"),
            ("Ultra ligero (~7 MB)", "Poco consumo en segundo plano")
        };

        Color[] dotColors =
        [
            Color.FromArgb(56, 189, 248),
            Color.FromArgb(16, 185, 129),
            Color.FromArgb(168, 85, 247),
            Color.FromArgb(245, 158, 11)
        ];

        const int gap = 12;
        int cardW = (ContentW - gap) / 2; // 232
        const int cardH = 72;
        const int startY = 112;

        using var fTitleFont = UiScale.Font("Segoe UI Semibold", 9.4f, FontStyle.Bold);
        using var fDescFont = UiScale.Font("Segoe UI", 8.3f);
        using var fTitleBrush = new SolidBrush(TextPrimary);
        using var fDescBrush = new SolidBrush(TextMuted);

        for (int i = 0; i < features.Length; i++)
        {
            int col = i % 2;
            int row = i / 2;
            var cardRect = new Rectangle(Pad + col * (cardW + gap), startY + row * (cardH + gap), cardW, cardH);

            using var cPath = Program.RoundedRect(cardRect, 13);
            using var cFill = new SolidBrush(BgCard);
            using var cBorder = new Pen(BorderSubtle, 1f);
            g.FillPath(cFill, cPath);
            g.DrawPath(cBorder, cPath);

            using var dotBrush = new SolidBrush(dotColors[i]);
            g.FillEllipse(dotBrush, cardRect.X + 16, cardRect.Y + 19, 8, 8);

            g.DrawString(features[i].Title, fTitleFont, fTitleBrush,
                new RectangleF(cardRect.X + 32, cardRect.Y + 13, cardRect.Width - 44, 20), nowrap);
            g.DrawString(features[i].Desc, fDescFont, fDescBrush,
                new RectangleF(cardRect.X + 16, cardRect.Y + 42, cardRect.Width - 28, 18), nowrap);
        }

        // Estado + barra de progreso
        const int statusY = 414;
        using (var statusFont = UiScale.Font("Segoe UI", 8.8f))
        using (var statusBrush = new SolidBrush(_installing ? Color.FromArgb(56, 189, 248) : Color.FromArgb(113, 128, 150)))
        {
            float statusW = _installing ? ContentW - 50 : ContentW;
            g.DrawString(_statusText, statusFont, statusBrush, new RectangleF(Pad, statusY - 2, statusW, 18), nowrap);
        }

        if (_installing)
        {
            using var pctFont = UiScale.Font("Consolas", 8.8f, FontStyle.Bold);
            using var pctBrush = new SolidBrush(Color.FromArgb(125, 211, 252));
            using var sfRight = new StringFormat { Alignment = StringAlignment.Far, FormatFlags = StringFormatFlags.NoWrap };
            g.DrawString($"{_progress}%", pctFont, pctBrush, new RectangleF(Pad, statusY - 2, ContentW, 18), sfRight);

            var barBg = new Rectangle(Pad, statusY + 20, ContentW, 6);
            using var bgPath = Program.RoundedRect(barBg, 3);
            using var bgBrush = new SolidBrush(Color.FromArgb(30, 33, 44));
            g.FillPath(bgBrush, bgPath);

            int fillW = (int)(ContentW * (_progress / 100.0));
            if (fillW > 8)
            {
                var barFg = new Rectangle(Pad, statusY + 20, fillW, 6);
                using var fgPath = Program.RoundedRect(barFg, 3);
                using var fgBrush = new LinearGradientBrush(barFg, Color.FromArgb(37, 99, 235), Color.FromArgb(16, 185, 129), 0f);
                g.FillPath(fgBrush, fgPath);
            }
        }
    }

    private async void OnInstallClick(object? sender, EventArgs e)
    {
        if (_installing) return;
        _installing = true;
        _installBtn.Enabled = false;
        _firewallToggle.Enabled = false;
        _autoStartToggle.Enabled = false;
        _installBtn.Text = "Instalando PC Remote Hub...";

        var fw = _firewallToggle.Checked;
        var auto = _autoStartToggle.Checked;

        try
        {
            await Task.Run(() =>
            {
                Program.PerformInstall(fw, auto, launchAfter: true, (pct, msg) =>
                {
                    BeginInvoke(() =>
                    {
                        _progress = pct;
                        _statusText = msg;
                        Invalidate();
                    });
                });
            });

            _installBtn.UseSuccess = true;
            _installBtn.Text = "✓  ¡Instalado con éxito!";
            _installBtn.Invalidate();
            await Task.Delay(750);
            Close();
        }
        catch (Exception ex)
        {
            _installing = false;
            _installBtn.Enabled = true;
            _firewallToggle.Enabled = true;
            _autoStartToggle.Enabled = true;
            _installBtn.Text = "Reintentar instalación";
            _statusText = "Error: " + ex.Message;
            Invalidate();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _brandBitmap?.Dispose();
            _exeIcon?.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class ToggleOptionRow : Control
{
    public bool Checked { get; private set; }
    private readonly string _title;
    private readonly string _subtitle;
    private bool _hovered;

    public ToggleOptionRow(string title, string subtitle, bool defaultChecked)
    {
        _title = title;
        _subtitle = subtitle;
        Checked = defaultChecked;

        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.SupportsTransparentBackColor,
            true);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
    }

    protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hovered = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnClick(EventArgs e)
    {
        if (!Enabled) return;
        Checked = !Checked;
        Invalidate();
        base.OnClick(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        UiScale.Apply(g);

        int w = (int)(Width / UiScale.S);
        int h = (int)(Height / UiScale.S);

        var rect = new Rectangle(0, 0, w - 1, h - 1);
        using var path = Program.RoundedRect(rect, 13);
        var bg = _hovered && Enabled ? Color.FromArgb(26, 28, 36) : Color.FromArgb(18, 19, 24);
        var borderCol = Checked ? Color.FromArgb(72, 56, 189, 248) : Color.FromArgb(39, 41, 53);

        using (var fill = new SolidBrush(bg))
        using (var pen = new Pen(borderCol, 1f))
        {
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }

        // Interruptor a la derecha
        var pillRect = new Rectangle(w - 62, (h - 26) / 2, 46, 26);
        float textW = pillRect.X - 16 - 12;

        using (var titleFont = UiScale.Font("Segoe UI Semibold", 9.5f, FontStyle.Bold))
        using (var subFont = UiScale.Font("Segoe UI", 8.3f))
        using (var titleBrush = new SolidBrush(Color.FromArgb(248, 250, 252)))
        using (var subBrush = new SolidBrush(Color.FromArgb(148, 163, 184)))
        using (var nowrap = new StringFormat { FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter })
        {
            g.DrawString(_title, titleFont, titleBrush, new RectangleF(16, 11, textW, 20), nowrap);
            g.DrawString(_subtitle, subFont, subBrush, new RectangleF(16, 34, textW, 18), nowrap);
        }

        using var pillPath = Program.RoundedRect(pillRect, 13);
        using (var pillBrush = new SolidBrush(Checked ? Color.FromArgb(14, 165, 233) : Color.FromArgb(51, 55, 70)))
        {
            g.FillPath(pillBrush, pillPath);
        }

        int knobX = Checked ? pillRect.Right - 23 : pillRect.X + 3;
        using var knobBrush = new SolidBrush(Color.White);
        g.FillEllipse(knobBrush, knobX, pillRect.Y + 3, 20, 20);
    }
}

internal sealed class PrimaryActionButton : Control
{
    public bool UseSuccess { get; set; }
    private bool _hovered;
    private bool _pressed;

    public PrimaryActionButton()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.SupportsTransparentBackColor,
            true);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        Font = UiScale.Font("Segoe UI Semibold", 10.4f, FontStyle.Bold);
    }

    protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hovered = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { _pressed = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _pressed = false; Invalidate(); base.OnMouseUp(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        UiScale.Apply(g);

        float lw = Width / UiScale.S;
        float lh = Height / UiScale.S;
        var rect = new Rectangle(0, 0, (int)lw - 1, (int)lh - 1);
        using var path = Program.RoundedRect(rect, 12);

        if (UseSuccess)
        {
            using var brush = new LinearGradientBrush(rect, Color.FromArgb(16, 185, 129), Color.FromArgb(5, 150, 105), 0f);
            g.FillPath(brush, path);
        }
        else
        {
            var c1 = !Enabled ? Color.FromArgb(30, 58, 138) : _pressed ? Color.FromArgb(29, 78, 216) : _hovered ? Color.FromArgb(59, 130, 246) : Color.FromArgb(37, 99, 235);
            var c2 = !Enabled ? Color.FromArgb(12, 74, 110) : _pressed ? Color.FromArgb(8, 145, 178) : _hovered ? Color.FromArgb(34, 211, 238) : Color.FromArgb(6, 182, 212);
            using var brush = new LinearGradientBrush(rect, c1, c2, 0f);
            g.FillPath(brush, path);
        }

        using var sf = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };
        using var textBrush = new SolidBrush(Color.White);
        g.DrawString(Text, Font, textBrush, new RectangleF(8, 0, lw - 16, lh), sf);
    }
}
