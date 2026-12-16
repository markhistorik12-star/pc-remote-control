import { useEffect, useRef, useState } from 'react';
import type { DeviceProfile, ProfileIconKey } from '../hooks/useSettings';
import {
  discoverPcsOnWifi,
  parseManualConnectionInput,
  parseQrPairingString,
  sanitizeTokenInput,
  type DiscoveredPc,
} from '../services/api';
import {
  createNativeQrDetectorIfSupported,
  decodeQrFromImageFile,
  decodeQrFromVideoElement,
  type BarcodeDetectorLike,
} from '../services/qrScanner';
import { PROFILE_ICON_OPTIONS, ProfileIconGlyph } from './ProfileAvatar';
import {
  XIcon,
  WifiIcon,
  QrCodeIcon,
  MonitorIcon,
  ShieldIcon,
  RefreshCwIcon,
  AlertTriangleIcon,
} from './ui/Icons';

export interface PairingSubmitPayload {
  id?: string;
  name: string;
  icon: ProfileIconKey;
  ip: string;
  port: number;
  token: string;
  hostname?: string;
  certFingerprint?: string;
  skipVerify?: boolean;
}

export type PairingConnectResult = { success: boolean; message?: string } | boolean;

interface PairingModalProps {
  isOpen: boolean;
  mode: 'add' | 'edit';
  editingProfile?: DeviceProfile | null;
  hintIp?: string;
  onClose: () => void;
  onConnect: (payload: PairingSubmitPayload) => Promise<PairingConnectResult>;
}

interface ScannedQrTarget {
  ip: string;
  port: number;
  token: string;
  hostname?: string;
  certFingerprint?: string;
}

declare global {
  interface Window {
    BarcodeDetector?: {
      new (options?: { formats: string[] }): {
        detect: (source: ImageBitmapSource) => Promise<Array<{ rawValue: string }>>;
      };
      getSupportedFormats?: () => Promise<string[]>;
    };
  }
}

function normalizeConnectResult(res: PairingConnectResult, fallbackErr: string) {
  if (typeof res === 'boolean') {
    return {
      success: res,
      message: res ? 'Conectado' : fallbackErr,
    };
  }
  return {
    success: res.success,
    message: res.message || (res.success ? 'Conectado' : fallbackErr),
  };
}

export default function PairingModal({
  isOpen,
  mode,
  editingProfile,
  hintIp,
  onClose,
  onConnect,
}: PairingModalProps) {
  const [tab, setTab] = useState<'wifi' | 'qr' | 'manual'>('wifi');
  const [discovered, setDiscovered] = useState<DiscoveredPc[]>([]);
  const [scanningWifi, setScanningWifi] = useState(false);
  const [selectedPc, setSelectedPc] = useState<DiscoveredPc | null>(null);

  const [profileName, setProfileName] = useState('');
  const [profileIcon, setProfileIcon] = useState<ProfileIconKey>('desktop');
  const [ip, setIp] = useState('');
  const [port, setPort] = useState('5050');
  const [token, setToken] = useState('');
  const [pastedManualFp, setPastedManualFp] = useState<string | undefined>(undefined);
  const [pastedManualHost, setPastedManualHost] = useState<string | undefined>(undefined);

  const [connecting, setConnecting] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [canSaveOffline, setCanSaveOffline] = useState(false);

  const videoRef = useRef<HTMLVideoElement | null>(null);
  const canvasRef = useRef<HTMLCanvasElement | null>(null);
  const fileInputRef = useRef<HTMLInputElement | null>(null);
  const stopCameraRef = useRef<() => void>(() => {});
  const [qrStatus, setQrStatus] = useState<string>('Iniciando cámara...');
  const [qrSessionKey, setQrSessionKey] = useState(0);
  const [scannedQrTarget, setScannedQrTarget] = useState<ScannedQrTarget | null>(null);

  // Keep latest callbacks and profile metadata in a ref so parent re-renders or
  // typing a profile name never tears down or restarts the live camera stream.
  const latestRef = useRef({
    mode,
    editingProfile,
    profileName,
    profileIcon,
    onConnect,
    onClose,
  });
  latestRef.current = {
    mode,
    editingProfile,
    profileName,
    profileIcon,
    onConnect,
    onClose,
  };

  const processRawQrPayload = async (
    rawValue: string,
    stopCamera: () => void
  ): Promise<'connected_or_failed' | 'invalid_qr'> => {
    const parsed = parseQrPairingString(rawValue);
    if (!parsed) {
      setQrStatus(
        'Ese código QR no pertenece a PC Remote Hub. Apunta al QR de la ventana en tu PC.'
      );
      return 'invalid_qr';
    }

    stopCamera();
    try {
      navigator.vibrate?.(50);
    } catch {
      // Ignore vibration errors on unsupported devices
    }

    setScannedQrTarget(parsed);
    setIp(parsed.ip);
    setPort(String(parsed.port));
    setToken(parsed.token);
    setError(null);
    setCanSaveOffline(false);

    const current = latestRef.current;
    const chosenName = current.profileName.trim() || parsed.hostname || parsed.ip;
    if (!current.profileName.trim() && parsed.hostname) {
      setProfileName(parsed.hostname);
    }

    const displayTarget = parsed.hostname
      ? `${parsed.hostname} (${parsed.ip}:${parsed.port})`
      : `${parsed.ip}:${parsed.port}`;
    setQrStatus(`Código QR leído — Conectando con ${displayTarget}...`);
    setConnecting(true);

    const rawRes = await current.onConnect({
      id: current.mode === 'edit' ? current.editingProfile?.id : undefined,
      name: chosenName,
      icon: current.profileIcon,
      ip: parsed.ip,
      port: parsed.port,
      token: parsed.token,
      hostname: parsed.hostname,
      certFingerprint: parsed.certFingerprint,
    });

    setConnecting(false);
    const outcome = normalizeConnectResult(
      rawRes,
      `El código QR fue leído (${parsed.ip}:${parsed.port}), pero no se pudo conectar al PC.`
    );

    if (outcome.success) {
      current.onClose();
    } else {
      setQrStatus(`QR leído (${displayTarget}), pero falló la conexión.`);
      setError(outcome.message);
      setCanSaveOffline(true);
    }

    return 'connected_or_failed';
  };

  useEffect(() => {
    if (!isOpen) return;

    setError(null);
    setCanSaveOffline(false);
    setScannedQrTarget(null);
    setPastedManualFp(undefined);
    setPastedManualHost(undefined);

    if (mode === 'edit' && editingProfile) {
      setProfileName(editingProfile.name);
      setProfileIcon(editingProfile.icon);
      setIp(editingProfile.ip);
      setPort(String(editingProfile.port || 5050));
      setToken(sanitizeTokenInput(editingProfile.token));
      setSelectedPc(null);
      setTab('manual');
    } else {
      setProfileName('');
      setProfileIcon('desktop');
      setIp('');
      setPort('5050');
      setToken('');
      setSelectedPc(null);
      setTab('wifi');
      void runWifiDiscovery();
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [isOpen, mode, editingProfile?.id]);

  // Hybrid QR scanner lifecycle (works in 100% of Android WebViews via jsQR + optional BarcodeDetector)
  useEffect(() => {
    if (!isOpen || tab !== 'qr') return;

    let stream: MediaStream | null = null;
    let active = true;
    let timerId: number | undefined;
    let handlingQr = false;

    const stopStreamTracks = () => {
      active = false;
      if (timerId) {
        clearTimeout(timerId);
        timerId = undefined;
      }
      stream?.getTracks().forEach((t) => t.stop());
    };
    stopCameraRef.current = stopStreamTracks;

    const startCamera = async () => {
      setQrStatus('Iniciando cámara...');
      if (!navigator.mediaDevices?.getUserMedia) {
        setQrStatus(
          'Tu dispositivo no permite acceso directo a la cámara aquí. Usa "Leer imagen QR" o la pestaña Wi-Fi.'
        );
        return;
      }

      try {
        try {
          stream = await navigator.mediaDevices.getUserMedia({
            video: {
              facingMode: { ideal: 'environment' },
              width: { ideal: 1280 },
              height: { ideal: 720 },
            },
            audio: false,
          });
        } catch {
          // Fallback to minimal constraints for older Android WebView camera drivers
          stream = await navigator.mediaDevices.getUserMedia({
            video: true,
            audio: false,
          });
        }

        if (!active) {
          stream.getTracks().forEach((t) => t.stop());
          return;
        }

        if (videoRef.current) {
          videoRef.current.srcObject = stream;
          await videoRef.current.play();
        }

        if (!canvasRef.current && typeof document !== 'undefined') {
          canvasRef.current = document.createElement('canvas');
        }

        const nativeDetector: BarcodeDetectorLike | null =
          await createNativeQrDetectorIfSupported();
        if (!active) return;

        setQrStatus('Apunta al código QR de PC Remote Hub en tu PC');

        const scanTick = async () => {
          if (!active || handlingQr || !videoRef.current) return;
          try {
            const rawCode = await decodeQrFromVideoElement(
              videoRef.current,
              canvasRef.current,
              nativeDetector
            );
            if (rawCode && active) {
              handlingQr = true;
              const result = await processRawQrPayload(rawCode, stopStreamTracks);
              if (result === 'invalid_qr') {
                handlingQr = false;
              } else {
                return;
              }
            }
          } catch {
            // Continue scanning next frame
            handlingQr = false;
          }

          if (active) {
            timerId = window.setTimeout(scanTick, 200);
          }
        };

        timerId = window.setTimeout(scanTick, 250);
      } catch {
        setQrStatus(
          'Permiso de cámara denegado o cámara ocupada. Activa el permiso, sube una foto del QR o usa Wi-Fi.'
        );
      }
    };

    void startCamera();

    return () => {
      stopStreamTracks();
      stopCameraRef.current = () => {};
    };
    // Intentionally depends ONLY on [isOpen, tab, qrSessionKey] so parent re-renders
    // or typing profile name/icon never kill the camera stream mid-scan.
  }, [isOpen, tab, qrSessionKey]);

  const handleQrImageSelected = async (e: React.ChangeEvent<HTMLInputElement>) => {
    const file = e.target.files?.[0];
    e.target.value = '';
    if (!file) return;

    setError(null);
    setCanSaveOffline(false);
    setQrStatus('Analizando imagen del código QR...');
    const rawCode = await decodeQrFromImageFile(file);
    if (!rawCode) {
      setError('No se detectó ningún código QR nítido en la imagen seleccionada.');
      setQrStatus('No se encontró un QR válido en la imagen.');
      return;
    }

    await processRawQrPayload(rawCode, () => stopCameraRef.current());
  };

  const handleRestartQrScanner = () => {
    setError(null);
    setCanSaveOffline(false);
    setScannedQrTarget(null);
    setQrSessionKey((k) => k + 1);
  };

  const runWifiDiscovery = async () => {
    setScanningWifi(true);
    setError(null);
    const pcs = await discoverPcsOnWifi(hintIp, Number(port) || 5050);
    setDiscovered(pcs);
    if (pcs.length >= 1) {
      setSelectedPc((prev) => {
        const stillThere = prev ? pcs.find((p) => p.ip === prev.ip && p.port === prev.port) : null;
        const chosen = stillThere || pcs[0];
        setIp(chosen.ip);
        setPort(String(chosen.port));
        setProfileName((curName) => (curName.trim() ? curName : chosen.hostname));
        return chosen;
      });
    }
    setScanningWifi(false);
  };

  const applyManualSmartInput = (rawVal: string) => {
    const parsed = parseManualConnectionInput(rawVal);
    if (parsed?.ip) {
      setIp(parsed.ip);
      if (parsed.port) {
        setPort(String(parsed.port));
      }
      if (parsed.token) {
        setToken(parsed.token);
      }
      setPastedManualFp(parsed.certFingerprint);
      setPastedManualHost(parsed.hostname);
      if (parsed.hostname && !profileName.trim()) {
        setProfileName(parsed.hostname);
      }
      setError(null);
      return;
    }
    setIp(rawVal);
    setPastedManualFp(undefined);
    setPastedManualHost(undefined);
  };

  if (!isOpen) return null;

  const resolveFormTarget = () => {
    if (tab === 'qr' && scannedQrTarget) {
      return {
        targetIp: scannedQrTarget.ip,
        targetPort: scannedQrTarget.port,
        targetHost: scannedQrTarget.hostname,
        targetFingerprint: scannedQrTarget.certFingerprint,
        cleanToken: scannedQrTarget.token,
        unchangedCredentials: false,
      };
    }

    const targetIp = (tab === 'wifi' && selectedPc ? selectedPc.ip : ip).trim();
    const targetPort = tab === 'wifi' && selectedPc ? selectedPc.port : Number(port) || 5050;
    const cleanToken = sanitizeTokenInput(token);

    const unchangedCredentials = Boolean(
      mode === 'edit' &&
        editingProfile &&
        editingProfile.ip === targetIp &&
        editingProfile.port === targetPort &&
        sanitizeTokenInput(editingProfile.token) === cleanToken
    );

    const targetHost =
      tab === 'wifi' && selectedPc
        ? selectedPc.hostname
        : pastedManualHost || (unchangedCredentials ? editingProfile?.hostname : undefined);

    // In Manual tab, only keep editingProfile.certFingerprint when credentials did NOT change;
    // otherwise pass undefined (or pasted QR fp) so verifyConnection freshly probes rotated certs!
    const targetFingerprint =
      tab === 'wifi' && selectedPc
        ? selectedPc.fingerprint
        : pastedManualFp || (unchangedCredentials ? editingProfile?.certFingerprint : undefined);

    return {
      targetIp,
      targetPort,
      targetHost,
      targetFingerprint,
      cleanToken,
      unchangedCredentials,
    };
  };

  const handleConnectSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    setError(null);
    setCanSaveOffline(false);

    const {
      targetIp,
      targetPort,
      targetHost,
      targetFingerprint,
      cleanToken,
      unchangedCredentials,
    } = resolveFormTarget();

    if (!targetIp) {
      setError('Selecciona tu PC en la lista o ingresa su dirección IP.');
      return;
    }
    if (cleanToken.length !== 6) {
      setError('Ingresa el Token de 6 caracteres que aparece en la ventana de tu PC.');
      return;
    }

    setConnecting(true);
    const rawRes = await onConnect({
      id: mode === 'edit' ? editingProfile?.id : undefined,
      name: profileName.trim(),
      icon: profileIcon,
      ip: targetIp,
      port: targetPort,
      token: cleanToken,
      hostname: targetHost,
      certFingerprint: targetFingerprint,
      skipVerify: unchangedCredentials,
    });
    setConnecting(false);

    const outcome = normalizeConnectResult(
      rawRes,
      'No se pudo conectar ahora. Verifica el Token y el Wi-Fi, o guárdalo para después.'
    );

    if (outcome.success) {
      onClose();
    } else {
      setError(outcome.message);
      setCanSaveOffline(true);
    }
  };

  const handleSaveWithoutVerify = async () => {
    const { targetIp, targetPort, targetHost, targetFingerprint, cleanToken } = resolveFormTarget();
    if (!targetIp || cleanToken.length !== 6) return;
    await onConnect({
      id: mode === 'edit' ? editingProfile?.id : undefined,
      name: profileName.trim(),
      icon: profileIcon,
      ip: targetIp,
      port: targetPort,
      token: cleanToken,
      hostname: targetHost,
      certFingerprint: targetFingerprint,
      skipVerify: true,
    });
    onClose();
  };

  return (
    <div
      className="fixed inset-0 z-50 flex items-center justify-center p-4 bg-black/65 backdrop-blur-sm overflow-y-auto"
      onClick={onClose}
      role="dialog"
      aria-modal="true"
      aria-labelledby="pairing-title"
    >
      <div
        className="bg-card border border-border rounded-2xl shadow-2xl max-w-md w-full p-5 space-y-4 my-auto"
        onClick={(e) => e.stopPropagation()}
      >
        <div className="flex items-center justify-between">
          <div>
            <h2 id="pairing-title" className="text-lg font-bold text-foreground">
              {mode === 'edit' ? 'Editar Perfil' : 'Agregar Dispositivo'}
            </h2>
            <p className="text-xs text-muted-foreground">
              {mode === 'edit'
                ? 'Personaliza el nombre, el icono o los datos de conexión'
                : 'Personaliza el perfil y vincula tu PC'}
            </p>
          </div>
          <button
            type="button"
            onClick={onClose}
            className="p-2 rounded-xl text-muted-foreground hover:text-foreground hover:bg-muted"
          >
            <XIcon className="w-5 h-5" />
          </button>
        </div>

        {/* Profile customization */}
        <div className="space-y-2.5 p-3 rounded-xl bg-background/50 border border-border">
          <div>
            <label className="block text-[11px] font-medium text-muted-foreground mb-1">
              Nombre del perfil (opcional)
            </label>
            <input
              type="text"
              maxLength={32}
              value={profileName}
              onChange={(e) => setProfileName(e.target.value)}
              placeholder="Ej: PC Escritorio, Notebook Sala..."
              className="w-full px-3 h-10 rounded-xl border border-border bg-input text-sm text-foreground placeholder:text-muted-foreground/60"
            />
          </div>

          <div>
            <span className="block text-[11px] font-medium text-muted-foreground mb-1.5">
              Icono del dispositivo
            </span>
            <div className="grid grid-cols-4 gap-1.5">
              {PROFILE_ICON_OPTIONS.map((opt) => {
                const selected = profileIcon === opt.key;
                return (
                  <button
                    key={opt.key}
                    type="button"
                    onClick={() => setProfileIcon(opt.key)}
                    className={`py-2 px-1.5 rounded-xl border flex flex-col items-center gap-1 transition-colors ${
                      selected
                        ? 'border-primary bg-primary/15 text-primary'
                        : 'border-border bg-card text-muted-foreground'
                    }`}
                  >
                    <ProfileIconGlyph icon={opt.key} className="w-4 h-4" />
                    <span className="text-[11px] font-medium">{opt.label}</span>
                  </button>
                );
              })}
            </div>
          </div>
        </div>

        {/* Mode selector tabs */}
        <div className="grid grid-cols-3 gap-1.5 p-1 rounded-xl bg-background/60 border border-border">
          <button
            type="button"
            onClick={() => {
              setError(null);
              setCanSaveOffline(false);
              setTab('wifi');
              if (discovered.length === 0 && !scanningWifi) void runWifiDiscovery();
            }}
            className={`flex items-center justify-center gap-1.5 py-2 rounded-lg text-xs font-semibold transition-colors ${
              tab === 'wifi' ? 'bg-primary text-primary-foreground' : 'text-muted-foreground'
            }`}
          >
            <WifiIcon className="w-3.5 h-3.5" />
            <span>Wi-Fi</span>
          </button>
          <button
            type="button"
            onClick={() => {
              setError(null);
              setCanSaveOffline(false);
              setScannedQrTarget(null);
              setTab('qr');
            }}
            className={`flex items-center justify-center gap-1.5 py-2 rounded-lg text-xs font-semibold transition-colors ${
              tab === 'qr' ? 'bg-primary text-primary-foreground' : 'text-muted-foreground'
            }`}
          >
            <QrCodeIcon className="w-3.5 h-3.5" />
            <span>Código QR</span>
          </button>
          <button
            type="button"
            onClick={() => {
              setError(null);
              setCanSaveOffline(false);
              setTab('manual');
            }}
            className={`flex items-center justify-center gap-1.5 py-2 rounded-lg text-xs font-semibold transition-colors ${
              tab === 'manual' ? 'bg-primary text-primary-foreground' : 'text-muted-foreground'
            }`}
          >
            <MonitorIcon className="w-3.5 h-3.5" />
            <span>Manual</span>
          </button>
        </div>

        {tab === 'qr' ? (
          <div className="space-y-3">
            <div className="relative aspect-square w-full max-h-60 rounded-2xl overflow-hidden bg-black border border-border flex items-center justify-center">
              <video
                ref={videoRef}
                autoPlay
                playsInline
                muted
                className="w-full h-full object-cover"
              />
              <div className="absolute inset-8 border-2 border-primary/70 rounded-2xl pointer-events-none" />
              {connecting && (
                <div className="absolute inset-0 bg-black/80 backdrop-blur-sm flex flex-col items-center justify-center gap-2.5 p-4 text-center">
                  <RefreshCwIcon className="w-7 h-7 text-primary animate-spin" />
                  <p className="text-xs font-semibold text-white">{qrStatus}</p>
                </div>
              )}
            </div>

            <p className="text-xs text-center text-muted-foreground">{qrStatus}</p>

            <input
              ref={fileInputRef}
              type="file"
              accept="image/*"
              onChange={(e) => void handleQrImageSelected(e)}
              className="hidden"
            />

            <div className="flex gap-2">
              <button
                type="button"
                disabled={connecting}
                onClick={() => fileInputRef.current?.click()}
                className="flex-1 py-2 px-3 rounded-xl text-xs font-semibold border border-border bg-background/60 text-foreground active:bg-muted disabled:opacity-40"
              >
                Leer imagen / captura QR
              </button>
              {scannedQrTarget && !connecting && (
                <button
                  type="button"
                  onClick={handleRestartQrScanner}
                  className="flex-1 py-2 px-3 rounded-xl text-xs font-semibold bg-primary text-primary-foreground active:brightness-90"
                >
                  Escanear otro QR
                </button>
              )}
            </div>

            {error && (
              <div
                className="p-3 rounded-xl bg-destructive/10 border border-destructive/30 space-y-2"
                role="alert"
              >
                <div className="flex items-start gap-2 text-xs text-destructive">
                  <AlertTriangleIcon className="w-4 h-4 flex-shrink-0 mt-0.5" />
                  <span>{error}</span>
                </div>
                {canSaveOffline && (
                  <button
                    type="button"
                    onClick={() => void handleSaveWithoutVerify()}
                    className="w-full py-2 rounded-lg text-xs font-semibold border border-border bg-card text-foreground active:bg-muted"
                  >
                    Guardar perfil sin conectar ahora
                  </button>
                )}
              </div>
            )}
          </div>
        ) : (
          <form onSubmit={handleConnectSubmit} className="space-y-3.5">
            {tab === 'wifi' ? (
              <div className="space-y-2">
                <div className="flex items-center justify-between">
                  <span className="text-xs font-medium text-muted-foreground">
                    Equipos detectados en Wi-Fi
                  </span>
                  <button
                    type="button"
                    onClick={() => void runWifiDiscovery()}
                    disabled={scanningWifi}
                    className="inline-flex items-center gap-1 text-xs font-semibold text-primary"
                  >
                    <RefreshCwIcon className={`w-3.5 h-3.5 ${scanningWifi ? 'animate-spin' : ''}`} />
                    <span>{scanningWifi ? 'Buscando...' : 'Buscar de nuevo'}</span>
                  </button>
                </div>

                {scanningWifi ? (
                  <div className="p-4 rounded-xl border border-border bg-background/40 text-center text-xs text-muted-foreground">
                    Escaneando tu red Wi-Fi local en busca de PC Remote Hub...
                  </div>
                ) : discovered.length === 0 ? (
                  <div className="p-4 rounded-xl border border-dashed border-border bg-background/30 text-center space-y-1">
                    <p className="text-xs font-medium text-foreground">
                      No se detectó ningún PC automáticamente
                    </p>
                    <p className="text-[11px] text-muted-foreground">
                      Verifica que PC Remote Hub esté abierto en Windows o usa Código QR / Manual.
                    </p>
                  </div>
                ) : (
                  <div className="space-y-1.5 max-h-32 overflow-y-auto">
                    {discovered.map((pc) => {
                      const active = selectedPc?.ip === pc.ip && selectedPc?.port === pc.port;
                      return (
                        <button
                          key={`${pc.ip}:${pc.port}`}
                          type="button"
                          onClick={() => {
                            setSelectedPc(pc);
                            setIp(pc.ip);
                            setPort(String(pc.port));
                            if (!profileName.trim()) {
                              setProfileName(pc.hostname);
                            }
                          }}
                          className={`w-full flex items-center gap-3 p-2.5 rounded-xl border text-left transition-colors ${
                            active ? 'bg-primary/15 border-primary' : 'bg-background/40 border-border'
                          }`}
                        >
                          <MonitorIcon className="w-5 h-5 text-primary flex-shrink-0" />
                          <div className="flex-1 min-w-0">
                            <p className="text-sm font-semibold text-foreground truncate">
                              {pc.hostname}
                            </p>
                            <p className="text-xs font-mono text-muted-foreground">
                              {pc.ip}:{pc.port}
                            </p>
                          </div>
                        </button>
                      );
                    })}
                  </div>
                )}
              </div>
            ) : (
              <div className="space-y-1.5">
                <div className="grid grid-cols-3 gap-2.5">
                  <div className="col-span-2">
                    <label className="block text-xs font-medium text-muted-foreground mb-1">
                      Dirección IP (o pega datos copiados)
                    </label>
                    <input
                      type="text"
                      value={ip}
                      onChange={(e) => applyManualSmartInput(e.target.value)}
                      placeholder="192.168.0.10"
                      autoComplete="off"
                      spellCheck={false}
                      className="w-full px-3.5 h-11 rounded-xl border border-border bg-input text-sm font-mono text-foreground"
                    />
                  </div>
                  <div>
                    <label className="block text-xs font-medium text-muted-foreground mb-1">
                      Puerto
                    </label>
                    <input
                      type="number"
                      value={port}
                      onChange={(e) => setPort(e.target.value)}
                      placeholder="5050"
                      className="w-full px-3 h-11 rounded-xl border border-border bg-input text-sm font-mono text-foreground"
                    />
                  </div>
                </div>
              </div>
            )}

            <div>
              <label className="block text-xs font-medium text-muted-foreground mb-1">
                Token de 6 caracteres (visible en el PC)
              </label>
              <div className="relative">
                <ShieldIcon className="w-4 h-4 text-muted-foreground absolute left-3.5 top-1/2 -translate-y-1/2" />
                <input
                  type="text"
                  maxLength={16}
                  value={token}
                  onChange={(e) => setToken(sanitizeTokenInput(e.target.value))}
                  placeholder="ABC234"
                  autoComplete="off"
                  spellCheck={false}
                  className="w-full pl-10 pr-4 h-11 rounded-xl border border-border bg-input text-base font-mono tracking-[0.25em] uppercase text-foreground"
                />
              </div>
            </div>

            {error && (
              <div
                className="p-3 rounded-xl bg-destructive/10 border border-destructive/30 space-y-2"
                role="alert"
              >
                <div className="flex items-start gap-2 text-xs text-destructive">
                  <AlertTriangleIcon className="w-4 h-4 flex-shrink-0 mt-0.5" />
                  <span>{error}</span>
                </div>
                {canSaveOffline && (
                  <button
                    type="button"
                    onClick={() => void handleSaveWithoutVerify()}
                    className="w-full py-2 rounded-lg text-xs font-semibold border border-border bg-card text-foreground active:bg-muted"
                  >
                    Guardar perfil sin conectar ahora
                  </button>
                )}
              </div>
            )}

            <div className="flex gap-2.5 pt-1">
              <button
                type="button"
                onClick={onClose}
                className="px-4 h-11 rounded-xl text-sm font-medium bg-muted text-foreground"
              >
                Cancelar
              </button>
              <button
                type="submit"
                disabled={connecting}
                className="flex-1 h-11 rounded-xl text-sm font-semibold bg-primary text-primary-foreground active:brightness-90 disabled:opacity-40"
              >
                {connecting
                  ? 'Conectando...'
                  : mode === 'edit'
                  ? 'Guardar cambios'
                  : 'Guardar y conectar'}
              </button>
            </div>
          </form>
        )}
      </div>
    </div>
  );
}
