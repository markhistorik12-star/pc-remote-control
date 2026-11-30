using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;
using PCRemote.Agent.Services;
using QRCoder;

namespace PCRemote.Agent.Tray;

public class PairingForm : Form
{
    private readonly AgentConfigService _config;
    private readonly Bitmap _brandBitmap;
    private readonly ModernButton _copyBtn;
    private readonly ModernButton _regenBtn;
    private readonly ModernButton _folderBtn;
    private readonly ModernButton _updateBannerBtn;
    private readonly Action? _onOpenUpdate;
    private Bitmap? _qrBitmap;
    private string _currentIpPort = "";
    private string _currentToken = "";
    private string _spacedToken = "";
    private UpdateInfo? _availableUpdate;

    private static readonly Color BgCanvas = Color.FromArgb(9, 9, 11);        // #09090B
    private static readonly Color BgCard = Color.FromArgb(18, 19, 24);        // #121318
    private static readonly Color BorderSubtle = Color.FromArgb(39, 41, 53);  // #272935
    private static readonly Color TextPrimary = Color.FromArgb(248, 250, 252);
    private static readonly Color TextMuted = Color.FromArgb(148, 163, 184);
    private static readonly Color AccentSky = Color.FromArgb(56, 189, 248);

    public PairingForm(AgentConfigService config, Icon appIcon, Action? onOpenUpdate = null, UpdateInfo? availableUpdate = null)
    {
        _config = config;
        _onOpenUpdate = onOpenUpdate;
        _availableUpdate = availableUpdate;
        _brandBitmap = appIcon.ToBitmap();

        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw,
            true);

        AutoScaleMode = AutoScaleMode.None;
        Text = "PC Remote Hub";
        Icon = appIcon;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = true;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(640, 396);
        BackColor = BgCanvas;
        ForeColor = TextPrimary;
        Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);

        _copyBtn = new ModernButton
        {
            Text = "Copiar datos de conexión",
            IsPrimary = true,
            Bounds = new Rectangle(292, 248, 320, 44)
        };
        _copyBtn.Click += (_, _) =>
        {
            Clipboard.SetText($"IP: {_currentIpPort} | Token: {_currentToken}");
            _copyBtn.Text = "✓  ¡Copiado al portapapeles!";
            _copyBtn.UseSuccessTone = true;
            _copyBtn.Invalidate();
            var t = new System.Windows.Forms.Timer { Interval = 1800 };
            t.Tick += (_, _) =>
            {
                _copyBtn.Text = "Copiar datos de conexión";
                _copyBtn.UseSuccessTone = false;
                _copyBtn.Invalidate();
                t.Stop();
                t.Dispose();
            };
            t.Start();
        };

        _regenBtn = new ModernButton
        {
            Text = "Nuevo Token",
            IsPrimary = false,
            Bounds = new Rectangle(292, 302, 154, 40)
        };
        _regenBtn.Click += (_, _) =>
        {
            var confirm = MessageBox.Show(
                "¿Generar un nuevo código Token? Tendrás que volver a vincular tu teléfono.",
                "Regenerar Token",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);
            if (confirm == DialogResult.Yes)
            {
                _config.RegenerateToken();
                RefreshDisplay();
            }
        };

        _folderBtn = new ModernButton
        {
            Text = "Carpeta Recibidos",
            IsPrimary = false,
            Bounds = new Rectangle(458, 302, 154, 40)
        };
        _folderBtn.Click += (_, _) =>
        {
            try
            {
                var receivedDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "Downloads",
                    "PC Remote Hub");
                Directory.CreateDirectory(receivedDir);
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{receivedDir}\"",
                    UseShellExecute = true
                });
            }
            catch { }
        };

        _updateBannerBtn = new ModernButton
        {
            Text = _availableUpdate is { UpdateAvailable: true }
                ? $"↑  Nueva versión v{_availableUpdate.LatestVersion} disponible — Ver novedades"
                : "Buscar actualizaciones",
            IsPrimary = false,
            UseSuccessTone = _availableUpdate is { UpdateAvailable: true },
            Bounds = new Rectangle(292, 350, 320, 32),
            Font = new Font("Segoe UI Semibold", 8.5f, FontStyle.Bold)
        };
        _updateBannerBtn.Click += (_, _) => _onOpenUpdate?.Invoke();

        Controls.AddRange([_copyBtn, _regenBtn, _folderBtn, _updateBannerBtn]);
        RefreshDisplay();
    }

    public void SetAvailableUpdate(UpdateInfo? info)
    {
        _availableUpdate = info;
        if (info is { UpdateAvailable: true })
        {
            _updateBannerBtn.Text = $"↑  Nueva versión v{info.LatestVersion} disponible — Ver novedades";
            _updateBannerBtn.UseSuccessTone = true;
        }
        else
        {
            _updateBannerBtn.Text = "Buscar actualizaciones";
            _updateBannerBtn.UseSuccessTone = false;
        }
        _updateBannerBtn.Invalidate();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        AppIconFactory.ApplyDarkTitleBar(Handle);
    }

    public void RefreshDisplay()
    {
        var ip = AgentConfigService.GetPrimaryLanIp();
        var port = _config.GetPort();
        var token = _config.GetToken();
        var host = Uri.EscapeDataString(Environment.MachineName);

        _currentIpPort = $"{ip}:{port}";
        _currentToken = token;
        _spacedToken = string.Join(" ", token.ToCharArray());

        var payload = $"pcremote://pair?ip={ip}&port={port}&token={token}&name={host}";
        using var qrGen = new QRCodeGenerator();
        using var qrData = qrGen.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
        using var qrCode = new QRCode(qrData);

        var oldQr = _qrBitmap;
        _qrBitmap = qrCode.GetGraphic(10, Color.FromArgb(9, 9, 11), Color.White, false);
        oldQr?.Dispose();

        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        // Subtle ambient top-left glow
        using (var glowPath = new GraphicsPath())
        {
            glowPath.AddEllipse(-80, -120, 420, 260);
            using var pgb = new PathGradientBrush(glowPath)
            {
                CenterColor = Color.FromArgb(34, 59, 130, 246),
                SurroundColors = [Color.FromArgb(0, 9, 9, 11)]
            };
            g.FillPath(pgb, glowPath);
        }

        // Header divider
        using (var sepPen = new Pen(Color.FromArgb(26, 28, 36), 1f))
        {
            g.DrawLine(sepPen, 28, 76, ClientSize.Width - 28, 76);
        }

        // Brand Icon + Title + Version pill
        g.DrawImage(_brandBitmap, new Rectangle(28, 20, 38, 38));

        using (var titleFont = new Font("Segoe UI Semibold", 14f, FontStyle.Bold))
        using (var whiteBrush = new SolidBrush(TextPrimary))
        {
            var titleText = "PC Remote Hub";
            g.DrawString(titleText, titleFont, whiteBrush, 76, 17);
            var titleSize = g.MeasureString(titleText, titleFont);

            // Dynamic version badge next to title
            var verLabel = $"v{UpdateService.CurrentVersion}";
            using var verFont = new Font("Segoe UI Semibold", 7.8f, FontStyle.Bold);
            var verWidth = Math.Max(46, (int)Math.Ceiling(g.MeasureString(verLabel, verFont).Width) + 14);
            var verRect = new Rectangle(76 + (int)titleSize.Width + 6, 21, verWidth, 20);
            using var verPath = AppIconFactory.RoundedRect(verRect, 10);
            using var verFill = new SolidBrush(Color.FromArgb(28, 56, 189, 248));
            using var verBorder = new Pen(Color.FromArgb(72, 56, 189, 248), 1f);
            using var verBrush = new SolidBrush(Color.FromArgb(125, 211, 252));
            g.FillPath(verFill, verPath);
            g.DrawPath(verBorder, verPath);
            var sfCenter = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(verLabel, verFont, verBrush, verRect, sfCenter);
        }

        using (var subFont = new Font("Segoe UI", 8.5f))
        using (var subBrush = new SolidBrush(TextMuted))
        {
            g.DrawString("Agente de escritorio • Red local segura", subFont, subBrush, 77, 44);
        }

        // Right-aligned live status pill
        var statusText = $"●  En línea  ·  {Environment.MachineName}";
        using (var pillFont = new Font("Segoe UI Semibold", 8.2f, FontStyle.Bold))
        {
            var maxPillW = 240;
            var measured = g.MeasureString(statusText, pillFont);
            int pillW = Math.Min(maxPillW, (int)measured.Width + 20);
            var pillRect = new Rectangle(ClientSize.Width - 28 - pillW, 27, pillW, 26);

            using var pillPath = AppIconFactory.RoundedRect(pillRect, 13);
            using var pillFill = new SolidBrush(Color.FromArgb(24, 16, 185, 129));
            using var pillBorder = new Pen(Color.FromArgb(75, 16, 185, 129), 1f);
            using var pillTextBrush = new SolidBrush(Color.FromArgb(110, 231, 183));
            g.FillPath(pillFill, pillPath);
            g.DrawPath(pillBorder, pillPath);

            var sfPill = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
            g.DrawString(statusText, pillFont, pillTextBrush, new RectangleF(pillRect.X + 8, pillRect.Y, pillRect.Width - 16, pillRect.Height), sfPill);
        }

        // Left Column: QR Hero Card
        var qrPanel = new Rectangle(28, 94, 244, 274);
        using (var panelPath = AppIconFactory.RoundedRect(qrPanel, 18))
        using (var panelFill = new SolidBrush(BgCard))
        using (var panelBorder = new Pen(BorderSubtle, 1f))
        {
            g.FillPath(panelFill, panelPath);
            g.DrawPath(panelBorder, panelPath);
        }

        // Rounded white QR tile inside the hero card
        var qrWhiteRect = new Rectangle(qrPanel.X + 20, qrPanel.Y + 18, 204, 204);
        using (var qrTilePath = AppIconFactory.RoundedRect(qrWhiteRect, 16))
        using (var whiteBrush = new SolidBrush(Color.White))
        {
            g.FillPath(whiteBrush, qrTilePath);
        }

        if (_qrBitmap != null)
        {
            var prevInterp = g.InterpolationMode;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(_qrBitmap, new Rectangle(qrWhiteRect.X + 12, qrWhiteRect.Y + 12, 180, 180));
            g.InterpolationMode = prevInterp;
        }

        using (var hintFont = new Font("Segoe UI", 8.3f))
        using (var hintBrush = new SolidBrush(TextMuted))
        {
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(
                "Escanea desde la app Android",
                hintFont,
                hintBrush,
                new RectangleF(qrPanel.X + 10, qrWhiteRect.Bottom + 8, qrPanel.Width - 20, 34),
                sf);
        }

        // Right Column: Stacked Connection Info Cards
        DrawInfoCard(g, new Rectangle(292, 94, 320, 68), "DIRECCIÓN IP / PUERTO (WIFI)", _currentIpPort, TextPrimary, 12.5f);
        DrawInfoCard(g, new Rectangle(292, 170, 320, 68), "TOKEN DE VINCULACIÓN", _spacedToken, AccentSky, 15f);
    }

    private static void DrawInfoCard(Graphics g, Rectangle rect, string label, string value, Color valueColor, float fontSize)
    {
        using var path = AppIconFactory.RoundedRect(rect, 14);
        using var fill = new SolidBrush(BgCard);
        using var border = new Pen(BorderSubtle, 1f);
        g.FillPath(fill, path);
        g.DrawPath(border, path);

        using var labelFont = new Font("Segoe UI Semibold", 7.4f, FontStyle.Bold);
        using var labelBrush = new SolidBrush(Color.FromArgb(113, 128, 150));
        g.DrawString(label, labelFont, labelBrush, rect.X + 16, rect.Y + 11);

        using var valFont = new Font("Consolas", fontSize, FontStyle.Bold);
        using var valBrush = new SolidBrush(valueColor);
        var sf = new StringFormat
        {
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };
        g.DrawString(value, valFont, valBrush, new RectangleF(rect.X + 15, rect.Y + 31, rect.Width - 30, 28), sf);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _qrBitmap?.Dispose();
            _brandBitmap.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class ModernButton : Control
{
    public bool IsPrimary { get; set; }
    public bool UseSuccessTone { get; set; }
    private bool _hovered;
    private bool _pressed;

    public ModernButton()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.SupportsTransparentBackColor,
            true);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        Font = new Font("Segoe UI Semibold", 9.4f, FontStyle.Bold);
    }

    protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hovered = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { _pressed = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _pressed = false; Invalidate(); base.OnMouseUp(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        using var path = AppIconFactory.RoundedRect(rect, 11);

        if (UseSuccessTone)
        {
            using var brush = new LinearGradientBrush(rect, Color.FromArgb(16, 185, 129), Color.FromArgb(5, 150, 105), 0f);
            g.FillPath(brush, path);
        }
        else if (IsPrimary)
        {
            var c1 = _pressed ? Color.FromArgb(29, 78, 216) : _hovered ? Color.FromArgb(59, 130, 246) : Color.FromArgb(37, 99, 235);
            var c2 = _pressed ? Color.FromArgb(8, 145, 178) : _hovered ? Color.FromArgb(34, 211, 238) : Color.FromArgb(6, 182, 212);
            using var brush = new LinearGradientBrush(rect, c1, c2, 0f);
            g.FillPath(brush, path);
        }
        else
        {
            var bg = _pressed ? Color.FromArgb(15, 16, 21) : _hovered ? Color.FromArgb(30, 33, 44) : Color.FromArgb(18, 19, 24);
            var bd = _hovered ? Color.FromArgb(71, 85, 105) : Color.FromArgb(39, 41, 53);
            using var brush = new SolidBrush(bg);
            using var pen = new Pen(bd, 1f);
            g.FillPath(brush, path);
            g.DrawPath(pen, path);
        }

        var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        using var textBrush = new SolidBrush(Color.White);
        g.DrawString(Text, Font, textBrush, new RectangleF(0, 0, Width, Height), sf);
    }
}
