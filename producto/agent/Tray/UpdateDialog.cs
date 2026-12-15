using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;
using PCRemote.Agent.Services;

namespace PCRemote.Agent.Tray;

public sealed class UpdateDialog : Form
{
    // Dimensiones lógicas (96 DPI). Todo se escala uniformemente con UiScale.
    internal const int LogicalWidth = 496;
    internal const int LogicalHeight = 468;

    private readonly UpdateInfo _info;
    private readonly Action _onWillRestart;
    private readonly TextBox _notesBox;
    private readonly ModernButton _updateBtn;
    private readonly ModernButton _laterBtn;
    private CancellationTokenSource? _cts;
    private bool _downloading;
    private int _progress;
    private string _statusText = "Descarga directa y segura desde GitHub Releases";

    private static readonly Color BgCanvas = Color.FromArgb(9, 9, 11);
    private static readonly Color BgCard = Color.FromArgb(18, 19, 24);
    private static readonly Color BorderSubtle = Color.FromArgb(39, 41, 53);
    private static readonly Color TextPrimary = Color.FromArgb(248, 250, 252);
    private static readonly Color TextMuted = Color.FromArgb(148, 163, 184);

    public UpdateDialog(UpdateInfo info, Icon appIcon, Action onWillRestart)
    {
        _info = info;
        _onWillRestart = onWillRestart;

        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw,
            true);

        AutoScaleMode = AutoScaleMode.None;
        Text = $"Actualización disponible — v{info.LatestVersion}";
        Icon = appIcon;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = UiScale.Sz(LogicalWidth, LogicalHeight);
        BackColor = BgCanvas;
        ForeColor = TextPrimary;

        _notesBox = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            BorderStyle = BorderStyle.None,
            ScrollBars = ScrollBars.Vertical,
            BackColor = BgCard,
            ForeColor = Color.FromArgb(226, 232, 240),
            Font = new Font("Segoe UI", 9.2f * (96f / 72f) * UiScale.S, FontStyle.Regular, GraphicsUnit.Pixel),
            Text = info.ReleaseNotes,
            Bounds = UiScale.R(40, 146, 416, 206),
            TabStop = false
        };

        _updateBtn = new ModernButton
        {
            Text = $"Actualizar ahora (v{info.LatestVersion})",
            IsPrimary = true,
            Bounds = UiScale.R(28, 404, 286, 44)
        };
        _updateBtn.Click += OnUpdateClick;

        _laterBtn = new ModernButton
        {
            Text = "Más tarde",
            IsPrimary = false,
            Bounds = UiScale.R(326, 404, 142, 44)
        };
        _laterBtn.Click += (_, _) =>
        {
            if (_downloading)
            {
                try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
            }
            if (!IsDisposed && !Disposing)
            {
                Close();
            }
        };

        Controls.AddRange([_notesBox, _updateBtn, _laterBtn]);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        AppIconFactory.ApplyDarkTitleBar(Handle);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        UiScale.Apply(g);

        // Ambient emerald/sky glow
        using (var glowPath = new GraphicsPath())
        {
            glowPath.AddEllipse(-60, -110, 420, 240);
            using var pgb = new PathGradientBrush(glowPath)
            {
                CenterColor = Color.FromArgb(40, 16, 185, 129),
                SurroundColors = [Color.FromArgb(0, 9, 9, 11)]
            };
            g.FillPath(pgb, glowPath);
        }

        // Top badge: "NUEVA ACTUALIZACIÓN"
        var badgeRect = new Rectangle(28, 22, 164, 24);
        using (var bPath = AppIconFactory.RoundedRect(badgeRect, 12))
        using (var bFill = new SolidBrush(Color.FromArgb(28, 16, 185, 129)))
        using (var bPen = new Pen(Color.FromArgb(80, 16, 185, 129), 1f))
        using (var bFont = UiScale.Font("Segoe UI Semibold", 7.6f, FontStyle.Bold))
        using (var bText = new SolidBrush(Color.FromArgb(110, 231, 183)))
        using (var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        {
            g.FillPath(bFill, bPath);
            g.DrawPath(bPen, bPath);
            g.DrawString("●  NUEVA ACTUALIZACIÓN", bFont, bText, badgeRect, sfC);
        }

        // Version transition pill on right: v1.7.0 -> v1.8.0
        var verText = $"v{_info.CurrentVersion}  →  v{_info.LatestVersion}";
        using (var vFont = UiScale.Font("Consolas", 8.8f, FontStyle.Bold))
        {
            var sz = g.MeasureString(verText, vFont);
            int w = (int)Math.Ceiling(sz.Width) + 20;
            var vRect = new Rectangle(LogicalWidth - 28 - w, 22, w, 24);
            using var vPath = AppIconFactory.RoundedRect(vRect, 12);
            using var vFill = new SolidBrush(Color.FromArgb(28, 56, 189, 248));
            using var vPen = new Pen(Color.FromArgb(75, 56, 189, 248), 1f);
            using var vBrush = new SolidBrush(Color.FromArgb(125, 211, 252));
            using var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.FillPath(vFill, vPath);
            g.DrawPath(vPen, vPath);
            g.DrawString(verText, vFont, vBrush, vRect, sfC);
        }

        // Title & subtitle
        using (var tFont = UiScale.Font("Segoe UI Semibold", 15f, FontStyle.Bold))
        using (var tBrush = new SolidBrush(TextPrimary))
        using (var sfEllipsis = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
        {
            g.DrawString(_info.Title, tFont, tBrush, new RectangleF(28, 56, LogicalWidth - 56, 30), sfEllipsis);
        }

        using (var sFont = UiScale.Font("Segoe UI", 8.8f))
        using (var sBrush = new SolidBrush(TextMuted))
        {
            g.DrawString("Qué se implementó y parchó en Windows (.exe):", sFont, sBrush, 28, 88);
        }

        // Changelog card container around _notesBox
        var cardRect = new Rectangle(28, 114, 440, 252);
        using (var cPath = AppIconFactory.RoundedRect(cardRect, 14))
        using (var cFill = new SolidBrush(BgCard))
        using (var cBorder = new Pen(BorderSubtle, 1f))
        {
            g.FillPath(cFill, cPath);
            g.DrawPath(cBorder, cPath);
        }

        using (var hdrFont = UiScale.Font("Segoe UI Semibold", 7.6f, FontStyle.Bold))
        using (var hdrBrush = new SolidBrush(Color.FromArgb(113, 128, 150)))
        {
            g.DrawString("NOVEDADES WINDOWS (.EXE)", hdrFont, hdrBrush, cardRect.X + 14, cardRect.Y + 12);
        }

        // Status line & progress bar
        using (var stFont = UiScale.Font("Segoe UI", 8.4f))
        using (var stBrush = new SolidBrush(_downloading ? Color.FromArgb(56, 189, 248) : Color.FromArgb(113, 128, 150)))
        using (var sfStatus = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
        {
            float statusW = _downloading ? 386f : 436f;
            g.DrawString(_statusText, stFont, stBrush, new RectangleF(30, 375, statusW, 18), sfStatus);
        }

        if (_downloading)
        {
            using var pFont = UiScale.Font("Consolas", 8.4f, FontStyle.Bold);
            using var pBrush = new SolidBrush(Color.FromArgb(125, 211, 252));
            using var sfR = new StringFormat { Alignment = StringAlignment.Far };
            g.DrawString($"{_progress}%", pFont, pBrush, new RectangleF(30, 375, 436, 16), sfR);

            var barBg = new Rectangle(28, 394, 440, 5);
            using var bgPath = AppIconFactory.RoundedRect(barBg, 2);
            using var bgBrush = new SolidBrush(Color.FromArgb(30, 33, 44));
            g.FillPath(bgBrush, bgPath);

            int fillW = (int)(440 * (_progress / 100.0));
            if (fillW > 6)
            {
                var barFg = new Rectangle(28, 394, fillW, 5);
                using var fgPath = AppIconFactory.RoundedRect(barFg, 2);
                using var fgBrush = new LinearGradientBrush(barFg, Color.FromArgb(37, 99, 235), Color.FromArgb(16, 185, 129), 0f);
                g.FillPath(fgBrush, fgPath);
            }
        }
    }

    private async void OnUpdateClick(object? sender, EventArgs e)
    {
        if (_downloading) return;

        if (string.IsNullOrWhiteSpace(_info.InstallerDownloadUrl))
        {
            try
            {
                var safePageUrl = UpdateService.SanitizeReleasePageUrl(_info.HtmlUrl);
                Process.Start(new ProcessStartInfo { FileName = safePageUrl, UseShellExecute = true });
            }
            catch { }
            Close();
            return;
        }

        _downloading = true;
        _progress = 0;
        _statusText = "Descargando instalador oficial...";
        _updateBtn.Enabled = false;
        _updateBtn.Text = "Descargando...";
        _laterBtn.Text = "Cancelar";
        Invalidate();

        Interlocked.Exchange(ref _cts, null)?.Dispose();
        var cts = new CancellationTokenSource();
        _cts = cts;
        var reporter = new Progress<int>(pct =>
        {
            if (IsDisposed || Disposing) return;
            _progress = pct;
            _statusText = pct < 100 ? $"Descargando PCRemote-Setup.exe..." : "Iniciando instalador...";
            Invalidate();
        });

        var (ok, msg) = await UpdateService.DownloadAndLaunchInstallerAsync(_info, reporter, cts.Token);
        if (IsDisposed || Disposing) return;

        if (ok)
        {
            _updateBtn.UseSuccessTone = true;
            _updateBtn.Text = "✓  Instalando...";
            _statusText = msg;
            Invalidate();
            await Task.Delay(700);
            if (IsDisposed || Disposing) return;
            _onWillRestart();
            if (!IsDisposed && !Disposing)
            {
                Close();
            }
        }
        else
        {
            _downloading = false;
            _updateBtn.Enabled = true;
            _updateBtn.Text = "Reintentar descarga";
            _laterBtn.Text = "Cerrar";
            _statusText = msg;
            Invalidate();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            var cts = Interlocked.Exchange(ref _cts, null);
            if (cts != null)
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
                cts.Dispose();
            }
        }
        base.Dispose(disposing);
    }
}
