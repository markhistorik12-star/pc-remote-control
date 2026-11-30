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
            PerformInstall(enableFirewall: false, enableAutoStart: true, launchAfter: true, null);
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

        onProgress?.Invoke(45, "Extrayendo PC Remote Hub...");
        var targetExe = Path.Combine(installDir, "PCRemote.Agent.exe");
        using (var resStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("PCRemote.Agent.exe.gz"))
        {
            if (resStream is null)
                throw new InvalidOperationException("No se encontró el paquete embebido de PCRemote.Agent.exe.");

            using var gz = new GZipStream(resStream, CompressionMode.Decompress);
            using var outFile = File.Create(targetExe);
            gz.CopyTo(outFile);
        }

        var currentExe = Environment.ProcessPath;
        var uninstallerExe = Path.Combine(installDir, "Uninstall-PCRemoteHub.exe");
        if (!string.IsNullOrWhiteSpace(currentExe) && File.Exists(currentExe) &&
            !string.Equals(currentExe, uninstallerExe, StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(currentExe, uninstallerExe, overwrite: true);
        }

        if (enableFirewall)
        {
            onProgress?.Invoke(72, "Configurando regla en Firewall de Windows...");
            RunNetsh($"advfirewall firewall delete rule name=\"{FirewallRuleName}\"");
            RunNetsh($"advfirewall firewall add rule name=\"{FirewallRuleName}\" dir=in action=allow protocol=TCP localport=5050 profile=private,public");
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
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{targetExe}\"",
                UseShellExecute = true
            });
        }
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

internal sealed class InstallerForm : Form
{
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
        ClientSize = new Size(516, 496);
        BackColor = BgCanvas;
        ForeColor = TextPrimary;
        Font = new Font("Segoe UI", 9.5f);

        _firewallToggle = new ToggleOptionRow(
            "Configurar Firewall automáticamente",
            "Permite la conexión Wi-Fi local segura en el puerto TCP 5050",
            defaultChecked: true)
        {
            Bounds = new Rectangle(28, 256, 460, 56)
        };

        _autoStartToggle = new ToggleOptionRow(
            "Iniciar automáticamente con Windows",
            "Se ejecuta en segundo plano junto al reloj al encender el PC",
            defaultChecked: true)
        {
            Bounds = new Rectangle(28, 322, 460, 56)
        };

        _installBtn = new PrimaryActionButton
        {
            Text = "Instalar y Mostrar Código QR",
            Bounds = new Rectangle(28, 424, 460, 48)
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

        // Subtle radial ambient glow
        using (var glowPath = new GraphicsPath())
        {
            glowPath.AddEllipse(-60, -110, 440, 260);
            using var pgb = new PathGradientBrush(glowPath)
            {
                CenterColor = Color.FromArgb(38, 59, 130, 246),
                SurroundColors = [Color.FromArgb(0, 9, 9, 11)]
            };
            g.FillPath(pgb, glowPath);
        }

        if (_brandBitmap != null)
        {
            g.DrawImage(_brandBitmap, new Rectangle(28, 22, 48, 48));
        }

        using (var titleFont = new Font("Segoe UI Semibold", 15.5f, FontStyle.Bold))
        using (var whiteBrush = new SolidBrush(TextPrimary))
        {
            var title = "PC Remote Hub";
            g.DrawString(title, titleFont, whiteBrush, 88, 19);
            var titleSz = g.MeasureString(title, titleFont);

            // Dynamic version badge placed safely after title
            var verRect = new Rectangle(88 + (int)titleSz.Width + 8, 24, 46, 22);
            using var verPath = Program.RoundedRect(verRect, 11);
            using var verFill = new SolidBrush(Color.FromArgb(30, 56, 189, 248));
            using var verBorder = new Pen(Color.FromArgb(75, 56, 189, 248), 1f);
            using var verFont = new Font("Segoe UI Semibold", 8f, FontStyle.Bold);
            using var verText = new SolidBrush(Color.FromArgb(125, 211, 252));
            g.FillPath(verFill, verPath);
            g.DrawPath(verBorder, verPath);
            var sfCenter = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("v1.7", verFont, verText, verRect, sfCenter);
        }

        using (var subFont = new Font("Segoe UI", 8.8f))
        using (var subBrush = new SolidBrush(TextMuted))
        {
            g.DrawString("Controla escritorio, archivos, apps y navegadores desde Android", subFont, subBrush, 89, 50);
        }

        // 2x2 Bento Feature Grid
        var features = new (string Title, string Desc)[]
        {
            ("Escritorio en Vivo", "Pantalla, ratón, teclado y zoom"),
            ("Archivos PC ↔ Móvil", "Envío directo y puente PC a PC"),
            ("Control Navegadores", "Búsqueda, pestañas e incógnito"),
            ("Ultra Ligero (~7 MB)", "Consumo mínimo en segundo plano")
        };

        Color[] dotColors =
        [
            Color.FromArgb(56, 189, 248),
            Color.FromArgb(16, 185, 129),
            Color.FromArgb(168, 85, 247),
            Color.FromArgb(245, 158, 11)
        ];

        int cardW = 224;
        int cardH = 66;
        int gapX = 12;
        int gapY = 12;
        int startX = 28;
        int startY = 92;

        using var fTitleFont = new Font("Segoe UI Semibold", 9.2f, FontStyle.Bold);
        using var fDescFont = new Font("Segoe UI", 8f);
        using var fTitleBrush = new SolidBrush(TextPrimary);
        using var fDescBrush = new SolidBrush(TextMuted);

        for (int i = 0; i < features.Length; i++)
        {
            int col = i % 2;
            int row = i / 2;
            var cardRect = new Rectangle(startX + col * (cardW + gapX), startY + row * (cardH + gapY), cardW, cardH);

            using var cPath = Program.RoundedRect(cardRect, 13);
            using var cFill = new SolidBrush(BgCard);
            using var cBorder = new Pen(BorderSubtle, 1f);
            g.FillPath(cFill, cPath);
            g.DrawPath(cBorder, cPath);

            using var dotBrush = new SolidBrush(dotColors[i]);
            g.FillEllipse(dotBrush, cardRect.X + 14, cardRect.Y + 17, 8, 8);

            g.DrawString(features[i].Title, fTitleFont, fTitleBrush, cardRect.X + 29, cardRect.Y + 12);
            g.DrawString(features[i].Desc, fDescFont, fDescBrush, cardRect.X + 14, cardRect.Y + 37);
        }

        // Status text & rounded pill progress bar
        using (var statusFont = new Font("Segoe UI", 8.5f))
        using (var statusBrush = new SolidBrush(_installing ? Color.FromArgb(56, 189, 248) : Color.FromArgb(113, 128, 150)))
        {
            g.DrawString(_statusText, statusFont, statusBrush, 30, 392);
        }

        if (_installing)
        {
            using var pctFont = new Font("Consolas", 8.5f, FontStyle.Bold);
            using var pctBrush = new SolidBrush(Color.FromArgb(125, 211, 252));
            var sfRight = new StringFormat { Alignment = StringAlignment.Far };
            g.DrawString($"{_progress}%", pctFont, pctBrush, new RectangleF(30, 392, 456, 16), sfRight);

            var barBg = new Rectangle(28, 411, 460, 6);
            using var bgPath = Program.RoundedRect(barBg, 3);
            using var bgBrush = new SolidBrush(Color.FromArgb(30, 33, 44));
            g.FillPath(bgBrush, bgPath);

            int fillW = (int)(460 * (_progress / 100.0));
            if (fillW > 8)
            {
                var barFg = new Rectangle(28, 411, fillW, 6);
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

        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        using var path = Program.RoundedRect(rect, 13);
        var bg = _hovered && Enabled ? Color.FromArgb(26, 28, 36) : Color.FromArgb(18, 19, 24);
        var borderCol = Checked ? Color.FromArgb(72, 56, 189, 248) : Color.FromArgb(39, 41, 53);

        using (var fill = new SolidBrush(bg))
        using (var pen = new Pen(borderCol, 1f))
        {
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }

        using (var titleFont = new Font("Segoe UI Semibold", 9.3f, FontStyle.Bold))
        using (var subFont = new Font("Segoe UI", 8f))
        using (var titleBrush = new SolidBrush(Color.FromArgb(248, 250, 252)))
        using (var subBrush = new SolidBrush(Color.FromArgb(148, 163, 184)))
        {
            g.DrawString(_title, titleFont, titleBrush, 16, 10);
            g.DrawString(_subtitle, subFont, subBrush, 16, 31);
        }

        // Pill toggle switch on right
        var pillRect = new Rectangle(Width - 58, (Height - 24) / 2, 42, 24);
        using var pillPath = Program.RoundedRect(pillRect, 12);
        using (var pillBrush = new SolidBrush(Checked ? Color.FromArgb(14, 165, 233) : Color.FromArgb(51, 55, 70)))
        {
            g.FillPath(pillBrush, pillPath);
        }

        int knobX = Checked ? pillRect.Right - 21 : pillRect.X + 3;
        using var knobBrush = new SolidBrush(Color.White);
        g.FillEllipse(knobBrush, knobX, pillRect.Y + 3, 18, 18);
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
        Font = new Font("Segoe UI Semibold", 10.2f, FontStyle.Bold);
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

        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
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

        var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        using var textBrush = new SolidBrush(Color.White);
        g.DrawString(Text, Font, textBrush, new RectangleF(0, 0, Width, Height), sf);
    }
}
