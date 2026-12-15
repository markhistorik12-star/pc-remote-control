using System.Drawing;
using System.Windows.Forms;
using PCRemote.Agent.Services;

namespace PCRemote.Agent.Tray;

public class TrayApplicationContext : ApplicationContext
{
    private readonly AgentConfigService _config;
    private readonly string _certFingerprint;
    private readonly Icon _appIcon;
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly Font _boldMenuFont;
    private readonly ToolStripMenuItem _autoStartItem;
    private readonly ToolStripMenuItem _updateItem;
    private readonly SynchronizationContext _uiContext;
    private readonly CancellationToken _shutdownToken;
    private PairingForm? _pairingForm;
    private UpdateDialog? _updateDialog;
    private UpdateInfo? _latestUpdate;
    private string? _lastNotifiedVersion;
    private readonly bool _isServerOnline;
    private readonly string? _serverErrorMessage;
    private readonly Action _onShutdownRequested;

    public TrayApplicationContext(
        AgentConfigService config,
        string certFingerprint,
        EventWaitHandle showEvent,
        CancellationToken shutdownToken,
        bool showOnStartup,
        Action onShutdownRequested,
        bool isServerOnline = true,
        string? serverErrorMessage = null)
    {
        _config = config;
        _certFingerprint = certFingerprint;
        _shutdownToken = shutdownToken;
        _onShutdownRequested = onShutdownRequested;
        _isServerOnline = isServerOnline;
        _serverErrorMessage = serverErrorMessage;
        _uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _appIcon = AppIconFactory.CreateTrayIcon();

        _menu = new ContextMenuStrip();
        _boldMenuFont = new Font(_menu.Font, FontStyle.Bold);

        var pairItem = new ToolStripMenuItem("Vincular teléfono (Mostrar QR)")
        {
            Font = _boldMenuFont
        };
        pairItem.Click += (_, _) => ShowPairingWindow();

        _updateItem = new ToolStripMenuItem("Buscar actualizaciones...");
        _updateItem.Click += (_, _) => _ = CheckForUpdatesInteractiveAsync();

        _autoStartItem = new ToolStripMenuItem("Iniciar automáticamente con Windows")
        {
            Checked = AgentConfigService.IsAutoStartEnabled(),
            CheckOnClick = false
        };
        _autoStartItem.Click += (_, _) =>
        {
            var next = !AgentConfigService.IsAutoStartEnabled();
            AgentConfigService.SetAutoStart(next);
            _autoStartItem.Checked = AgentConfigService.IsAutoStartEnabled();
        };

        var exitItem = new ToolStripMenuItem("Salir de PC Remote Hub");
        exitItem.Click += (_, _) => ExitCleanly();

        _menu.Items.Add(pairItem);
        _menu.Items.Add(_updateItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_autoStartItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = _appIcon,
            Text = _isServerOnline
                ? $"PC Remote Hub v{UpdateService.CurrentVersion} ({AgentConfigService.GetPrimaryLanIp()}:{_config.GetPort()})"
                : $"PC Remote Hub v{UpdateService.CurrentVersion} — Error puerto {_config.GetPort()}",
            ContextMenuStrip = _menu,
            Visible = true
        };
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                ShowPairingWindow();
            }
        };
        _notifyIcon.BalloonTipClicked += (_, _) =>
        {
            if (!_isServerOnline)
            {
                ShowPairingWindow();
            }
            else if (_latestUpdate is { UpdateAvailable: true })
            {
                ShowUpdateDialog(_latestUpdate);
            }
        };

        // Listen for second-instance signal to pop open the QR window
        _ = Task.Run(() =>
        {
            var handles = new WaitHandle[] { showEvent, shutdownToken.WaitHandle };
            while (!shutdownToken.IsCancellationRequested)
            {
                var idx = WaitHandle.WaitAny(handles);
                if (idx == 0 && !shutdownToken.IsCancellationRequested)
                {
                    _uiContext.Post(_ => ShowPairingWindow(), null);
                }
                else
                {
                    break;
                }
            }
        });

        // Background auto-update check (5s after launch, then every 6 hours)
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), shutdownToken);
                while (!shutdownToken.IsCancellationRequested)
                {
                    var info = await UpdateService.CheckForUpdateAsync(shutdownToken);
                    if (info is { UpdateAvailable: true })
                    {
                        _uiContext.Post(_ => HandleBackgroundUpdateFound(info), null);
                    }
                    await Task.Delay(TimeSpan.FromHours(6), shutdownToken);
                }
            }
            catch (OperationCanceledException)
            {
                // Shutdown
            }
            catch
            {
                // Ignore transient network failures
            }
        });

        if (!_isServerOnline)
        {
            _uiContext.Post(_ =>
            {
                _notifyIcon.ShowBalloonTip(
                    10000,
                    $"PC Remote Hub — Error en puerto {_config.GetPort()}",
                    _serverErrorMessage ?? $"No se pudo iniciar el servidor en el puerto {_config.GetPort()}.",
                    ToolTipIcon.Error);
            }, null);
        }

        if (showOnStartup)
        {
            _uiContext.Post(_ => ShowPairingWindow(), null);
        }
    }

    private void HandleBackgroundUpdateFound(UpdateInfo info)
    {
        _latestUpdate = info;
        _updateItem.Text = $"Actualizar a v{info.LatestVersion}...";
        _pairingForm?.SetAvailableUpdate(info);

        if (!string.Equals(_lastNotifiedVersion, info.LatestVersion, StringComparison.OrdinalIgnoreCase))
        {
            _lastNotifiedVersion = info.LatestVersion;
            _notifyIcon.ShowBalloonTip(
                8000,
                $"PC Remote Hub v{info.LatestVersion} disponible",
                "Haz clic aquí para ver las novedades y actualizar automáticamente.",
                ToolTipIcon.Info);
        }
    }

    private async Task CheckForUpdatesInteractiveAsync()
    {
        if (_latestUpdate is { UpdateAvailable: true })
        {
            ShowUpdateDialog(_latestUpdate);
            return;
        }

        var info = await UpdateService.CheckForUpdateAsync(_shutdownToken);
        _uiContext.Post(_ =>
        {
            if (info is null)
            {
                MessageBox.Show(
                    "No se pudo conectar con GitHub para buscar actualizaciones. Verifica tu conexión a Internet.",
                    "Buscar actualizaciones",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }

            if (info.UpdateAvailable)
            {
                _latestUpdate = info;
                _updateItem.Text = $"Actualizar a v{info.LatestVersion}...";
                _pairingForm?.SetAvailableUpdate(info);
                ShowUpdateDialog(info);
            }
            else
            {
                MessageBox.Show(
                    $"Ya tienes la última versión instalada (v{info.CurrentVersion}).",
                    "PC Remote Hub actualizado",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
        }, null);
    }

    public void ShowUpdateDialog(UpdateInfo info)
    {
        if (_updateDialog != null && !_updateDialog.IsDisposed)
        {
            _updateDialog.BringToFront();
            _updateDialog.Activate();
            return;
        }

        _updateDialog = new UpdateDialog(info, _appIcon, ExitCleanly);
        _updateDialog.FormClosed += (_, _) =>
        {
            _updateDialog?.Dispose();
            _updateDialog = null;
        };
        _updateDialog.Show();
    }

    public void ShowPairingWindow()
    {
        if (_pairingForm == null || _pairingForm.IsDisposed)
        {
            _pairingForm = new PairingForm(
                _config,
                _appIcon,
                certFingerprint: _certFingerprint,
                onOpenUpdate: () => _ = CheckForUpdatesInteractiveAsync(),
                availableUpdate: _latestUpdate,
                isServerOnline: _isServerOnline,
                serverErrorMessage: _serverErrorMessage);
            _pairingForm.FormClosed += (_, _) =>
            {
                _pairingForm?.Dispose();
                _pairingForm = null;
                Program.TrimMemory();
            };
            _pairingForm.Show();
        }
        else
        {
            _pairingForm.SetAvailableUpdate(_latestUpdate);
            _pairingForm.RefreshDisplay();
            if (_pairingForm.WindowState == FormWindowState.Minimized)
            {
                _pairingForm.WindowState = FormWindowState.Normal;
            }
            _pairingForm.BringToFront();
            _pairingForm.Activate();
        }
    }

    private void ExitCleanly()
    {
        _notifyIcon.Visible = false;
        if (_updateDialog is { IsDisposed: false } updateDlg)
        {
            _updateDialog = null;
            updateDlg.Close();
        }
        if (_pairingForm is { IsDisposed: false } pairingDlg)
        {
            _pairingForm = null;
            pairingDlg.Close();
        }
        _onShutdownRequested();
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _menu.Dispose();
            _boldMenuFont.Dispose();
            _updateDialog?.Dispose();
            _pairingForm?.Dispose();
            _appIcon.Dispose();
        }
        base.Dispose(disposing);
    }
}
