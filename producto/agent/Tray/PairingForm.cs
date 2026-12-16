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
    // Dimensiones lógicas (96 DPI). Todo se escala con UiScale.
    private const int FormW = 680;
    private const int FormH = 478;
    private const int Pad = 32;
    private const int Gap = 12;

    private readonly AgentConfigService _config;
    private readonly string _certFingerprint;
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
    private bool _isServerOnline;
    private string? _serverErrorMessage;

    private static readonly Color BgCanvas = Color.FromArgb(9, 9, 11);        // #09090B
    private static readonly Color BgCard = Color.FromArgb(18, 19, 24);        // #121318
    private static readonly Color BorderSubtle = Color.FromArgb(39, 41, 53);  // #272935
    private static readonly Color TextPrimary = Color.FromArgb(248, 250, 252);
    private static readonly Color TextMuted = Color.FromArgb(148, 163, 184);
    private static readonly Color AccentSky = Color.FromArgb(56, 189, 248);
    private static readonly Color ErrorText = Color.FromArgb(252, 165, 165);

    public bool IsServerOnline => _isServerOnline;

    public string StatusBadgeText => _isServerOnline
        ? $"●  En línea  ·  {Environment.MachineName}"
        : $"●  Error puerto {_config.GetPort()}  ·  Sin conexión";

    public PairingForm(
        AgentConfigService config,
        Icon appIcon,
        string certFingerprint = "",
        Action? onOpenUpdate = null,
        UpdateInfo? availableUpdate = null,
        bool isServerOnline = true,
        string? serverErrorMessage = null)
    {
        _config = config;
        _certFingerprint = certFingerprint;
        _onOpenUpdate = onOpenUpdate;
        _availableUpdate = availableUpdate;
        _isServerOnline = isServerOnline;
        _serverErrorMessage = serverErrorMessage;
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
        ClientSize = UiScale.Sz(FormW, FormH);
        BackColor = BgCanvas;
        ForeColor = TextPrimary;

        // Columna derecha
        const int rightX = Pad + 252 + 20;               // 304
        const int rightW = FormW - Pad - rightX;         // 344
        const int halfW = (rightW - Gap) / 2;               // 166

        _copyBtn = new ModernButton
        {
            Text = "Copiar datos de conexión",
            IsPrimary = true,
            Bounds = UiScale.R(rightX, 296, rightW, 46)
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
            Text = "Nuevo token",
            IsPrimary = false,
            Bounds = UiScale.R(rightX, 296 + 46 + Gap, halfW, 42)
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
            Text = "Carpeta recibidos",
            IsPrimary = false,
            Bounds = UiScale.R(rightX + halfW + Gap, 296 + 46 + Gap, halfW, 42)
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
            Bounds = UiScale.R(rightX, 296 + 46 + Gap + 42 + Gap, rightW, 38),
            Font = UiScale.Font("Segoe UI Semibold", 8.8f, FontStyle.Bold)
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

    public void SetServerStatus(bool isOnline, string? errorMessage = null)
    {
        _isServerOnline = isOnline;
        _serverErrorMessage = errorMessage;
        Invalidate();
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

        var fpParam = string.IsNullOrWhiteSpace(_certFingerprint) ? "" : $"&fp={Uri.EscapeDataString(_certFingerprint)}";
        var payload = $"pcremote://pair?ip={ip}&port={port}&token={token}&name={host}{fpParam}";
        using var qrGen = new QRCodeGenerator();
        using var qrData = qrGen.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
        using var qrCode = new QRCode(qrData);

        var coreModules = Math.Max(21, qrData.ModuleMatrix.Count - 8);
        var pixelsPerModule = Math.Max(3, 184 / coreModules);

        var oldQr = _qrBitmap;
        _qrBitmap = qrCode.GetGraphic(pixelsPerModule, Color.FromArgb(9, 9, 11), Color.White, drawQuietZones: false);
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
        UiScale.Apply(g); // a partir de aquí todo en píxeles lógicos

        const int rightX = Pad + 252 + 20;
        const int rightW = FormW - Pad - rightX;

        // Brillo ambiental
        using (var glowPath = new GraphicsPath())
        {
            glowPath.AddEllipse(-80, -120, 440, 260);
            using var pgb = new PathGradientBrush(glowPath)
            {
                CenterColor = Color.FromArgb(34, 59, 130, 246),
                SurroundColors = [Color.FromArgb(0, 9, 9, 11)]
            };
            g.FillPath(pgb, glowPath);
        }

        // Separador del encabezado
        using (var sepPen = new Pen(Color.FromArgb(30, 32, 42), 1f))
        {
            g.DrawLine(sepPen, Pad, 84, FormW - Pad, 84);
        }

        // Ícono + título + badge de versión
        g.DrawImage(_brandBitmap, new Rectangle(Pad, 22, 42, 42));

        int textX = Pad + 42 + 14; // 88
        using (var titleFont = UiScale.Font("Segoe UI Semibold", 14f, FontStyle.Bold))
        using (var whiteBrush = new SolidBrush(TextPrimary))
        using (var nowrap = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap })
        {
            var titleText = "PC Remote Hub";
            g.DrawString(titleText, titleFont, whiteBrush, textX, 20, nowrap);
            var titleW = g.MeasureString(titleText, titleFont, PointF.Empty, nowrap).Width;

            var verLabel = $"v{UpdateService.CurrentVersion}";
            using var verFont = UiScale.Font("Segoe UI Semibold", 8f, FontStyle.Bold);
            var verTextW = g.MeasureString(verLabel, verFont, PointF.Empty, nowrap).Width;
            var verWidth = (int)Math.Ceiling(verTextW) + 18;
            var verRect = new Rectangle(textX + (int)Math.Ceiling(titleW) + 10, 24, verWidth, 22);
            using var verPath = AppIconFactory.RoundedRect(verRect, 11);
            using var verFill = new SolidBrush(Color.FromArgb(28, 56, 189, 248));
            using var verBorder = new Pen(Color.FromArgb(72, 56, 189, 248), 1f);
            using var verBrush = new SolidBrush(Color.FromArgb(125, 211, 252));
            g.FillPath(verFill, verPath);
            g.DrawPath(verBorder, verPath);
            using var sfCenter = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            g.DrawString(verLabel, verFont, verBrush, verRect, sfCenter);
        }

        using (var subFont = UiScale.Font("Segoe UI", 8.8f))
        using (var subBrush = new SolidBrush(_isServerOnline ? TextMuted : ErrorText))
        using (var nowrap = new StringFormat { FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter })
        {
            var subtitle = _isServerOnline
                ? "Agente de escritorio • Red local segura"
                : (_serverErrorMessage ?? $"No se pudo abrir el puerto TCP {_config.GetPort()}");
            g.DrawString(subtitle, subFont, subBrush,
                new RectangleF(textX, 49, 310, 20), nowrap);
        }

        // Píldora de estado (alineada a la derecha)
        var statusText = StatusBadgeText;
        using (var pillFont = UiScale.Font("Segoe UI Semibold", 8.4f, FontStyle.Bold))
        using (var nowrap = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap })
        {
            int maxPillW = 240;
            var measured = g.MeasureString(statusText, pillFont, PointF.Empty, nowrap).Width;
            int pillW = Math.Min(maxPillW, (int)Math.Ceiling(measured) + 32);
            var pillRect = new Rectangle(FormW - Pad - pillW, 27, pillW, 30);

            using var pillPath = AppIconFactory.RoundedRect(pillRect, 15);
            using var pillFill = new SolidBrush(_isServerOnline
                ? Color.FromArgb(24, 16, 185, 129)
                : Color.FromArgb(32, 239, 68, 68));
            using var pillBorder = new Pen(_isServerOnline
                ? Color.FromArgb(75, 16, 185, 129)
                : Color.FromArgb(96, 239, 68, 68), 1f);
            using var pillTextBrush = new SolidBrush(_isServerOnline
                ? Color.FromArgb(110, 231, 183)
                : ErrorText);
            g.FillPath(pillFill, pillPath);
            g.DrawPath(pillBorder, pillPath);

            using var sfPill = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
            g.DrawString(statusText, pillFont, pillTextBrush,
                new RectangleF(pillRect.X + 12, pillRect.Y, pillRect.Width - 24, pillRect.Height), sfPill);
        }

        // Columna izquierda: tarjeta del QR
        var qrPanel = new Rectangle(Pad, 104, 252, 342);
        using (var panelPath = AppIconFactory.RoundedRect(qrPanel, 18))
        using (var panelFill = new SolidBrush(BgCard))
        using (var panelBorder = new Pen(BorderSubtle, 1f))
        {
            g.FillPath(panelFill, panelPath);
            g.DrawPath(panelBorder, panelPath);
        }

        var qrWhiteRect = new Rectangle(qrPanel.X + 22, qrPanel.Y + 22, 208, 208);
        using (var qrTilePath = AppIconFactory.RoundedRect(qrWhiteRect, 16))
        using (var whiteBrush = new SolidBrush(Color.White))
        {
            g.FillPath(whiteBrush, qrTilePath);
        }

        if (_qrBitmap != null)
        {
            var prevInterp = g.InterpolationMode;
            var prevPixel = g.PixelOffsetMode;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            var drawW = Math.Min(192, _qrBitmap.Width);
            var drawH = Math.Min(192, _qrBitmap.Height);
            var drawX = qrWhiteRect.X + (qrWhiteRect.Width - drawW) / 2;
            var drawY = qrWhiteRect.Y + (qrWhiteRect.Height - drawH) / 2;
            g.DrawImage(_qrBitmap, new Rectangle(drawX, drawY, drawW, drawH));
            g.InterpolationMode = prevInterp;
            g.PixelOffsetMode = prevPixel;
        }

        using (var hintFont = UiScale.Font("Segoe UI", 8.8f))
        using (var hintBrush = new SolidBrush(_isServerOnline ? TextMuted : ErrorText))
        using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        {
            var qrHint = _isServerOnline
                ? "Escanea este código desde\nla app Android"
                : $"Servidor detenido (puerto {_config.GetPort()})\nLibera el puerto y reinicia la app";
            g.DrawString(
                qrHint,
                hintFont,
                hintBrush,
                new RectangleF(qrPanel.X + 12, qrWhiteRect.Bottom + 10, qrPanel.Width - 24, qrPanel.Bottom - qrWhiteRect.Bottom - 22),
                sf);
        }

        // Columna derecha: tarjetas de conexión
        DrawInfoCard(g, new Rectangle(rightX, 104, rightW, 84), "DIRECCIÓN IP / PUERTO (WI-FI)", _currentIpPort, TextPrimary, 14f);
        DrawInfoCard(g, new Rectangle(rightX, 104 + 84 + Gap, rightW, 84), "TOKEN DE VINCULACIÓN", _spacedToken, AccentSky, 17f);
    }

    private static void DrawInfoCard(Graphics g, Rectangle rect, string label, string value, Color valueColor, float fontSize)
    {
        using var path = AppIconFactory.RoundedRect(rect, 14);
        using var fill = new SolidBrush(BgCard);
        using var border = new Pen(BorderSubtle, 1f);
        g.FillPath(fill, path);
        g.DrawPath(border, path);

        using var nowrap = new StringFormat
        {
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };

        using var labelFont = UiScale.Font("Segoe UI Semibold", 7.8f, FontStyle.Bold);
        using var labelBrush = new SolidBrush(Color.FromArgb(113, 128, 150));
        g.DrawString(label, labelFont, labelBrush, new RectangleF(rect.X + 18, rect.Y + 14, rect.Width - 36, 16), nowrap);

        using var valFont = UiScale.Font("Consolas", fontSize, FontStyle.Bold);
        using var valBrush = new SolidBrush(valueColor);
        g.DrawString(value, valFont, valBrush, new RectangleF(rect.X + 17, rect.Y + 36, rect.Width - 34, 36), nowrap);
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
        Font = UiScale.Font("Segoe UI Semibold", 9.6f, FontStyle.Bold);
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
        UiScale.Apply(g);

        float lw = Width / UiScale.S;
        float lh = Height / UiScale.S;
        var rect = new Rectangle(0, 0, (int)lw - 1, (int)lh - 1);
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
