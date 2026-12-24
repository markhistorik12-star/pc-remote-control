import { Capacitor, registerPlugin, type PluginListenerHandle } from '@capacitor/core';

interface TlsTrustPluginApi {
  getLanInfo(): Promise<{ ips?: string[] }>;
  setPinnedHosts(options: { pins: Record<string, string> }): Promise<{ count: number }>;
  pinHost(options: { ip: string; fingerprint: string }): Promise<{ pinned: boolean }>;
  probeHost(options: {
    ip: string;
    port: number;
    autoPin?: boolean;
    nonce?: string;
    timeoutMs?: number;
  }): Promise<{
    found: boolean;
    hostname?: string;
    ip?: string;
    port?: number;
    version?: string;
    fingerprint?: string;
    proof?: string;
  }>;
  requestJson(options: {
    ip: string;
    port: number;
    endpoint: string;
    method: 'GET' | 'POST';
    token: string;
    bodyJson?: string;
    timeoutMs?: number;
  }): Promise<{ status: number; body: string }>;
  uploadFile(options: {
    ip: string;
    port: number;
    token: string;
    root: string;
    path?: string;
    fileName: string;
    mimeType: string;
    base64Data: string;
    timeoutMs?: number;
  }): Promise<{ status: number; body: string }>;
  uploadChunk(options: {
    ip: string;
    port: number;
    token: string;
    uploadId: string;
    offset: string;
    base64Chunk: string;
    timeoutMs?: number;
  }): Promise<{ status: number; body: string }>;
  downloadFile(options: {
    ip: string;
    port: number;
    token: string;
    root: string;
    path: string;
    timeoutMs?: number;
  }): Promise<{ status: number; contentType?: string; base64Data?: string; errorBody?: string }>;
  downloadFileToDevice(options: {
    ip: string;
    port: number;
    token: string;
    root: string;
    path: string;
    fileName: string;
  }): Promise<{ status: number; savedLocation?: string; size?: number; errorBody?: string }>;
  bridgeFile(options: {
    sourceIp: string;
    sourcePort: number;
    sourceToken: string;
    sourceRoot: string;
    sourcePath: string;
    targetIp: string;
    targetPort: number;
    targetToken: string;
    targetRoot: string;
    targetPath?: string;
    fileName: string;
  }): Promise<{ status: number; body: string }>;
  startDesktopProxy(options: {
    ip: string;
    port: number;
    pathAndQuery: string;
  }): Promise<{ wsUrl: string }>;
  stopDesktopProxy(): Promise<{ closed: boolean }>;
  connectDesktopWs(options: {
    ip: string;
    port: number;
    pathAndQuery: string;
  }): Promise<{ connecting: boolean }>;
  sendDesktopWs(options: { text: string }): Promise<{ sent: boolean }>;
  closeDesktopWs(): Promise<{ closed: boolean }>;
  addListener(
    eventName: 'desktopFrame',
    listenerFunc: (event: { data: string }) => void
  ): Promise<PluginListenerHandle>;
  addListener(
    eventName: 'desktopStatus',
    listenerFunc: (event: { status: 'live' | 'closed' | 'error' }) => void
  ): Promise<PluginListenerHandle>;
  addListener(
    eventName: 'transferProgress',
    listenerFunc: (event: { kind: 'download' | 'bridge'; percent: number }) => void
  ): Promise<PluginListenerHandle>;
}

const TlsTrustNative = registerPlugin<TlsTrustPluginApi>('TlsTrust');
const SHA256_HEX_REGEX = /^[0-9A-F]{64}$/;

export function normalizeSha256Fingerprint(raw?: string | null): string | undefined {
  if (!raw) return undefined;
  const clean = raw.replace(/:/g, '').trim().toUpperCase();
  return SHA256_HEX_REGEX.test(clean) ? clean : undefined;
}

export async function syncPinnedHosts(
  profiles: Array<{ ip: string; certFingerprint?: string }>
): Promise<void> {
  if (!Capacitor.isNativePlatform()) return;
  const pins: Record<string, string> = {};
  for (const p of profiles) {
    const fp = normalizeSha256Fingerprint(p.certFingerprint);
    if (p.ip && fp) {
      pins[p.ip.trim().toLowerCase()] = fp;
    }
  }
  try {
    await TlsTrustNative.setPinnedHosts({ pins });
  } catch {
    // Ignore native sync errors gracefully
  }
}

export async function pinHostCertificate(ip: string, fingerprint?: string): Promise<boolean> {
  const cleanFp = normalizeSha256Fingerprint(fingerprint);
  if (!cleanFp || !ip.trim()) return false;
  if (!Capacitor.isNativePlatform()) return true;
  try {
    await TlsTrustNative.pinHost({ ip: ip.trim(), fingerprint: cleanFp });
    return true;
  } catch {
    return false;
  }
}

export async function getLocalLanIps(): Promise<string[]> {
  if (!Capacitor.isNativePlatform()) {
    return [];
  }
  try {
    const res = await TlsTrustNative.getLanInfo();
    if (!Array.isArray(res?.ips)) return [];
    return res.ips
      .map((ip) => (typeof ip === 'string' ? ip.trim() : ''))
      .filter((ip) => /^(\d{1,3}\.){3}\d{1,3}$/.test(ip));
  } catch {
    return [];
  }
}

export async function probeLanPcTls(
  ip: string,
  port = 5050,
  autoPin = false,
  nonce?: string,
  timeoutMs?: number
): Promise<{
  found: boolean;
  hostname?: string;
  ip?: string;
  port?: number;
  version?: string;
  fingerprint?: string;
  proof?: string;
}> {
  if (!Capacitor.isNativePlatform()) {
    return { found: false };
  }
  try {
    return await TlsTrustNative.probeHost({ ip: ip.trim(), port, autoPin, nonce, timeoutMs });
  } catch {
    return { found: false };
  }
}

export async function nativePinnedRequestJson(options: {
  ip: string;
  port: number;
  endpoint: string;
  method: 'GET' | 'POST';
  token: string;
  bodyJson?: string;
  timeoutMs?: number;
}): Promise<{ status: number; body: string }> {
  return TlsTrustNative.requestJson(options);
}

export async function nativePinnedUploadFile(options: {
  ip: string;
  port: number;
  token: string;
  root: string;
  path?: string;
  fileName: string;
  mimeType: string;
  base64Data: string;
  timeoutMs?: number;
}): Promise<{ status: number; body: string }> {
  return TlsTrustNative.uploadFile(options);
}

export async function nativePinnedUploadChunk(options: {
  ip: string;
  port: number;
  token: string;
  uploadId: string;
  offset: string;
  base64Chunk: string;
  timeoutMs?: number;
}): Promise<{ status: number; body: string }> {
  return TlsTrustNative.uploadChunk(options);
}

export async function nativePinnedDownloadFile(options: {
  ip: string;
  port: number;
  token: string;
  root: string;
  path: string;
  timeoutMs?: number;
}): Promise<{ status: number; contentType?: string; base64Data?: string; errorBody?: string }> {
  return TlsTrustNative.downloadFile(options);
}

export async function nativePinnedDownloadFileToDevice(options: {
  ip: string;
  port: number;
  token: string;
  root: string;
  path: string;
  fileName: string;
}): Promise<{ status: number; savedLocation?: string; size?: number; errorBody?: string }> {
  return TlsTrustNative.downloadFileToDevice(options);
}

export async function nativePinnedBridgeFile(options: {
  sourceIp: string;
  sourcePort: number;
  sourceToken: string;
  sourceRoot: string;
  sourcePath: string;
  targetIp: string;
  targetPort: number;
  targetToken: string;
  targetRoot: string;
  targetPath?: string;
  fileName: string;
}): Promise<{ status: number; body: string }> {
  return TlsTrustNative.bridgeFile(options);
}

export function onNativeTransferProgress(
  expectedKind: 'download' | 'bridge',
  onPercent: (percent: number) => void
): Promise<PluginListenerHandle> {
  return TlsTrustNative.addListener('transferProgress', (ev) => {
    if (ev.kind === expectedKind && typeof ev.percent === 'number') {
      onPercent(Math.max(0, Math.min(100, Math.round(ev.percent))));
    }
  });
}

export const nativeDesktopWs = {
  startProxy: (ip: string, port: number, pathAndQuery: string) =>
    TlsTrustNative.startDesktopProxy({ ip: ip.trim(), port, pathAndQuery }),
  stopProxy: () => TlsTrustNative.stopDesktopProxy(),
  connect: (ip: string, port: number, pathAndQuery: string) =>
    TlsTrustNative.connectDesktopWs({ ip: ip.trim(), port, pathAndQuery }),
  send: (text: string) => TlsTrustNative.sendDesktopWs({ text }),
  close: () => TlsTrustNative.closeDesktopWs(),
  onFrame: (listener: (event: { data: string }) => void) =>
    TlsTrustNative.addListener('desktopFrame', listener),
  onStatus: (listener: (event: { status: 'live' | 'closed' | 'error' }) => void) =>
    TlsTrustNative.addListener('desktopStatus', listener),
};
