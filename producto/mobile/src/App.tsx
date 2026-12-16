import { useState, useEffect, useCallback, useRef } from 'react';
import Header from './components/Header';
import PowerButtons from './components/PowerButtons';
import AppList from './components/AppList';
import AppCatalogModal from './components/AppCatalogModal';
import BrowserControls from './components/BrowserControls';
import NotepadControls from './components/NotepadControls';
import SteamAccountModal from './components/SteamAccountModal';
import PairingModal, { type PairingSubmitPayload } from './components/PairingModal';
import ProfilesModal from './components/ProfilesModal';
import ThemeModal from './components/ThemeModal';
import DesktopViewerModal from './components/DesktopViewerModal';
import FileTransferModal from './components/FileTransferModal';
import UpdateModal, { UpdateBanner } from './components/UpdateModal';
import ProfileAvatar, { ProfileIconGlyph } from './components/ProfileAvatar';
import { Capacitor } from '@capacitor/core';
import { checkAppUpdate, type AppUpdateInfo } from './services/updater';
import { pinHostCertificate, probeLanPcTls } from './services/tlsTrust';
import { useSettings, type DeviceProfile } from './hooks/useSettings';
import { useTheme } from './hooks/useTheme';
import {
  checkHealth,
  verifyConnection,
  verifyDiscoveredHostIdentity,
  discoverPcsOnWifi,
  shutdown,
  restart,
  lock,
  suspend,
  getSelectedApps,
  getRunningApps,
  openApp,
  closeApp,
  browserNavigate,
  browserAction,
  isNotepadApp,
  notepadSave,
  notepadPreview,
  notepadDiscard,
  getSteamAccounts,
  launchSteamAccount,
  type AppItem,
  type BrowserAction,
  type NotepadSaveLocation,
  type SteamAccount,
} from './services/api';
import {
  AlertTriangleIcon,
  CheckCircleIcon,
  WifiIcon,
  PlusIcon,
  EditIcon,
  MonitorIcon,
} from './components/ui/Icons';

function stripRunningFlags(items: AppItem[]): AppItem[] {
  return items.map((item) => ({ ...item, isRunning: false }));
}

export default function App() {
  const {
    profiles,
    activeProfile,
    activeProfileId,
    selectProfile,
    upsertProfile,
    updateProfileMeta,
    deleteProfile,
  } = useSettings();

  const { theme, setTheme, themes } = useTheme();
  const [apps, setApps] = useState<AppItem[]>(() => activeProfile?.cachedApps ?? []);
  const [loadingApps, setLoadingApps] = useState(false);

  const [showThemes, setShowThemes] = useState(false);
  const [showProfiles, setShowProfiles] = useState(false);
  const [pairingState, setPairingState] = useState<{
    open: boolean;
    mode: 'add' | 'edit';
    editingProfile: DeviceProfile | null;
  }>({ open: false, mode: 'add', editingProfile: null });

  const [showCatalog, setShowCatalog] = useState(false);
  const [showDesktopViewer, setShowDesktopViewer] = useState(false);
  const [showFileTransfer, setShowFileTransfer] = useState(false);
  const [updateInfo, setUpdateInfo] = useState<AppUpdateInfo | null>(null);
  const [updateBannerDismissed, setUpdateBannerDismissed] = useState(false);
  const [showUpdateModal, setShowUpdateModal] = useState(false);
  const [checkingUpdate, setCheckingUpdate] = useState(false);
  const [activeBrowser, setActiveBrowser] = useState<AppItem | null>(null);
  const [activeNotepad, setActiveNotepad] = useState<AppItem | null>(null);
  const [activeSteamApp, setActiveSteamApp] = useState<AppItem | null>(null);
  const [pendingAction, setPendingAction] = useState<'shutdown' | 'suspend' | null>(null);

  const [toast, setToast] = useState<{ message: string; type: 'success' | 'error' } | null>(null);
  const [connectionStatus, setConnectionStatus] = useState<
    'idle' | 'checking' | 'connected' | 'disconnected'
  >('idle');
  const [profileStatuses, setProfileStatuses] = useState<
    Record<string, 'online' | 'offline' | 'checking'>
  >({});

  const syncSeqRef = useRef(0);
  const multiSyncSeqRef = useRef(0);
  const toastTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);

  const showToast = useCallback((message: string, type: 'success' | 'error') => {
    if (toastTimerRef.current) {
      clearTimeout(toastTimerRef.current);
    }
    setToast({ message, type });
    toastTimerRef.current = setTimeout(() => {
      setToast(null);
      toastTimerRef.current = null;
    }, 3500);
  }, []);

  useEffect(() => {
    let cancelled = false;
    const timer = setTimeout(() => {
      void checkAppUpdate().then((info) => {
        if (!cancelled && info?.updateAvailable) {
          setUpdateInfo(info);
        }
      });
    }, 1800);
    return () => {
      cancelled = true;
      clearTimeout(timer);
    };
  }, []);

  useEffect(() => {
    return () => {
      if (toastTimerRef.current) {
        clearTimeout(toastTimerRef.current);
      }
    };
  }, []);

  const openAddDeviceModal = () => {
    setShowProfiles(false);
    setPairingState({ open: true, mode: 'add', editingProfile: null });
  };

  const openEditProfileModal = (profile: DeviceProfile) => {
    setShowProfiles(false);
    setPairingState({ open: true, mode: 'edit', editingProfile: profile });
  };

  const refreshAppsAndHealth = useCallback(
    async (profile: DeviceProfile) => {
      if (!profile.ip || !profile.token) {
        setConnectionStatus('idle');
        return;
      }
      const seq = ++syncSeqRef.current;
      setConnectionStatus('checking');
      setLoadingApps(true);

      let targetIp = profile.ip;
      let targetPort = profile.port;
      let newlyProbedFp: string | undefined;

      // Allow initial TOFU TLS pin for profiles that were saved offline without a fingerprint yet
      if (!profile.certFingerprint && Capacitor.isNativePlatform()) {
        const probed = await probeLanPcTls(targetIp, targetPort, true, undefined, 3000);
        if (seq !== syncSeqRef.current) return;
        if (probed.found && probed.fingerprint) {
          newlyProbedFp = probed.fingerprint;
        }
      }

      let health = await checkHealth(targetIp, targetPort, profile.token);
      if (seq !== syncSeqRef.current) return;

      // Auto-recover if the router assigned a new DHCP IP to this PC.
      // SECURITY (CRIT-01): Fail-closed without proofKey, and require unauthenticated
      // HMAC-SHA256 challenge-response proof of server identity (plus strict TLS fingerprint
      // match when pinned) BEFORE pinning the new IP or sending any Bearer token.
      if (!health.success && profile.hostname && profile.proofKey) {
        const candidates = await discoverPcsOnWifi(profile.ip, profile.port, {
          completePrimarySubnetWave: true,
        });
        if (seq !== syncSeqRef.current) return;

        const matchingCandidates = candidates.filter(
          (pc) =>
            pc.hostname.toLowerCase() === profile.hostname!.toLowerCase() &&
            pc.ip !== profile.ip &&
            (!profile.certFingerprint || pc.fingerprint === profile.certFingerprint)
        );

        for (const candidate of matchingCandidates) {
          const isGenuineServer = await verifyDiscoveredHostIdentity(
            candidate.ip,
            candidate.port,
            profile.hostname,
            profile.proofKey,
            profile.certFingerprint
          );
          if (seq !== syncSeqRef.current) return;
          if (!isGenuineServer) {
            continue;
          }

          const matchedFp = profile.certFingerprint || candidate.fingerprint;
          if (matchedFp) {
            await pinHostCertificate(candidate.ip, matchedFp);
          }

          const recovered = await checkHealth(candidate.ip, candidate.port, profile.token);
          if (seq !== syncSeqRef.current) return;
          if (recovered.success) {
            targetIp = candidate.ip;
            targetPort = candidate.port;
            health = recovered;
            upsertProfile({
              id: profile.id,
              name: profile.name,
              icon: profile.icon,
              ip: targetIp,
              port: targetPort,
              token: profile.token,
              hostname: recovered.hostname || candidate.hostname,
              certFingerprint: matchedFp,
              proofKey: recovered.proofKey || profile.proofKey,
            });
            showToast(`IP actualizada automáticamente a ${targetIp}`, 'success');
            break;
          }
        }
      }

      if (!health.success) {
        setConnectionStatus('disconnected');
        setProfileStatuses((prev) => ({ ...prev, [profile.id]: 'offline' }));
        setApps((prev) => stripRunningFlags(prev));
        setLoadingApps(false);
        return;
      }

      setConnectionStatus('connected');
      setProfileStatuses((prev) => ({ ...prev, [profile.id]: 'online' }));

      const selected = await getSelectedApps(targetIp, targetPort, profile.token);
      if (seq !== syncSeqRef.current) return;

      if (selected.success) {
        setApps(selected.apps);
        updateProfileMeta(profile.id, {
          hostname: health.hostname || profile.hostname,
          certFingerprint: health.fingerprint || newlyProbedFp || profile.certFingerprint,
          proofKey: health.proofKey || profile.proofKey,
          cachedApps: stripRunningFlags(selected.apps),
          lastConnectedAt: Date.now(),
        });
      } else if (
        (health.hostname && health.hostname !== profile.hostname) ||
        (health.proofKey && health.proofKey !== profile.proofKey) ||
        ((health.fingerprint || newlyProbedFp) &&
          (health.fingerprint || newlyProbedFp) !== profile.certFingerprint)
      ) {
        updateProfileMeta(profile.id, {
          hostname: health.hostname || profile.hostname,
          certFingerprint: health.fingerprint || newlyProbedFp || profile.certFingerprint,
          proofKey: health.proofKey || profile.proofKey,
          lastConnectedAt: Date.now(),
        });
      }

      setLoadingApps(false);
    },
    [updateProfileMeta, upsertProfile, showToast]
  );

  // Simultaneously sync health status of all saved PCs in parallel
  const syncAllProfiles = useCallback(async () => {
    const configured = profiles.filter((p) => p.ip && p.token);
    if (configured.length === 0) return;
    const seq = ++multiSyncSeqRef.current;

    setProfileStatuses((prev) => {
      const next = { ...prev };
      for (const p of configured) {
        if (!next[p.id]) next[p.id] = 'checking';
      }
      return next;
    });

    const results = await Promise.allSettled(
      configured.map(async (p) => {
        const res = await checkHealth(p.ip, p.port, p.token);
        return { id: p.id, online: res.success };
      })
    );

    if (seq !== multiSyncSeqRef.current) return;

    setProfileStatuses((prev) => {
      const next = { ...prev };
      for (const item of results) {
        if (item.status === 'fulfilled') {
          next[item.value.id] = item.value.online ? 'online' : 'offline';
        }
      }
      return next;
    });
  }, [profiles]);

  useEffect(() => {
    if (profiles.length < 2) return;
    void syncAllProfiles();
    const timer = setInterval(() => {
      if (document.visibilityState === 'visible') {
        void syncAllProfiles();
      }
    }, 15000);
    return () => clearInterval(timer);
  }, [profiles.length, syncAllProfiles]);

  // Live running-apps sync for active PC (preserves list order)
  const syncRunningApps = useCallback(async () => {
    if (!activeProfile?.ip || !activeProfile?.token || connectionStatus !== 'connected') {
      return;
    }
    const targetId = activeProfile.id;
    const res = await getRunningApps(activeProfile.ip, activeProfile.port, activeProfile.token);
    if (!res.success || targetId !== activeProfileId) return;

    const runningSet = new Set(res.runningIds);
    setApps((prev) => {
      let changed = false;
      const next = prev.map((app) => {
        const isRun = runningSet.has(app.id);
        if (Boolean(app.isRunning) !== isRun) {
          changed = true;
          return { ...app, isRunning: isRun };
        }
        return app;
      });
      return changed ? next : prev;
    });
  }, [activeProfile?.id, activeProfile?.ip, activeProfile?.port, activeProfile?.token, activeProfileId, connectionStatus]);

  const scheduleQuickRunningSync = useCallback(() => {
    setTimeout(() => void syncRunningApps(), 900);
    setTimeout(() => void syncRunningApps(), 2400);
  }, [syncRunningApps]);

  useEffect(() => {
    if (!activeProfile?.ip || !activeProfile?.token || connectionStatus !== 'connected') {
      return;
    }
    const timer = setInterval(() => {
      if (document.visibilityState === 'visible') {
        void syncRunningApps();
      }
    }, 4000);

    const onVisibility = () => {
      if (document.visibilityState === 'visible') {
        void syncRunningApps();
      }
    };
    document.addEventListener('visibilitychange', onVisibility);

    return () => {
      clearInterval(timer);
      document.removeEventListener('visibilitychange', onVisibility);
    };
  }, [activeProfile?.ip, activeProfile?.token, connectionStatus, syncRunningApps]);

  // Switch active profile cleanly without bleeding apps/modals from another PC
  useEffect(() => {
    setShowDesktopViewer(false);
    setShowFileTransfer(false);
    setActiveBrowser(null);
    setActiveNotepad(null);
    setActiveSteamApp(null);
    setPendingAction(null);

    if (activeProfile) {
      setApps(activeProfile.cachedApps ?? []);
      refreshAppsAndHealth(activeProfile);
    } else {
      syncSeqRef.current++;
      setApps([]);
      setConnectionStatus('idle');
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [activeProfile?.id, activeProfile?.ip, activeProfile?.port, activeProfile?.token]);

  const handleSelectProfile = (profile: DeviceProfile) => {
    if (profile.id === activeProfileId) return;
    selectProfile(profile.id);
    showToast(`Cambiado a ${profile.name}`, 'success');
  };

  const handleDeleteProfile = (profile: DeviceProfile) => {
    deleteProfile(profile.id);
    showToast(`Perfil "${profile.name}" eliminado`, 'success');
  };

  const closePairingModal = useCallback(() => {
    setPairingState((prev) => ({ ...prev, open: false, editingProfile: null }));
  }, []);

  const handlePairingSubmit = useCallback(
    async (payload: PairingSubmitPayload): Promise<{ success: boolean; message: string }> => {
      if (payload.skipVerify) {
        if (payload.certFingerprint) {
          await pinHostCertificate(payload.ip, payload.certFingerprint);
        }
        const saved = upsertProfile({
          id: payload.id,
          name: payload.name,
          icon: payload.icon,
          ip: payload.ip,
          port: payload.port,
          token: payload.token,
          hostname: payload.hostname,
          certFingerprint: payload.certFingerprint,
        });
        const msg = `Perfil "${saved.name}" guardado`;
        showToast(msg, 'success');
        return { success: true, message: msg };
      }

      const res = await verifyConnection(
        payload.ip,
        payload.port,
        payload.token,
        payload.certFingerprint
      );
      if (!res.success) {
        const failMsg =
          res.message ||
          'No se pudo conectar con el PC. Verifica que esté encendido y en el mismo Wi-Fi.';
        showToast(failMsg, 'error');
        return { success: false, message: failMsg };
      }

      const resolvedHost = res.hostname || payload.hostname || '';
      const resolvedFp = res.fingerprint || payload.certFingerprint;
      if (resolvedFp) {
        await pinHostCertificate(payload.ip, resolvedFp);
      }

      const saved = upsertProfile({
        id: payload.id,
        name: payload.name,
        icon: payload.icon,
        ip: payload.ip,
        port: payload.port,
        token: payload.token,
        hostname: resolvedHost,
        certFingerprint: resolvedFp,
        proofKey: res.proofKey,
      });

      const willEffectAutoRefresh =
        activeProfile?.id !== saved.id ||
        activeProfile?.ip !== saved.ip ||
        activeProfile?.port !== saved.port ||
        activeProfile?.token !== saved.token;

      setConnectionStatus('connected');
      setProfileStatuses((prev) => ({ ...prev, [saved.id]: 'online' }));
      const okMsg = res.message || `Conectado a ${saved.name}`;
      showToast(okMsg, 'success');

      if (!willEffectAutoRefresh) {
        void refreshAppsAndHealth(saved);
      }

      return { success: true, message: okMsg };
    },
    [
      activeProfile?.id,
      activeProfile?.ip,
      activeProfile?.port,
      activeProfile?.token,
      refreshAppsAndHealth,
      showToast,
      upsertProfile,
    ]
  );

  const executePowerAction = async (action: 'shutdown' | 'restart' | 'lock' | 'suspend') => {
    if (!activeProfile) return;
    const { ip, port, token } = activeProfile;
    const res =
      action === 'shutdown'
        ? await shutdown(ip, port, token)
        : action === 'restart'
        ? await restart(ip, port, token)
        : action === 'suspend'
        ? await suspend(ip, port, token)
        : await lock(ip, port, token);

    showToast(res.message, res.success ? 'success' : 'error');
  };

  const handlePowerAction = async (action: 'shutdown' | 'restart' | 'lock' | 'suspend') => {
    if (!activeProfile) {
      openAddDeviceModal();
      return;
    }
    if (action === 'shutdown' || action === 'suspend') {
      setPendingAction(action);
      return;
    }
    await executePowerAction(action);
  };

  const handleConfirmPower = async () => {
    if (!pendingAction) return;
    const act = pendingAction;
    setPendingAction(null);
    await executePowerAction(act);
  };

  const handleOpenApp = async (app: AppItem) => {
    if (!activeProfile) {
      openAddDeviceModal();
      return;
    }

    if (app.kind === 'steam') {
      const steamRes = await getSteamAccounts(
        activeProfile.ip,
        activeProfile.port,
        activeProfile.token
      );
      if (steamRes.success && steamRes.accounts.length > 0) {
        setActiveSteamApp(app);
        return;
      }
    }

    const res = await openApp(activeProfile.ip, activeProfile.port, activeProfile.token, app.id);
    showToast(res.message, res.success ? 'success' : 'error');

    if (res.success) {
      scheduleQuickRunningSync();
      if (app.kind === 'browser') {
        setActiveBrowser(app);
      } else if (isNotepadApp(app)) {
        setActiveNotepad(app);
      }
    }
  };

  const handleCloseApp = async (app: AppItem) => {
    if (!activeProfile) {
      openAddDeviceModal();
      return;
    }
    const res = await closeApp(activeProfile.ip, activeProfile.port, activeProfile.token, app.id);
    showToast(res.message, res.success ? 'success' : 'error');
    if (res.success) {
      setApps((prev) => prev.map((a) => (a.id === app.id ? { ...a, isRunning: false } : a)));
      scheduleQuickRunningSync();
      if (activeBrowser?.id === app.id) {
        setActiveBrowser(null);
      }
      if (activeNotepad?.id === app.id) {
        setActiveNotepad(null);
      }
    }
  };

  const handleNotepadSave = async (payload: {
    fileName: string;
    content: string;
    location: NotepadSaveLocation;
    openInNotepad: boolean;
  }): Promise<boolean> => {
    if (!activeProfile) return false;
    const res = await notepadSave(activeProfile.ip, activeProfile.port, activeProfile.token, payload);
    showToast(res.message, res.success ? 'success' : 'error');
    if (res.success) scheduleQuickRunningSync();
    return res.success;
  };

  const handleNotepadPreview = async (content: string): Promise<boolean> => {
    if (!activeProfile) return false;
    const res = await notepadPreview(activeProfile.ip, activeProfile.port, activeProfile.token, content);
    showToast(res.message, res.success ? 'success' : 'error');
    if (res.success) scheduleQuickRunningSync();
    return res.success;
  };

  const handleNotepadDiscard = async (): Promise<boolean> => {
    if (!activeProfile) return false;
    const res = await notepadDiscard(activeProfile.ip, activeProfile.port, activeProfile.token);
    showToast(res.message, res.success ? 'success' : 'error');
    if (res.success) scheduleQuickRunningSync();
    return res.success;
  };

  const handleBrowserNavigate = async (query: string, browserId?: string, incognito = false) => {
    if (!activeProfile) return;
    const res = await browserNavigate(
      activeProfile.ip,
      activeProfile.port,
      activeProfile.token,
      browserId,
      query,
      incognito
    );
    showToast(res.message, res.success ? 'success' : 'error');
  };

  const handleBrowserAction = async (action: BrowserAction, browserId?: string) => {
    if (!activeProfile) return;
    const res = await browserAction(
      activeProfile.ip,
      activeProfile.port,
      activeProfile.token,
      browserId,
      action
    );
    showToast(res.message, res.success ? 'success' : 'error');
  };

  const handleSelectSteamAccount = async (account: SteamAccount) => {
    if (!activeProfile) return;
    const res = await launchSteamAccount(
      activeProfile.ip,
      activeProfile.port,
      activeProfile.token,
      account.accountName
    );
    showToast(res.message, res.success ? 'success' : 'error');
    if (res.success) scheduleQuickRunningSync();
  };

  const handleOpenSteamDefault = async () => {
    if (!activeSteamApp || !activeProfile) return;
    const res = await openApp(
      activeProfile.ip,
      activeProfile.port,
      activeProfile.token,
      activeSteamApp.id
    );
    showToast(res.message, res.success ? 'success' : 'error');
    if (res.success) scheduleQuickRunningSync();
  };

  const handleManualCheckUpdate = async () => {
    if (checkingUpdate) return;
    if (updateInfo?.updateAvailable) {
      setShowUpdateModal(true);
      return;
    }
    setCheckingUpdate(true);
    const info = await checkAppUpdate();
    setCheckingUpdate(false);

    if (!info) {
      showToast('No se pudo conectar con GitHub para buscar actualizaciones.', 'error');
      return;
    }

    if (info.updateAvailable) {
      setUpdateInfo(info);
      setUpdateBannerDismissed(false);
      setShowUpdateModal(true);
    } else {
      showToast(`Ya tienes la última versión (v${info.currentVersion})`, 'success');
    }
  };

  const isConfigured = Boolean(activeProfile?.ip && activeProfile?.token);

  return (
    <div className="min-h-screen bg-background text-foreground p-4 sm:p-6">
      <div className="max-w-md mx-auto">
        <Header
          activeProfileName={activeProfile?.name}
          profileCount={profiles.length}
          hasUpdate={Boolean(updateInfo?.updateAvailable)}
          checkingUpdate={checkingUpdate}
          onCheckUpdate={() => void handleManualCheckUpdate()}
          onOpenThemes={() => setShowThemes(true)}
          onOpenProfiles={() => setShowProfiles(true)}
          onAddDevice={openAddDeviceModal}
        />

        {updateInfo?.updateAvailable && !updateBannerDismissed && (
          <UpdateBanner
            info={updateInfo}
            onOpenDetails={() => setShowUpdateModal(true)}
            onDismiss={() => setUpdateBannerDismissed(true)}
          />
        )}

        {/* Quick device switcher bar */}
        {profiles.length > 0 && (
          <div
            className="flex items-center gap-2 overflow-x-auto pb-2 mb-3 no-scrollbar"
            role="tablist"
            aria-label="Perfiles de dispositivos"
          >
            {profiles.map((profile) => {
              const selected = profile.id === activeProfile?.id;
              const liveState = selected
                ? connectionStatus === 'connected'
                  ? 'online'
                  : connectionStatus === 'checking'
                  ? 'checking'
                  : 'offline'
                : profileStatuses[profile.id] || 'offline';
              return (
                <button
                  key={profile.id}
                  type="button"
                  role="tab"
                  aria-selected={selected}
                  onClick={() => handleSelectProfile(profile)}
                  className={`flex items-center gap-2 px-3 h-9 rounded-xl border text-xs font-semibold whitespace-nowrap flex-shrink-0 transition-colors ${
                    selected
                      ? 'border-primary bg-primary/15 text-foreground'
                      : 'border-border bg-card text-muted-foreground active:bg-muted'
                  }`}
                >
                  <ProfileIconGlyph
                    icon={profile.icon}
                    className={`w-3.5 h-3.5 ${selected ? 'text-primary' : 'text-muted-foreground'}`}
                  />
                  <span className="max-w-[130px] truncate">{profile.name}</span>
                  <span
                    title={
                      liveState === 'online'
                        ? 'En línea'
                        : liveState === 'checking'
                        ? 'Verificando...'
                        : 'Desconectado'
                    }
                    className={`w-2 h-2 rounded-full flex-shrink-0 ${
                      liveState === 'online'
                        ? 'bg-green-500'
                        : liveState === 'checking'
                        ? 'bg-yellow-500 animate-pulse'
                        : selected
                        ? 'bg-red-500'
                        : 'bg-muted-foreground/40'
                    }`}
                  />
                </button>
              );
            })}
            <button
              type="button"
              onClick={openAddDeviceModal}
              className="flex items-center gap-1 px-2.5 h-9 rounded-xl border border-dashed border-border bg-card/50 text-xs font-medium text-muted-foreground whitespace-nowrap flex-shrink-0 active:bg-muted"
            >
              <PlusIcon className="w-3.5 h-3.5" />
              <span>Nuevo</span>
            </button>
          </div>
        )}

        {activeProfile ? (
          <div className="flex items-center justify-between gap-3 px-3.5 py-2.5 mb-5 rounded-2xl bg-card border border-border">
            <div className="flex items-center gap-3 min-w-0">
              <ProfileAvatar icon={activeProfile.icon} size="sm" />
              <div className="min-w-0">
                <div className="flex items-center gap-2">
                  <span
                    className={`w-2 h-2 rounded-full flex-shrink-0 ${
                      connectionStatus === 'connected'
                        ? 'bg-green-500 animate-pulse'
                        : connectionStatus === 'checking'
                        ? 'bg-yellow-500 animate-bounce'
                        : 'bg-red-500'
                    }`}
                  />
                  <span className="text-sm font-semibold text-foreground truncate">
                    {activeProfile.name}
                  </span>
                </div>
                <p className="text-[11px] font-mono text-muted-foreground truncate">
                  {activeProfile.hostname &&
                  activeProfile.hostname.toLowerCase() !== activeProfile.name.toLowerCase()
                    ? `${activeProfile.hostname} · `
                    : ''}
                  {activeProfile.ip}:{activeProfile.port}
                </p>
              </div>
            </div>

            <div className="flex items-center gap-1.5 flex-shrink-0">
              <button
                type="button"
                onClick={() => openEditProfileModal(activeProfile)}
                className="w-8 h-8 rounded-lg border border-border bg-background/50 flex items-center justify-center text-muted-foreground active:bg-muted"
                aria-label="Editar perfil activo"
              >
                <EditIcon className="w-3.5 h-3.5" />
              </button>
              <button
                type="button"
                onClick={() => {
                  void refreshAppsAndHealth(activeProfile);
                  if (profiles.length > 1) {
                    void syncAllProfiles();
                  }
                }}
                className="px-2.5 h-8 rounded-lg text-xs font-semibold bg-primary/15 text-primary border border-primary/30 active:bg-primary/25"
              >
                {connectionStatus === 'connected'
                  ? 'Sincronizar'
                  : connectionStatus === 'checking'
                  ? 'Conectando...'
                  : 'Reconectar'}
              </button>
            </div>
          </div>
        ) : (
          <button
            type="button"
            onClick={openAddDeviceModal}
            className="w-full mb-6 p-5 rounded-2xl bg-card border border-primary/40 text-left flex items-center gap-4 active:bg-muted transition-colors"
          >
            <div className="w-12 h-12 rounded-2xl bg-primary/15 text-primary border border-primary/30 flex items-center justify-center flex-shrink-0">
              <WifiIcon className="w-6 h-6" />
            </div>
            <div>
              <h2 className="text-sm font-bold text-foreground">Agregar tu primer PC</h2>
              <p className="text-xs text-muted-foreground mt-0.5">
                Toca aquí para crear un perfil por Wi-Fi, código QR o IP manual
              </p>
            </div>
          </button>
        )}

        <main className="space-y-5">
          <PowerButtons onAction={handlePowerAction} disabled={!isConfigured} />

          {/* Compact 2-Column Quick Tools: Live Desktop & File Transfer */}
          <div className="grid grid-cols-2 gap-3">
            <button
              type="button"
              onClick={() => {
                if (!activeProfile) {
                  openAddDeviceModal();
                  return;
                }
                setShowDesktopViewer(true);
              }}
              disabled={!isConfigured}
              className="p-3.5 rounded-2xl bg-card border border-border flex flex-col gap-2.5 text-left active:bg-muted transition-colors disabled:opacity-35 disabled:cursor-not-allowed"
            >
              <div className="flex items-center justify-between w-full">
                <div className="w-10 h-10 rounded-xl bg-primary/15 border border-primary/30 text-primary flex items-center justify-center flex-shrink-0">
                  <MonitorIcon className="w-5 h-5" />
                </div>
                <span className="px-2 py-0.5 rounded-full text-[10px] font-semibold bg-primary/15 text-primary border border-primary/25">
                  En vivo
                </span>
              </div>
              <div className="min-w-0">
                <span className="text-sm font-bold text-foreground block truncate">
                  Escritorio
                </span>
                <p className="text-[11px] text-muted-foreground truncate mt-0.5">
                  Pantalla, ratón y zoom
                </p>
              </div>
            </button>

            <button
              type="button"
              onClick={() => {
                if (!activeProfile) {
                  openAddDeviceModal();
                  return;
                }
                setShowFileTransfer(true);
              }}
              disabled={!isConfigured}
              className="p-3.5 rounded-2xl bg-card border border-border flex flex-col gap-2.5 text-left active:bg-muted transition-colors disabled:opacity-35 disabled:cursor-not-allowed"
            >
              <div className="flex items-center justify-between w-full">
                <div className="w-10 h-10 rounded-xl bg-accent/15 border border-accent/30 text-accent flex items-center justify-center flex-shrink-0">
                  <svg
                    xmlns="http://www.w3.org/2000/svg"
                    viewBox="0 0 24 24"
                    fill="none"
                    stroke="currentColor"
                    strokeWidth={2}
                    strokeLinecap="round"
                    strokeLinejoin="round"
                    className="w-5 h-5"
                    aria-hidden="true"
                  >
                    <path d="M4 20h16a2 2 0 0 0 2-2V8a2 2 0 0 0-2-2h-7.93a2 2 0 0 1-1.66-.9l-.82-1.2A2 2 0 0 0 7.93 3H4a2 2 0 0 0-2 2v13c0 1.1.9 2 2 2Z" />
                    <path d="M12 10v6" />
                    <path d="m9 13 3-3 3 3" />
                  </svg>
                </div>
                <span className="px-2 py-0.5 rounded-full text-[10px] font-semibold bg-accent/15 text-accent border border-accent/25">
                  PC ↔ Móvil
                </span>
              </div>
              <div className="min-w-0">
                <span className="text-sm font-bold text-foreground block truncate">
                  Archivos
                </span>
                <p className="text-[11px] text-muted-foreground truncate mt-0.5">
                  Enviar y descargar
                </p>
              </div>
            </button>
          </div>

          <AppList
            apps={apps}
            ip={activeProfile?.ip || ''}
            port={activeProfile?.port || 5050}
            token={activeProfile?.token || ''}
            loading={loadingApps}
            disabled={!isConfigured}
            onOpenApp={handleOpenApp}
            onCloseApp={handleCloseApp}
            onOpenBrowserRemote={(browser) => setActiveBrowser(browser)}
            onOpenNotepadRemote={(notepad) => setActiveNotepad(notepad)}
            onOpenCatalog={() => setShowCatalog(true)}
          />
        </main>

        <DesktopViewerModal
          isOpen={showDesktopViewer}
          onClose={() => setShowDesktopViewer(false)}
          ip={activeProfile?.ip || ''}
          port={activeProfile?.port || 5050}
          token={activeProfile?.token || ''}
          pcName={activeProfile?.name}
        />

        <FileTransferModal
          isOpen={showFileTransfer}
          onClose={() => setShowFileTransfer(false)}
          ip={activeProfile?.ip || ''}
          port={activeProfile?.port || 5050}
          token={activeProfile?.token || ''}
          pcName={activeProfile?.name}
          profiles={profiles}
          activeProfileId={activeProfileId}
          profileStatuses={profileStatuses}
          onSyncProfiles={syncAllProfiles}
          onNotify={showToast}
        />

        <UpdateModal
          isOpen={showUpdateModal}
          info={updateInfo}
          onClose={() => setShowUpdateModal(false)}
          onNotify={showToast}
        />

        <ThemeModal
          isOpen={showThemes}
          onClose={() => setShowThemes(false)}
          currentTheme={theme}
          themes={themes}
          onSelectTheme={(id) => setTheme(id)}
        />

        <ProfilesModal
          isOpen={showProfiles}
          onClose={() => setShowProfiles(false)}
          profiles={profiles}
          activeProfileId={activeProfileId}
          onSelectProfile={handleSelectProfile}
          onAddProfile={openAddDeviceModal}
          onEditProfile={openEditProfileModal}
          onDeleteProfile={handleDeleteProfile}
        />

        <PairingModal
          isOpen={pairingState.open}
          mode={pairingState.mode}
          editingProfile={pairingState.editingProfile}
          hintIp={activeProfile?.ip}
          onClose={closePairingModal}
          onConnect={handlePairingSubmit}
        />

        <AppCatalogModal
          isOpen={showCatalog}
          onClose={() => setShowCatalog(false)}
          ip={activeProfile?.ip || ''}
          port={activeProfile?.port || 5050}
          token={activeProfile?.token || ''}
          onSaved={(updated) => {
            setApps(updated);
            if (activeProfile) {
              updateProfileMeta(activeProfile.id, { cachedApps: stripRunningFlags(updated) });
            }
            showToast('Tus aplicaciones fueron actualizadas', 'success');
          }}
        />

        <BrowserControls
          isOpen={Boolean(activeBrowser)}
          browser={activeBrowser}
          ip={activeProfile?.ip || ''}
          port={activeProfile?.port || 5050}
          token={activeProfile?.token || ''}
          onClose={() => setActiveBrowser(null)}
          onNavigate={handleBrowserNavigate}
          onAction={handleBrowserAction}
          disabled={!isConfigured}
        />

        <NotepadControls
          isOpen={Boolean(activeNotepad)}
          notepadApp={activeNotepad}
          ip={activeProfile?.ip || ''}
          port={activeProfile?.port || 5050}
          token={activeProfile?.token || ''}
          disabled={!isConfigured}
          onClose={() => setActiveNotepad(null)}
          onSave={handleNotepadSave}
          onPreview={handleNotepadPreview}
          onDiscard={handleNotepadDiscard}
        />

        <SteamAccountModal
          isOpen={Boolean(activeSteamApp)}
          steamApp={activeSteamApp}
          onClose={() => setActiveSteamApp(null)}
          ip={activeProfile?.ip || ''}
          port={activeProfile?.port || 5050}
          token={activeProfile?.token || ''}
          onSelectAccount={handleSelectSteamAccount}
          onOpenDefault={handleOpenSteamDefault}
        />

        {pendingAction && (
          <div
            className="fixed inset-0 z-50 flex items-center justify-center p-4 bg-black/55 backdrop-blur-sm"
            onClick={() => setPendingAction(null)}
            role="dialog"
            aria-modal="true"
          >
            <div
              className="bg-card border border-border rounded-2xl shadow-2xl max-w-sm w-full p-6"
              onClick={(e) => e.stopPropagation()}
            >
              <div className="flex items-center gap-3 mb-3">
                <AlertTriangleIcon
                  className={`w-6 h-6 flex-shrink-0 ${
                    pendingAction === 'shutdown' ? 'text-destructive' : 'text-indigo-400'
                  }`}
                />
                <h2 className="text-lg font-bold text-foreground">
                  {pendingAction === 'shutdown'
                    ? `¿Apagar ${activeProfile?.name || 'el PC'}?`
                    : `¿Suspender ${activeProfile?.name || 'el PC'}?`}
                </h2>
              </div>
              <p className="text-sm text-muted-foreground mb-6">
                {pendingAction === 'shutdown'
                  ? 'El equipo se apagará inmediatamente. ¿Deseas continuar?'
                  : 'El equipo entrará en modo suspensión. ¿Deseas continuar?'}
              </p>
              <div className="flex gap-3">
                <button
                  type="button"
                  onClick={() => setPendingAction(null)}
                  className="flex-1 px-4 py-3 rounded-xl text-sm font-medium text-foreground bg-muted"
                >
                  Cancelar
                </button>
                <button
                  type="button"
                  onClick={handleConfirmPower}
                  className={`flex-1 px-4 py-3 rounded-xl text-sm font-semibold text-white ${
                    pendingAction === 'shutdown' ? 'bg-destructive' : 'bg-indigo-600'
                  }`}
                >
                  {pendingAction === 'shutdown' ? 'Sí, apagar' : 'Sí, suspender'}
                </button>
              </div>
            </div>
          </div>
        )}

        {toast && (
          <div className="fixed bottom-4 left-4 right-4 sm:left-auto sm:right-4 z-[70] flex justify-center sm:justify-end pointer-events-none">
            <div
              className={`pointer-events-auto flex items-center gap-3 px-4 py-3 rounded-xl shadow-xl max-w-sm w-full border ${
                toast.type === 'success'
                  ? 'bg-green-950/95 border-green-700 text-green-200'
                  : 'bg-red-950/95 border-red-700 text-red-200'
              }`}
              role="alert"
            >
              {toast.type === 'success' ? (
                <CheckCircleIcon className="w-5 h-5 flex-shrink-0 text-green-400" />
              ) : (
                <AlertTriangleIcon className="w-5 h-5 flex-shrink-0 text-red-400" />
              )}
              <p className="text-sm font-medium flex-1">{toast.message}</p>
            </div>
          </div>
        )}
      </div>
    </div>
  );
}
