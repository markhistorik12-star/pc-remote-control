import { useCallback, useEffect, useRef, useState } from 'react';
import { Capacitor, type PluginListenerHandle } from '@capacitor/core';
import {
  getDesktopMonitors,
  getDesktopWsUrl,
  sendDesktopInput,
  type DesktopInputPayload,
  type MonitorInfo,
} from '../services/api';
import { nativeDesktopWs } from '../services/tlsTrust';
import { setImmersiveLandscape } from '../services/screenControl';
import { MonitorIcon, RefreshCwIcon, XIcon } from './ui/Icons';

interface DesktopViewerModalProps {
  isOpen: boolean;
  onClose: () => void;
  ip: string;
  port: number;
  token: string;
  pcName?: string;
}

type PointerMode = 'direct' | 'trackpad';
type StreamPreset = 'fluid60' | 'ultra' | 'balanced' | 'hd' | 'eco';

interface MagnifierState {
  stageX: number;
  stageY: number;
  normX: number;
  normY: number;
}

const PRESET_ORDER: StreamPreset[] = ['fluid60', 'ultra', 'balanced', 'hd', 'eco'];

const PRESETS: Record<
  StreamPreset,
  { shortLabel: string; label: string; maxWidth: number; quality: number; fps: number }
> = {
  fluid60: { shortLabel: '60 FPS', label: 'Normal 60 FPS', maxWidth: 1280, quality: 54, fps: 60 },
  ultra: { shortLabel: '30 FPS', label: 'Ultra Fluido 30 FPS', maxWidth: 1280, quality: 54, fps: 30 },
  balanced: { shortLabel: '720p', label: 'Fluido 720p', maxWidth: 1280, quality: 60, fps: 16 },
  hd: { shortLabel: '1080p', label: 'Nítido 1080p', maxWidth: 1920, quality: 72, fps: 12 },
  // Ahorro: menos datos y CPU; no sube resolución al hacer zoom
  eco: { shortLabel: 'Ahorro', label: 'Modo ahorro', maxWidth: 960, quality: 45, fps: 10 },
};

const LENS_SIZE = 116;
const LENS_ZOOM = 3;
const ZOOM_QUALITY = 82;

export default function DesktopViewerModal({
  isOpen,
  onClose,
  ip,
  port,
  token,
  pcName,
}: DesktopViewerModalProps) {
  const [monitors, setMonitors] = useState<MonitorInfo[]>([]);
  const [monitorIndex, setMonitorIndex] = useState(0);
  const [preset, setPreset] = useState<StreamPreset>('fluid60');
  const [pointerMode, setPointerMode] = useState<PointerMode>('direct');
  const [magnifierEnabled, setMagnifierEnabled] = useState(true);
  const [rightClickArmed, setRightClickArmed] = useState(false);
  const [dragArmed, setDragArmed] = useState(false);
  const [showKeyboardBar, setShowKeyboardBar] = useState(false);
  const [textInput, setTextInput] = useState('');

  // Immersive horizontal fullscreen + hideable controls
  const [immersiveMode, setImmersiveMode] = useState(false);
  const [hudVisible, setHudVisible] = useState(true);

  const [status, setStatus] = useState<'connecting' | 'live' | 'error'>('connecting');
  const [fpsCount, setFpsCount] = useState(0);
  const [zoom, setZoom] = useState(1);
  const [pan, setPan] = useState({ x: 0, y: 0 });
  const [tapRipple, setTapRipple] = useState<{ x: number; y: number; id: number } | null>(null);
  const [magnifier, setMagnifier] = useState<MagnifierState | null>(null);
  const [reconnectSeed, setReconnectSeed] = useState(0);

  const canvasRef = useRef<HTMLCanvasElement | null>(null);
  const magnifierCanvasRef = useRef<HTMLCanvasElement | null>(null);
  const magnifierStateRef = useRef<MagnifierState | null>(null);
  const stageRef = useRef<HTMLDivElement | null>(null);
  const wsRef = useRef<WebSocket | null>(null);
  const nativeWsLiveRef = useRef(false);
  const frameBusyRef = useRef(false);
  const framesInSecRef = useRef(0);
  const lastRemoteMoveRef = useRef(0);

  // Gesture tracking refs
  const pointersRef = useRef<Map<number, { x: number; y: number }>>(new Map());
  const gestureStartRef = useRef<{
    x: number;
    y: number;
    lastX: number;
    lastY: number;
    moved: boolean;
    longPressed: boolean;
    magnifying: boolean;
    draggingRemote: boolean;
    pinchStartDist: number;
    pinchStartZoom: number;
  }>({
    x: 0,
    y: 0,
    lastX: 0,
    lastY: 0,
    moved: false,
    longPressed: false,
    magnifying: false,
    draggingRemote: false,
    pinchStartDist: 0,
    pinchStartZoom: 1,
  });
  const longPressTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const lastTapRef = useRef<{ time: number; x: number; y: number }>({ time: 0, x: 0, y: 0 });

  const dispatchCommand = useCallback(
    (payload: DesktopInputPayload) => {
      if (Capacitor.isNativePlatform() && nativeWsLiveRef.current) {
        void nativeDesktopWs.send(JSON.stringify(payload));
        return;
      }
      const ws = wsRef.current;
      if (ws && ws.readyState === WebSocket.OPEN) {
        ws.send(JSON.stringify(payload));
        return;
      }
      if (payload.type !== 'config') {
        void sendDesktopInput(ip, port, token, { ...payload, monitorIndex });
      }
    },
    [ip, port, token, monitorIndex]
  );

  const renderMagnifierLens = useCallback((state: MagnifierState | null) => {
    const lensCanvas = magnifierCanvasRef.current;
    const srcCanvas = canvasRef.current;
    if (!state || !lensCanvas || !srcCanvas || srcCanvas.width <= 0 || srcCanvas.height <= 0) return;

    const ctx = lensCanvas.getContext('2d');
    if (!ctx) return;

    const dpr = Math.min(2, window.devicePixelRatio || 1);
    const targetPx = Math.round(LENS_SIZE * dpr);
    if (lensCanvas.width !== targetPx || lensCanvas.height !== targetPx) {
      lensCanvas.width = targetPx;
      lensCanvas.height = targetPx;
    }

    const srcRect = srcCanvas.getBoundingClientRect();
    const displayW = Math.max(1, srcRect.width);
    const displayH = Math.max(1, srcRect.height);

    // Sample a source region equivalent to (LENS_SIZE / LENS_ZOOM) CSS pixels on the desktop
    const sampleCss = LENS_SIZE / LENS_ZOOM;
    const srcSampleW = (sampleCss / displayW) * srcCanvas.width;
    const srcSampleH = (sampleCss / displayH) * srcCanvas.height;
    const centerSrcX = state.normX * srcCanvas.width;
    const centerSrcY = state.normY * srcCanvas.height;

    ctx.save();
    ctx.setTransform(1, 0, 0, 1, 0, 0);
    ctx.fillStyle = '#09090b';
    ctx.fillRect(0, 0, targetPx, targetPx);

    ctx.imageSmoothingEnabled = true;
    ctx.imageSmoothingQuality = 'high';
    ctx.drawImage(
      srcCanvas,
      centerSrcX - srcSampleW / 2,
      centerSrcY - srcSampleH / 2,
      srcSampleW,
      srcSampleH,
      0,
      0,
      targetPx,
      targetPx
    );

    // Precision crosshair centered exactly where the click will land
    const cx = targetPx / 2;
    const cy = targetPx / 2;
    const arm = 12 * dpr;
    const gap = 3 * dpr;

    ctx.strokeStyle = 'rgba(0, 0, 0, 0.75)';
    ctx.lineWidth = 3 * dpr;
    ctx.beginPath();
    ctx.moveTo(cx - arm, cy);
    ctx.lineTo(cx - gap, cy);
    ctx.moveTo(cx + gap, cy);
    ctx.lineTo(cx + arm, cy);
    ctx.moveTo(cx, cy - arm);
    ctx.lineTo(cx, cy - gap);
    ctx.moveTo(cx, cy + gap);
    ctx.lineTo(cx, cy + arm);
    ctx.stroke();

    ctx.strokeStyle = '#38bdf8';
    ctx.lineWidth = 1.6 * dpr;
    ctx.beginPath();
    ctx.moveTo(cx - arm, cy);
    ctx.lineTo(cx - gap, cy);
    ctx.moveTo(cx + gap, cy);
    ctx.lineTo(cx + arm, cy);
    ctx.moveTo(cx, cy - arm);
    ctx.lineTo(cx, cy - gap);
    ctx.moveTo(cx, cy + gap);
    ctx.lineTo(cx, cy + arm);
    ctx.stroke();

    ctx.fillStyle = '#38bdf8';
    ctx.beginPath();
    ctx.arc(cx, cy, 2.2 * dpr, 0, Math.PI * 2);
    ctx.fill();
    ctx.restore();
  }, []);

  useEffect(() => {
    magnifierStateRef.current = magnifier;
    if (magnifier) {
      renderMagnifierLens(magnifier);
    }
  }, [magnifier, renderMagnifierLens]);

  // Restore orientation & system bars whenever the modal closes or unmounts
  useEffect(() => {
    if (!isOpen) {
      setImmersiveMode(false);
      setHudVisible(true);
      setMagnifier(null);
      void setImmersiveLandscape(false);
      return;
    }
    return () => {
      void setImmersiveLandscape(false);
    };
  }, [isOpen]);

  // Load monitor list when modal opens
  useEffect(() => {
    if (!isOpen || !ip || !token) return;
    let cancelled = false;

    setZoom(1);
    setPan({ x: 0, y: 0 });
    setRightClickArmed(false);
    setDragArmed(false);
    setMagnifier(null);

    void getDesktopMonitors(ip, port, token).then((res) => {
      if (!cancelled && res.success && res.monitors.length > 0) {
        setMonitors(res.monitors);
        setMonitorIndex((prev) => (prev < res.monitors.length ? prev : 0));
      }
    });

    return () => {
      cancelled = true;
    };
  }, [isOpen, ip, port, token]);

  // WebSocket live frame streaming rendered on accelerated <canvas>
  useEffect(() => {
    if (!isOpen || !ip || !token) return;

    const cfg = PRESETS[preset];
    const wsUrl = getDesktopWsUrl(ip, port, token, {
      monitor: monitorIndex,
      quality: cfg.quality,
      maxWidth: cfg.maxWidth,
      fps: cfg.fps,
    });

    if (!wsUrl) {
      setStatus('error');
      return;
    }

    setStatus('connecting');
    framesInSecRef.current = 0;
    setFpsCount(0);

    let disposed = false;

    const fpsInterval = setInterval(() => {
      setFpsCount(framesInSecRef.current);
      framesInSecRef.current = 0;
    }, 1000);

    const drawSourceOnCanvas = (source: CanvasImageSource, width: number, height: number) => {
      const canvas = canvasRef.current;
      if (!canvas || disposed) return;
      if (canvas.width !== width || canvas.height !== height) {
        canvas.width = width;
        canvas.height = height;
      }
      const ctx = canvas.getContext('2d', { alpha: false });
      if (ctx) {
        ctx.drawImage(source, 0, 0, width, height);
        framesInSecRef.current += 1;
        if (magnifierStateRef.current) {
          renderMagnifierLens(magnifierStateRef.current);
        }
      }
    };

    const attachBinaryWebSocket = (targetUrl: string): WebSocket => {
      const socket = new WebSocket(targetUrl);
      socket.binaryType = 'blob';
      wsRef.current = socket;

      socket.onopen = () => {
        if (!disposed) setStatus('live');
      };

      socket.onmessage = (ev) => {
        if (disposed || !(ev.data instanceof Blob)) return;
        if (frameBusyRef.current) return;

        frameBusyRef.current = true;

        if (typeof createImageBitmap === 'function') {
          void createImageBitmap(ev.data)
            .then((bitmap) => {
              try {
                drawSourceOnCanvas(bitmap, bitmap.width, bitmap.height);
              } finally {
                bitmap.close();
                frameBusyRef.current = false;
              }
            })
            .catch(() => {
              frameBusyRef.current = false;
            });
          return;
        }

        const url = URL.createObjectURL(ev.data);
        const img = new Image();
        img.onload = () => {
          try {
            drawSourceOnCanvas(img, img.naturalWidth || 1280, img.naturalHeight || 720);
          } finally {
            URL.revokeObjectURL(url);
            frameBusyRef.current = false;
          }
        };
        img.onerror = () => {
          URL.revokeObjectURL(url);
          frameBusyRef.current = false;
        };
        img.src = url;
      };

      socket.onerror = () => {
        if (!disposed) setStatus('error');
      };

      socket.onclose = () => {
        if (!disposed) {
          setStatus((prev) => (prev === 'live' ? 'error' : prev));
        }
      };

      return socket;
    };

    if (Capacitor.isNativePlatform()) {
      const parsedWs = new URL(wsUrl);
      const pathAndQuery = `${parsedWs.pathname}${parsedWs.search}`;
      let activeProxySocket: WebSocket | null = null;
      const handles: PluginListenerHandle[] = [];

      const startNativeStream = async () => {
        try {
          // Fast path: zero-copy loopback binary WebSocket proxy (eliminates Base64/JSON bridge overhead)
          const proxy = await nativeDesktopWs.startProxy(ip, port, pathAndQuery);
          if (disposed) {
            void nativeDesktopWs.stopProxy();
            return;
          }
          if (proxy?.wsUrl) {
            activeProxySocket = attachBinaryWebSocket(proxy.wsUrl);
            return;
          }
        } catch {
          // Fall back to Capacitor event bridge below if proxy fails
        }

        if (disposed) return;

        const statusHandle = await nativeDesktopWs.onStatus((ev) => {
          if (disposed) return;
          if (ev.status === 'live') {
            nativeWsLiveRef.current = true;
            setStatus('live');
          } else {
            nativeWsLiveRef.current = false;
            setStatus('error');
          }
        });
        handles.push(statusHandle);

        const frameHandle = await nativeDesktopWs.onFrame((ev) => {
          if (disposed || frameBusyRef.current || !ev.data) return;
          frameBusyRef.current = true;
          const img = new Image();
          img.onload = () => {
            try {
              drawSourceOnCanvas(img, img.naturalWidth || 1280, img.naturalHeight || 720);
            } finally {
              frameBusyRef.current = false;
            }
          };
          img.onerror = () => {
            frameBusyRef.current = false;
          };
          img.src = `data:image/jpeg;base64,${ev.data}`;
        });
        handles.push(frameHandle);

        if (!disposed) {
          try {
            await nativeDesktopWs.connect(ip, port, pathAndQuery);
          } catch {
            if (!disposed) setStatus('error');
          }
        }
      };

      void startNativeStream();

      return () => {
        disposed = true;
        nativeWsLiveRef.current = false;
        clearInterval(fpsInterval);
        frameBusyRef.current = false;
        if (activeProxySocket) {
          wsRef.current = null;
          try {
            activeProxySocket.close();
          } catch {
            // Ignore close errors
          }
        }
        for (const h of handles) {
          void h.remove();
        }
        void nativeDesktopWs.stopProxy();
        void nativeDesktopWs.close();
      };
    }

    const ws = attachBinaryWebSocket(wsUrl);

    return () => {
      disposed = true;
      clearInterval(fpsInterval);
      wsRef.current = null;
      try {
        ws.close();
      } catch {
        // Ignore close errors
      }
      frameBusyRef.current = false;
    };
    // We push monitor/preset changes via live `config` messages while open.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [isOpen, ip, port, token, reconnectSeed, renderMagnifierLens]);

  // While pinch-zoomed, stream at the monitor's native width and higher JPEG quality so text stays sharp
  const zoomed = zoom > 1.01 && preset !== 'eco';
  const nativeWidth = monitors[monitorIndex]?.width ?? 0;

  // Push live monitor/quality updates over the open WebSocket without dropping connection
  useEffect(() => {
    if (!isOpen) return;
    const cfg = PRESETS[preset];
    dispatchCommand({
      type: 'config',
      monitorIndex,
      quality: zoomed ? Math.max(cfg.quality, ZOOM_QUALITY) : cfg.quality,
      maxWidth: zoomed ? Math.max(cfg.maxWidth, nativeWidth) : cfg.maxWidth,
      fps: cfg.fps,
    });
  }, [isOpen, monitorIndex, preset, zoomed, nativeWidth, dispatchCommand]);

  if (!isOpen) return null;

  const toggleImmersiveFullscreen = () => {
    const next = !immersiveMode;
    setImmersiveMode(next);
    setHudVisible(!next);
    if (next) {
      setShowKeyboardBar(false);
    }
    void setImmersiveLandscape(next);
  };

  const handleClose = () => {
    setImmersiveMode(false);
    setHudVisible(true);
    setMagnifier(null);
    void setImmersiveLandscape(false);
    onClose();
  };

  const cyclePreset = () => {
    setPreset((cur) => {
      const idx = PRESET_ORDER.indexOf(cur);
      return PRESET_ORDER[(idx + 1) % PRESET_ORDER.length];
    });
  };

  const clearLongPress = () => {
    if (longPressTimerRef.current) {
      clearTimeout(longPressTimerRef.current);
      longPressTimerRef.current = null;
    }
  };

  const clampPan = (nextX: number, nextY: number, currentZoom: number) => {
    if (currentZoom <= 1.01) return { x: 0, y: 0 };
    const stage = stageRef.current;
    const maxX = stage ? ((currentZoom - 1) * stage.clientWidth) / 2 : 300;
    const maxY = stage ? ((currentZoom - 1) * stage.clientHeight) / 2 : 300;
    return {
      x: Math.max(-maxX, Math.min(maxX, nextX)),
      y: Math.max(-maxY, Math.min(maxY, nextY)),
    };
  };

  const applyZoom = (nextZoom: number) => {
    const clamped = Math.max(1, Math.min(3.5, Number(nextZoom.toFixed(2))));
    setZoom(clamped);
    setPan((prev) => clampPan(prev.x, prev.y, clamped));
  };

  const getNormalizedCoords = (clientX: number, clientY: number): { x: number; y: number } | null => {
    const canvas = canvasRef.current;
    if (!canvas) return null;
    const rect = canvas.getBoundingClientRect();
    if (rect.width <= 1 || rect.height <= 1) return null;

    const normX = (clientX - rect.left) / rect.width;
    const normY = (clientY - rect.top) / rect.height;
    return {
      x: Math.max(0, Math.min(1, normX)),
      y: Math.max(0, Math.min(1, normY)),
    };
  };

  const updateMagnifierAt = (clientX: number, clientY: number) => {
    const stage = stageRef.current;
    const coords = getNormalizedCoords(clientX, clientY);
    if (!stage || !coords) return;
    const sRect = stage.getBoundingClientRect();
    const next: MagnifierState = {
      stageX: clientX - sRect.left,
      stageY: clientY - sRect.top,
      normX: coords.x,
      normY: coords.y,
    };
    setMagnifier(next);

    // Move remote cursor smoothly (~30 Hz) while aiming with the precision lens
    const now = Date.now();
    if (now - lastRemoteMoveRef.current >= 32) {
      lastRemoteMoveRef.current = now;
      dispatchCommand({ type: 'move', x: coords.x, y: coords.y });
    }
  };

  const showRippleAt = (clientX: number, clientY: number) => {
    const stage = stageRef.current;
    if (!stage) return;
    const sRect = stage.getBoundingClientRect();
    const id = Date.now();
    setTapRipple({ x: clientX - sRect.left, y: clientY - sRect.top, id });
    setTimeout(() => {
      setTapRipple((cur) => (cur?.id === id ? null : cur));
    }, 360);
  };

  const handlePointerDown = (e: React.PointerEvent<HTMLDivElement>) => {
    try {
      e.currentTarget.setPointerCapture(e.pointerId);
    } catch {
      // Ignore synthetic events in tests without real pointer capture
    }
    pointersRef.current.set(e.pointerId, { x: e.clientX, y: e.clientY });

    if (pointersRef.current.size === 2) {
      clearLongPress();
      gestureStartRef.current.magnifying = false;
      setMagnifier(null);
      const pts = Array.from(pointersRef.current.values());
      const dist = Math.hypot(pts[0].x - pts[1].x, pts[0].y - pts[1].y);
      gestureStartRef.current.pinchStartDist = Math.max(10, dist);
      gestureStartRef.current.pinchStartZoom = zoom;
      gestureStartRef.current.moved = true;
      return;
    }

    const g = gestureStartRef.current;
    g.x = e.clientX;
    g.y = e.clientY;
    g.lastX = e.clientX;
    g.lastY = e.clientY;
    g.moved = false;
    g.longPressed = false;
    g.magnifying = false;
    g.draggingRemote = false;

    if (pointerMode === 'direct' && dragArmed && zoom <= 1.02) {
      const coords = getNormalizedCoords(e.clientX, e.clientY);
      if (coords) {
        g.draggingRemote = true;
        dispatchCommand({ type: 'down', button: 'left', x: coords.x, y: coords.y });
      }
      return;
    }

    clearLongPress();
    const downX = e.clientX;
    const downY = e.clientY;

    // In direct mode with Precision Magnifier enabled: holding >= 220ms opens the 3x aiming lens
    if (pointerMode === 'direct' && magnifierEnabled) {
      longPressTimerRef.current = setTimeout(() => {
        if (pointersRef.current.size !== 1 || gestureStartRef.current.moved) return;
        gestureStartRef.current.magnifying = true;
        if (typeof navigator !== 'undefined' && typeof navigator.vibrate === 'function') {
          try {
            navigator.vibrate(12);
          } catch {
            // Ignore vibration restrictions
          }
        }
        updateMagnifierAt(downX, downY);
      }, 220);
      return;
    }

    // Classic gesture (trackpad or when magnifier is disabled): long-press 480ms = Right-Click
    longPressTimerRef.current = setTimeout(() => {
      if (pointersRef.current.size !== 1 || gestureStartRef.current.moved) return;
      gestureStartRef.current.longPressed = true;
      showRippleAt(downX, downY);
      if (pointerMode === 'trackpad') {
        dispatchCommand({ type: 'click', button: 'right' });
      } else {
        const coords = getNormalizedCoords(downX, downY);
        if (coords) {
          dispatchCommand({ type: 'click', button: 'right', x: coords.x, y: coords.y });
        }
      }
    }, 480);
  };

  const handlePointerMove = (e: React.PointerEvent<HTMLDivElement>) => {
    if (!pointersRef.current.has(e.pointerId)) return;
    pointersRef.current.set(e.pointerId, { x: e.clientX, y: e.clientY });

    // Pinch-to-zoom with 2 fingers
    if (pointersRef.current.size === 2) {
      clearLongPress();
      gestureStartRef.current.magnifying = false;
      setMagnifier(null);
      const pts = Array.from(pointersRef.current.values());
      const dist = Math.hypot(pts[0].x - pts[1].x, pts[0].y - pts[1].y);
      const ratio = dist / Math.max(10, gestureStartRef.current.pinchStartDist);
      applyZoom(gestureStartRef.current.pinchStartZoom * ratio);
      return;
    }

    const g = gestureStartRef.current;
    const dx = e.clientX - g.lastX;
    const dy = e.clientY - g.lastY;
    const totalMove = Math.hypot(e.clientX - g.x, e.clientY - g.y);

    g.lastX = e.clientX;
    g.lastY = e.clientY;

    // Active precision magnifier: slide finger to aim crosshair with 3x zoom
    if (g.magnifying) {
      updateMagnifierAt(e.clientX, e.clientY);
      return;
    }

    if (totalMove > 9) {
      g.moved = true;
      clearLongPress();
    }

    if (!g.moved) return;

    if (pointerMode === 'trackpad') {
      const sensitivity = 1.65;
      dispatchCommand({
        type: 'move',
        relative: true,
        deltaX: Math.round(dx * sensitivity),
        deltaY: Math.round(dy * sensitivity),
      });
      return;
    }

    if (g.draggingRemote) {
      const coords = getNormalizedCoords(e.clientX, e.clientY);
      if (coords) {
        dispatchCommand({ type: 'move', x: coords.x, y: coords.y });
      }
      return;
    }

    if (zoom > 1.01) {
      setPan((prev) => clampPan(prev.x + dx, prev.y + dy, zoom));
    }
  };

  const handlePointerUp = (e: React.PointerEvent<HTMLDivElement>) => {
    clearLongPress();
    pointersRef.current.delete(e.pointerId);

    const g = gestureStartRef.current;

    // Release from Precision Magnifier -> fire exact click where crosshair aimed!
    if (g.magnifying) {
      g.magnifying = false;
      const finalCoords = getNormalizedCoords(e.clientX, e.clientY);
      setMagnifier(null);
      if (finalCoords) {
        showRippleAt(e.clientX, e.clientY);
        if (rightClickArmed) {
          dispatchCommand({ type: 'click', button: 'right', x: finalCoords.x, y: finalCoords.y });
          setRightClickArmed(false);
        } else {
          dispatchCommand({ type: 'click', button: 'left', x: finalCoords.x, y: finalCoords.y });
        }
      }
      return;
    }

    if (g.draggingRemote) {
      const coords = getNormalizedCoords(e.clientX, e.clientY);
      dispatchCommand({
        type: 'up',
        button: 'left',
        x: coords?.x,
        y: coords?.y,
      });
      g.draggingRemote = false;
      return;
    }

    if (g.longPressed || g.moved) return;

    const now = Date.now();
    const isDoubleTap =
      now - lastTapRef.current.time < 320 &&
      Math.hypot(e.clientX - lastTapRef.current.x, e.clientY - lastTapRef.current.y) < 26;

    lastTapRef.current = { time: now, x: e.clientX, y: e.clientY };
    showRippleAt(e.clientX, e.clientY);

    if (pointerMode === 'trackpad') {
      if (rightClickArmed) {
        dispatchCommand({ type: 'click', button: 'right' });
        setRightClickArmed(false);
      } else if (isDoubleTap) {
        dispatchCommand({ type: 'double-click' });
      } else {
        dispatchCommand({ type: 'click', button: 'left' });
      }
      return;
    }

    const coords = getNormalizedCoords(e.clientX, e.clientY);
    if (!coords) return;

    if (rightClickArmed) {
      dispatchCommand({ type: 'click', button: 'right', x: coords.x, y: coords.y });
      setRightClickArmed(false);
    } else if (isDoubleTap) {
      dispatchCommand({ type: 'double-click', x: coords.x, y: coords.y });
    } else {
      dispatchCommand({ type: 'click', button: 'left', x: coords.x, y: coords.y });
    }
  };

  const handleSendText = (e: React.FormEvent) => {
    e.preventDefault();
    if (!textInput) return;
    dispatchCommand({ type: 'text', text: textInput });
    setTextInput('');
  };

  // Compute safe on-screen coordinates for the floating 3x magnifier lens
  const stageWidth = stageRef.current?.clientWidth || 360;
  const lensLeft = magnifier
    ? Math.max(12, Math.min(stageWidth - LENS_SIZE - 12, magnifier.stageX - LENS_SIZE / 2))
    : 0;
  const lensAbove = magnifier ? magnifier.stageY >= LENS_SIZE + 34 : true;
  const lensTop = magnifier
    ? lensAbove
      ? magnifier.stageY - LENS_SIZE - 26
      : magnifier.stageY + 30
    : 0;

  const showBars = !immersiveMode || hudVisible;

  const topBarContent = (
    <div
      className={`px-3 py-2 border-b border-border flex items-center justify-between gap-2 flex-shrink-0 ${
        immersiveMode
          ? 'absolute inset-x-0 top-0 z-30 bg-card/85 backdrop-blur-md shadow-xl'
          : 'bg-card/95'
      }`}
    >
      <div className="flex items-center gap-2 min-w-0">
        <span
          className={`w-2.5 h-2.5 rounded-full flex-shrink-0 ${
            status === 'live'
              ? 'bg-emerald-400 animate-pulse'
              : status === 'connecting'
              ? 'bg-amber-400 animate-bounce'
              : 'bg-red-500'
          }`}
        />
        <div className="min-w-0">
          <h2 className="text-xs sm:text-sm font-bold text-foreground truncate">
            {pcName || 'Escritorio en Vivo'}
          </h2>
          <p className="text-[10px] text-muted-foreground truncate">
            {status === 'live'
              ? `En vivo • ${fpsCount > 0 ? `${fpsCount} FPS` : 'Ahorro'} • ${
                  pointerMode === 'direct' ? 'Toque directo' : 'Modo Trackpad'
                }`
              : status === 'connecting'
              ? 'Conectando transmisión local...'
              : 'Transmisión pausada • Toca reconectar'}
          </p>
        </div>
      </div>

      <div className="flex items-center gap-1.5 flex-shrink-0">
        {monitors.length > 1 && (
          <button
            type="button"
            onClick={() => setMonitorIndex((i) => (i + 1) % monitors.length)}
            className="h-8 px-2 rounded-lg border border-border bg-muted/60 text-[11px] font-semibold text-foreground flex items-center gap-1 active:bg-muted"
            aria-label="Cambiar monitor"
          >
            <MonitorIcon className="w-3.5 h-3.5 text-primary" />
            <span>P{monitorIndex + 1}</span>
          </button>
        )}

        <button
          type="button"
          onClick={cyclePreset}
          title={PRESETS[preset].label}
          aria-label="Cambiar calidad y FPS"
          className={`h-8 px-2.5 rounded-lg border text-[11px] font-semibold active:bg-muted ${
            preset === 'fluid60' || preset === 'ultra'
              ? 'border-emerald-500/40 bg-emerald-500/15 text-emerald-300'
              : 'border-border bg-muted/60 text-foreground'
          }`}
        >
          {PRESETS[preset].shortLabel}
        </button>

        <button
          type="button"
          onClick={toggleImmersiveFullscreen}
          title={immersiveMode ? 'Salir de pantalla completa' : 'Pantalla completa horizontal'}
          aria-label={immersiveMode ? 'Salir de pantalla completa' : 'Pantalla completa horizontal'}
          className={`w-8 h-8 rounded-lg border flex items-center justify-center text-sm font-bold active:bg-muted ${
            immersiveMode
              ? 'border-primary bg-primary/20 text-primary'
              : 'border-border bg-muted/60 text-foreground'
          }`}
        >
          ⛶
        </button>

        {immersiveMode && (
          <button
            type="button"
            onClick={() => setHudVisible(false)}
            aria-label="Ocultar herramientas"
            className="h-8 px-2 rounded-lg border border-border bg-muted/60 text-[11px] font-semibold text-foreground active:bg-muted"
          >
            Ocultar
          </button>
        )}

        <button
          type="button"
          onClick={() => setReconnectSeed((s) => s + 1)}
          className="w-8 h-8 rounded-lg border border-border bg-muted/60 flex items-center justify-center text-muted-foreground active:bg-muted"
          aria-label="Reconectar transmisión"
        >
          <RefreshCwIcon className={`w-3.5 h-3.5 ${status === 'connecting' ? 'animate-spin' : ''}`} />
        </button>

        <button
          type="button"
          onClick={handleClose}
          className="w-8 h-8 rounded-lg bg-destructive/20 border border-destructive/40 flex items-center justify-center text-destructive active:bg-destructive/30"
          aria-label="Cerrar escritorio en vivo"
        >
          <XIcon className="w-4 h-4" />
        </button>
      </div>
    </div>
  );

  const bottomBarContent = (
    <div
      className={
        immersiveMode
          ? 'absolute inset-x-0 bottom-0 z-30 bg-card/85 backdrop-blur-md border-t border-border shadow-2xl'
          : 'flex-shrink-0'
      }
    >
      {/* Optional Remote Keyboard Input Bar */}
      {showKeyboardBar && (
        <form
          onSubmit={handleSendText}
          className="px-3 py-2 bg-card/95 border-t border-border flex items-center gap-2"
        >
          <input
            type="text"
            value={textInput}
            onChange={(e) => setTextInput(e.target.value)}
            placeholder="Escribe texto o contraseña para enviar al PC..."
            autoFocus
            autoComplete="off"
            autoCapitalize="none"
            spellCheck={false}
            className="flex-1 min-w-0 h-10 px-3 rounded-xl border border-border bg-input text-sm text-foreground placeholder:text-muted-foreground/60"
          />
          <button
            type="submit"
            disabled={!textInput}
            className="h-10 px-3.5 rounded-xl text-xs font-semibold bg-primary text-primary-foreground disabled:opacity-40"
          >
            Enviar
          </button>
          <button
            type="button"
            onClick={() => dispatchCommand({ type: 'key', key: 'backspace' })}
            className="h-10 px-2.5 rounded-xl border border-border bg-muted text-xs font-semibold text-foreground active:brightness-90"
            aria-label="Borrar carácter"
          >
            ⌫
          </button>
          <button
            type="button"
            onClick={() => dispatchCommand({ type: 'key', key: 'enter' })}
            className="h-10 px-3 rounded-xl border border-border bg-muted text-xs font-semibold text-foreground active:brightness-90"
          >
            ↵
          </button>
        </form>
      )}

      {/* Bottom Interactive Controls & Quick Windows Keys */}
      <div className="px-3 py-2 bg-card/95 border-t border-border space-y-2">
        <div className="grid grid-cols-6 gap-1.5">
          <button
            type="button"
            onClick={() => setPointerMode((m) => (m === 'direct' ? 'trackpad' : 'direct'))}
            className={`h-9 rounded-xl border text-[10px] sm:text-[11px] font-semibold transition-colors truncate px-1 ${
              pointerMode === 'trackpad'
                ? 'border-primary bg-primary/20 text-primary'
                : 'border-border bg-muted/60 text-foreground'
            }`}
          >
            {pointerMode === 'direct' ? '👆 Directo' : '🖱️ Pad'}
          </button>

          <button
            type="button"
            onClick={() => setMagnifierEnabled((v) => !v)}
            disabled={pointerMode === 'trackpad'}
            aria-pressed={magnifierEnabled}
            aria-label="Lupa de precisión 3x"
            className={`h-9 rounded-xl border text-[10px] sm:text-[11px] font-semibold transition-colors disabled:opacity-35 truncate px-1 ${
              magnifierEnabled && pointerMode === 'direct'
                ? 'border-sky-500/60 bg-sky-500/20 text-sky-300'
                : 'border-border bg-muted/60 text-foreground'
            }`}
          >
            🔍 Lupa
          </button>

          <button
            type="button"
            onClick={() => {
              if (pointerMode === 'trackpad') {
                dispatchCommand({ type: 'click', button: 'right' });
              } else {
                setRightClickArmed((v) => !v);
                setDragArmed(false);
              }
            }}
            className={`h-9 rounded-xl border text-[10px] sm:text-[11px] font-semibold transition-colors truncate px-1 ${
              rightClickArmed
                ? 'border-primary bg-primary text-primary-foreground'
                : 'border-border bg-muted/60 text-foreground active:bg-muted'
            }`}
          >
            Clic Der.
          </button>

          <button
            type="button"
            onClick={() => {
              setDragArmed((v) => !v);
              setRightClickArmed(false);
            }}
            disabled={pointerMode === 'trackpad' || zoom > 1.02}
            className={`h-9 rounded-xl border text-[10px] sm:text-[11px] font-semibold transition-colors disabled:opacity-35 truncate px-1 ${
              dragArmed
                ? 'border-primary bg-primary text-primary-foreground'
                : 'border-border bg-muted/60 text-foreground active:bg-muted'
            }`}
          >
            Arrastrar
          </button>

          <button
            type="button"
            onClick={() => setShowKeyboardBar((v) => !v)}
            className={`h-9 rounded-xl border text-[10px] sm:text-[11px] font-semibold transition-colors truncate px-1 ${
              showKeyboardBar
                ? 'border-primary bg-primary/20 text-primary'
                : 'border-border bg-muted/60 text-foreground active:bg-muted'
            }`}
          >
            ⌨️ Teclado
          </button>

          <div className="grid grid-cols-2 rounded-xl border border-border overflow-hidden bg-muted/60 divide-x divide-border">
            <button
              type="button"
              onClick={() => dispatchCommand({ type: 'scroll', deltaY: 240 })}
              className="h-9 text-xs font-bold text-foreground active:bg-muted"
              aria-label="Scroll arriba"
            >
              ↑
            </button>
            <button
              type="button"
              onClick={() => dispatchCommand({ type: 'scroll', deltaY: -240 })}
              className="h-9 text-xs font-bold text-foreground active:bg-muted"
              aria-label="Scroll abajo"
            >
              ↓
            </button>
          </div>
        </div>

        {/* Quick Windows System Shortcuts Strip */}
        <div className="flex items-center gap-1.5 overflow-x-auto no-scrollbar pb-0.5">
          {[
            { label: '⊞ Inicio', key: 'win' },
            { label: 'Escritorio', key: 'show-desktop' },
            { label: 'Alt+Tab', key: 'alt-tab' },
            { label: 'Esc', key: 'escape' },
            { label: 'Enter', key: 'enter' },
            { label: 'Copiar', key: 'copy' },
            { label: 'Pegar', key: 'paste' },
            { label: '✕ Cerrar app', key: 'close-window' },
          ].map((item) => (
            <button
              key={item.key}
              type="button"
              onClick={() => dispatchCommand({ type: 'key', key: item.key })}
              className="px-2.5 h-8 rounded-lg border border-border bg-background/60 text-[11px] font-medium text-muted-foreground hover:text-foreground active:bg-muted whitespace-nowrap flex-shrink-0"
            >
              {item.label}
            </button>
          ))}
        </div>
      </div>
    </div>
  );

  return (
    <div
      className="fixed inset-0 z-50 bg-black flex flex-col select-none"
      role="dialog"
      aria-modal="true"
      aria-label="Escritorio en vivo"
    >
      {showBars && topBarContent}

      {/* Interactive Desktop Viewport (100% edge-to-edge in immersive mode) */}
      <div
        ref={stageRef}
        onPointerDown={handlePointerDown}
        onPointerMove={handlePointerMove}
        onPointerUp={handlePointerUp}
        onPointerCancel={() => {
          clearLongPress();
          gestureStartRef.current.magnifying = false;
          setMagnifier(null);
          pointersRef.current.clear();
        }}
        className="relative flex-1 bg-black overflow-hidden flex items-center justify-center touch-none"
      >
        <canvas
          ref={canvasRef}
          width={1280}
          height={720}
          aria-label="Pantalla del PC"
          style={{
            transform: `translate3d(${pan.x}px, ${pan.y}px, 0) scale(${zoom})`,
            transformOrigin: 'center center',
          }}
          className={`max-w-full max-h-full w-auto h-auto object-contain select-none pointer-events-none transition-opacity duration-150 ${
            status === 'live' ? 'opacity-100' : 'opacity-35'
          }`}
        />

        {/* Floating Precision 3x Magnifier Lens above the thumb */}
        {magnifier && (
          <div
            data-testid="precision-magnifier"
            style={{
              left: lensLeft,
              top: lensTop,
              width: LENS_SIZE,
              height: LENS_SIZE,
            }}
            className="pointer-events-none absolute z-40 rounded-full overflow-hidden border-2 border-sky-400 shadow-[0_0_24px_rgba(56,189,248,0.45)] bg-black"
          >
            <canvas
              ref={magnifierCanvasRef}
              width={LENS_SIZE}
              height={LENS_SIZE}
              className="w-full h-full block"
            />
            <span className="absolute bottom-1 left-1/2 -translate-x-1/2 px-1.5 py-0.2 rounded-full bg-black/75 text-[9px] font-mono font-bold text-sky-300">
              3x
            </span>
          </div>
        )}

        {tapRipple && (
          <span
            style={{ left: tapRipple.x - 14, top: tapRipple.y - 14 }}
            className="pointer-events-none absolute w-7 h-7 rounded-full border-2 border-primary bg-primary/25 animate-ping"
          />
        )}

        {status !== 'live' && (
          <div className="absolute inset-0 flex flex-col items-center justify-center p-6 text-center pointer-events-none">
            <div className="bg-card/90 border border-border rounded-2xl px-5 py-4 max-w-xs shadow-2xl space-y-2 pointer-events-auto">
              <p className="text-sm font-semibold text-foreground">
                {status === 'connecting'
                  ? 'Abriendo ventana de escritorio...'
                  : 'No se pudo recibir video del PC'}
              </p>
              <p className="text-xs text-muted-foreground">
                {status === 'connecting'
                  ? 'Conectando en red local de baja latencia'
                  : 'Verifica que PC Remote Hub esté actualizado en tu PC y en la misma red Wi-Fi.'}
              </p>
              {status === 'error' && (
                <button
                  type="button"
                  onClick={() => setReconnectSeed((s) => s + 1)}
                  className="mt-1 px-4 py-2 rounded-xl text-xs font-semibold bg-primary text-primary-foreground"
                >
                  Reintentar conexión
                </button>
              )}
            </div>
          </div>
        )}

        {/* Minimal semi-transparent floating HUD toggle when in immersive mode with bars hidden */}
        {immersiveMode && !hudVisible && (
          <div
            className="absolute right-3 top-3 z-30 flex items-center gap-1 bg-black/55 hover:bg-black/80 active:bg-black/90 backdrop-blur-md border border-white/15 rounded-full px-1.5 py-1 shadow-lg opacity-55 hover:opacity-100 active:opacity-100 transition-opacity"
            onPointerDown={(e) => e.stopPropagation()}
          >
            <button
              type="button"
              onClick={() => setHudVisible(true)}
              aria-label="Mostrar herramientas"
              className="h-7 px-2.5 rounded-full text-[11px] font-semibold text-white/95 active:bg-white/15"
            >
              ☰ Menú
            </button>
            <button
              type="button"
              onClick={toggleImmersiveFullscreen}
              aria-label="Salir de pantalla completa"
              className="w-7 h-7 rounded-full text-xs font-bold text-white/90 active:bg-white/15 flex items-center justify-center"
            >
              ⛶
            </button>
          </div>
        )}

        {/* Floating Zoom Pills (hidden while immersive HUD is tucked away so 100% of screen stays clear) */}
        {showBars && (
          <div
            className={`absolute right-3 flex items-center gap-1 bg-card/85 backdrop-blur-md border border-border rounded-xl p-1 shadow-lg ${
              immersiveMode ? 'bottom-28' : 'bottom-3'
            }`}
            onPointerDown={(e) => e.stopPropagation()}
          >
            <button
              type="button"
              onClick={() => applyZoom(zoom - 0.5)}
              disabled={zoom <= 1}
              className="w-7 h-7 rounded-lg text-xs font-bold text-foreground disabled:opacity-35 active:bg-muted"
              aria-label="Alejar zoom"
            >
              −
            </button>
            <button
              type="button"
              onClick={() => {
                setZoom(1);
                setPan({ x: 0, y: 0 });
              }}
              className="px-2 h-7 rounded-lg text-[11px] font-mono font-semibold text-primary active:bg-muted"
            >
              {Math.round(zoom * 100)}%
            </button>
            <button
              type="button"
              onClick={() => applyZoom(zoom + 0.5)}
              disabled={zoom >= 3.5}
              className="w-7 h-7 rounded-lg text-xs font-bold text-foreground disabled:opacity-35 active:bg-muted"
              aria-label="Acercar zoom"
            >
              +
            </button>
          </div>
        )}
      </div>

      {showBars && bottomBarContent}
    </div>
  );
}
