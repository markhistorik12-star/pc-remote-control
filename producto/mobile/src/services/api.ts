export interface ApiResponse {
  success: boolean;
  message: string;
}

export interface DiscoveredPc {
  hostname: string;
  ip: string;
  port: number;
  version?: string;
}

export interface AppItem {
  id: string;
  name: string;
  launchTarget?: string;
  exePath: string;
  arguments: string;
  kind: 'browser' | 'steam' | 'port' | 'game' | 'notepad' | 'standard';
  selected: boolean;
  isRunning?: boolean;
}

export type NotepadSaveLocation = 'desktop' | 'documents';

export function isNotepadApp(app: AppItem): boolean {
  if (app.kind === 'notepad') return true;
  const cleanName = app.name.trim().toLowerCase();
  if (cleanName === 'bloc de notas' || cleanName === 'notepad') return true;
  const target = `${app.exePath || ''} ${app.launchTarget || ''}`.toLowerCase();
  return target.includes('notepad.exe') || target.includes('windowsnotepad');
}

const VALID_HOST_REGEX = /^[a-zA-Z0-9.-]+$/;

export function isValidTargetEndpoint(ip: string, port: number): boolean {
  const cleanIp = ip.trim();
  if (!cleanIp || cleanIp.length > 253 || !VALID_HOST_REGEX.test(cleanIp)) {
    return false;
  }
  if (!Number.isInteger(port) || port < 1 || port > 65535) {
    return false;
  }
  return true;
}

export function getAppIconUrl(ip: string, port: number, token: string, appId: string): string {
  const cleanIp = ip.trim();
  const cleanPort = Number(port);
  if (!isValidTargetEndpoint(cleanIp, cleanPort) || !token.trim() || !appId.trim()) {
    return '';
  }
  return `http://${cleanIp}:${cleanPort}/api/apps/icon/${encodeURIComponent(appId)}?token=${encodeURIComponent(token.trim())}`;
}

export interface SteamAccount {
  steamId: string;
  accountName: string;
  personaName: string;
  isAutoLogin: boolean;
  timestamp: number;
}

export type BrowserAction =
  | 'reload'
  | 'prev-tab'
  | 'next-tab'
  | 'close-tab'
  | 'reopen-tab'
  | 'zoom-in'
  | 'zoom-out'
  | 'zoom-reset'
  | 'back'
  | 'forward'
  | 'incognito';

export interface MonitorInfo {
  index: number;
  name: string;
  x: number;
  y: number;
  width: number;
  height: number;
  isPrimary: boolean;
}

export interface DesktopInputPayload {
  type: 'move' | 'click' | 'double-click' | 'down' | 'up' | 'scroll' | 'text' | 'key' | 'config';
  monitorIndex?: number;
  x?: number;
  y?: number;
  deltaX?: number;
  deltaY?: number;
  relative?: boolean;
  button?: 'left' | 'right' | 'middle';
  key?: string;
  text?: string;
  quality?: number;
  maxWidth?: number;
  fps?: number;
}

export function getDesktopWsUrl(
  ip: string,
  port: number,
  token: string,
  options?: { monitor?: number; quality?: number; maxWidth?: number; fps?: number }
): string {
  const cleanIp = ip.trim();
  const cleanPort = Number(port);
  const cleanToken = token.trim();
  if (!isValidTargetEndpoint(cleanIp, cleanPort) || !cleanToken) {
    return '';
  }
  const params = new URLSearchParams({
    token: cleanToken,
    monitor: String(options?.monitor ?? 0),
    quality: String(options?.quality ?? 58),
    maxWidth: String(options?.maxWidth ?? 1280),
    fps: String(options?.fps ?? 15),
  });
  return `ws://${cleanIp}:${cleanPort}/api/desktop/ws?${params.toString()}`;
}

async function requestApi<T = ApiResponse>(
  ip: string,
  port: number,
  token: string,
  endpoint: string,
  method: 'GET' | 'POST' = 'POST',
  body?: object,
  timeoutMs = 8000
): Promise<T & ApiResponse> {
  const cleanIp = ip.trim();
  const cleanPort = Number(port);
  if (!isValidTargetEndpoint(cleanIp, cleanPort)) {
    return {
      success: false,
      message: 'Dirección IP o puerto no válidos.',
    } as T & ApiResponse;
  }

  const url = `http://${cleanIp}:${cleanPort}${endpoint}`;
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);

  try {
    const init: RequestInit = {
      method,
      headers: {
        'Content-Type': 'application/json',
        Authorization: `Bearer ${token.trim()}`,
      },
      signal: controller.signal,
    };
    if (method !== 'GET' && body !== undefined) {
      init.body = JSON.stringify(body);
    }

    const res = await fetch(url, init);
    const data = await res.json();
    if (!res.ok) {
      return {
        ...data,
        success: false,
        message: data?.message || `Error HTTP ${res.status}`,
      };
    }
    return { success: true, message: data?.message || 'OK', ...data };
  } catch {
    return {
      success: false,
      message: 'No se pudo conectar con el PC. Verifica que esté encendido y en el mismo Wi-Fi.',
    } as T & ApiResponse;
  } finally {
    clearTimeout(timer);
  }
}

export async function verifyConnection(
  ip: string,
  port: number,
  token: string
): Promise<ApiResponse & { hostname?: string; steamInstalled?: boolean }> {
  return requestApi(ip, port, token, '/api/pair/verify', 'POST', {});
}

export async function checkHealth(
  ip: string,
  port: number,
  token: string
): Promise<ApiResponse & { hostname?: string; steamInstalled?: boolean }> {
  return requestApi(ip, port, token, '/health', 'GET');
}

export const shutdown = (ip: string, port: number, token: string) =>
  requestApi(ip, port, token, '/api/shutdown', 'POST');

export const restart = (ip: string, port: number, token: string) =>
  requestApi(ip, port, token, '/api/restart', 'POST');

export const lock = (ip: string, port: number, token: string) =>
  requestApi(ip, port, token, '/api/lock', 'POST');

export const suspend = (ip: string, port: number, token: string) =>
  requestApi(ip, port, token, '/api/suspend', 'POST');

export async function getSelectedApps(
  ip: string,
  port: number,
  token: string
): Promise<{ success: boolean; apps: AppItem[]; message?: string }> {
  const res = await requestApi<{ apps?: AppItem[] }>(ip, port, token, '/api/apps/selected', 'GET');
  return { success: res.success, apps: res.apps || [], message: res.message };
}

export async function getRunningApps(
  ip: string,
  port: number,
  token: string
): Promise<{ success: boolean; runningIds: string[]; message?: string }> {
  const res = await requestApi<{ runningIds?: string[] }>(
    ip,
    port,
    token,
    '/api/apps/running',
    'GET',
    undefined,
    4000
  );
  return { success: res.success, runningIds: res.runningIds || [], message: res.message };
}

export async function getAppCatalog(
  ip: string,
  port: number,
  token: string,
  forceRefresh = false
): Promise<{ success: boolean; apps: AppItem[]; message?: string }> {
  const suffix = forceRefresh ? '?refresh=1' : '';
  const res = await requestApi<{ apps?: AppItem[] }>(
    ip,
    port,
    token,
    `/api/apps/catalog${suffix}`,
    'GET',
    undefined,
    15000
  );
  return { success: res.success, apps: res.apps || [], message: res.message };
}

export async function addCustomApp(
  ip: string,
  port: number,
  token: string,
  name: string,
  exePath: string
): Promise<{ success: boolean; app?: AppItem; message: string }> {
  return requestApi<{ app?: AppItem }>(ip, port, token, '/api/apps/custom', 'POST', { name, exePath });
}

export async function addCustomScanFolder(
  ip: string,
  port: number,
  token: string,
  folderPath: string
): Promise<{ success: boolean; apps: AppItem[]; message: string }> {
  const res = await requestApi<{ apps?: AppItem[] }>(
    ip,
    port,
    token,
    '/api/apps/custom-folder',
    'POST',
    { folderPath },
    20000
  );
  return { success: res.success, apps: res.apps || [], message: res.message };
}

export async function saveSelectedApps(
  ip: string,
  port: number,
  token: string,
  selectedIds: string[]
): Promise<{ success: boolean; apps: AppItem[]; message: string }> {
  const res = await requestApi<{ apps?: AppItem[] }>(ip, port, token, '/api/apps/selected', 'POST', {
    selectedIds,
  });
  return { success: res.success, apps: res.apps || [], message: res.message };
}

export const openApp = (ip: string, port: number, token: string, id: string) =>
  requestApi(ip, port, token, '/api/apps/open', 'POST', { id });

export const closeApp = (ip: string, port: number, token: string, id: string) =>
  requestApi(ip, port, token, '/api/apps/close', 'POST', { id });

export const browserNavigate = (
  ip: string,
  port: number,
  token: string,
  browserId: string | undefined,
  query: string,
  incognito = false
) => requestApi(ip, port, token, '/api/browser/navigate', 'POST', { browserId, query, incognito });

export const browserAction = (
  ip: string,
  port: number,
  token: string,
  browserId: string | undefined,
  action: BrowserAction
) => requestApi(ip, port, token, '/api/browser/action', 'POST', { browserId, action });

export const notepadSave = (
  ip: string,
  port: number,
  token: string,
  payload: {
    fileName?: string;
    content: string;
    location?: NotepadSaveLocation;
    openInNotepad?: boolean;
  }
) =>
  requestApi<{ savedPath?: string }>(ip, port, token, '/api/notepad/save', 'POST', payload);

export const notepadPreview = (ip: string, port: number, token: string, content: string) =>
  requestApi(ip, port, token, '/api/notepad/preview', 'POST', { content });

export const notepadDiscard = (ip: string, port: number, token: string) =>
  requestApi(ip, port, token, '/api/notepad/discard', 'POST', {});

export async function getSteamAccounts(
  ip: string,
  port: number,
  token: string
): Promise<{ success: boolean; accounts: SteamAccount[]; message?: string }> {
  const res = await requestApi<{ accounts?: SteamAccount[] }>(ip, port, token, '/api/steam/accounts', 'GET');
  return { success: res.success, accounts: res.accounts || [], message: res.message };
}

export const launchSteamAccount = (ip: string, port: number, token: string, accountName: string) =>
  requestApi(ip, port, token, '/api/steam/launch', 'POST', { accountName });

export async function getDesktopMonitors(
  ip: string,
  port: number,
  token: string
): Promise<{ success: boolean; monitors: MonitorInfo[]; message?: string }> {
  const res = await requestApi<{ monitors?: MonitorInfo[] }>(
    ip,
    port,
    token,
    '/api/desktop/monitors',
    'GET'
  );
  return { success: res.success, monitors: res.monitors || [], message: res.message };
}

export const sendDesktopInput = (
  ip: string,
  port: number,
  token: string,
  payload: DesktopInputPayload
) => requestApi(ip, port, token, '/api/desktop/input', 'POST', payload);

export type FileRootKey = 'received' | 'downloads' | 'desktop' | 'documents' | 'pictures';

export interface FileEntryItem {
  name: string;
  relativePath: string;
  isDirectory: boolean;
  size: number;
  modifiedAt: number;
}

export async function listPcFiles(
  ip: string,
  port: number,
  token: string,
  root: FileRootKey,
  path = ''
): Promise<{
  success: boolean;
  message?: string;
  root: string;
  currentPath: string;
  entries: FileEntryItem[];
}> {
  const params = new URLSearchParams({ root, path });
  const res = await requestApi<{
    root?: string;
    currentPath?: string;
    entries?: FileEntryItem[];
  }>(ip, port, token, `/api/files/list?${params.toString()}`, 'GET', undefined, 10000);
  return {
    success: res.success,
    message: res.message,
    root: res.root || root,
    currentPath: res.currentPath || path,
    entries: res.entries || [],
  };
}

export function getFileDownloadUrl(
  ip: string,
  port: number,
  token: string,
  root: FileRootKey,
  relativePath: string
): string {
  const cleanIp = ip.trim();
  const cleanPort = Number(port);
  const cleanToken = token.trim();
  if (!isValidTargetEndpoint(cleanIp, cleanPort) || !cleanToken || !relativePath.trim()) {
    return '';
  }
  const params = new URLSearchParams({
    root,
    path: relativePath,
    token: cleanToken,
  });
  return `http://${cleanIp}:${cleanPort}/api/files/download?${params.toString()}`;
}

export const openPcFolder = (
  ip: string,
  port: number,
  token: string,
  root: FileRootKey,
  path = ''
) => requestApi(ip, port, token, '/api/files/open-folder', 'POST', { root, path });

export const BRIDGE_MAX_BYTES = 20 * 1024 * 1024; // 20 MB max for Phone-as-Bridge PC <-> PC transfer

export function uploadFileToPc(
  ip: string,
  port: number,
  token: string,
  file: Blob | File,
  root: FileRootKey = 'received',
  path = '',
  onProgress?: (percent: number) => void,
  overrideFileName?: string
): Promise<ApiResponse & { fileName?: string; relativePath?: string; size?: number }> {
  const cleanIp = ip.trim();
  const cleanPort = Number(port);
  if (!isValidTargetEndpoint(cleanIp, cleanPort)) {
    return Promise.resolve({ success: false, message: 'Dirección IP o puerto no válidos.' });
  }

  const finalName = overrideFileName || (file instanceof File ? file.name : 'archivo.bin');

  return new Promise((resolve) => {
    const xhr = new XMLHttpRequest();
    xhr.open('POST', `http://${cleanIp}:${cleanPort}/api/files/upload`);
    xhr.setRequestHeader('Authorization', `Bearer ${token.trim()}`);
    xhr.timeout = 180000;

    xhr.upload.onprogress = (ev) => {
      if (ev.lengthComputable && ev.total > 0 && onProgress) {
        onProgress(Math.min(100, Math.round((ev.loaded / ev.total) * 100)));
      }
    };

    xhr.onload = () => {
      try {
        const data = JSON.parse(xhr.responseText);
        if (xhr.status >= 200 && xhr.status < 300) {
          resolve({ success: true, message: data?.message || 'Archivo enviado', ...data });
        } else {
          resolve({ success: false, message: data?.message || `Error HTTP ${xhr.status}` });
        }
      } catch {
        resolve({
          success: xhr.status >= 200 && xhr.status < 300,
          message: xhr.status >= 200 && xhr.status < 300 ? 'Archivo enviado' : `Error HTTP ${xhr.status}`,
        });
      }
    };

    xhr.onerror = () => {
      resolve({
        success: false,
        message: 'No se pudo enviar el archivo. Verifica la conexión Wi-Fi con el PC.',
      });
    };

    xhr.ontimeout = () => {
      resolve({ success: false, message: 'Tiempo de espera agotado al subir el archivo.' });
    };

    const formData = new FormData();
    formData.append('root', root);
    if (path) formData.append('path', path);
    formData.append('file', file, finalName);
    xhr.send(formData);
  });
}

export function downloadFileBlobFromPc(
  ip: string,
  port: number,
  token: string,
  root: FileRootKey,
  relativePath: string,
  onProgress?: (percent: number) => void
): Promise<{ success: boolean; blob?: Blob; message: string }> {
  const cleanIp = ip.trim();
  const cleanPort = Number(port);
  const cleanToken = token.trim();
  if (!isValidTargetEndpoint(cleanIp, cleanPort) || !cleanToken || !relativePath.trim()) {
    return Promise.resolve({ success: false, message: 'Parámetros de descarga no válidos.' });
  }

  return new Promise((resolve) => {
    let settled = false;
    const finish = (res: { success: boolean; blob?: Blob; message: string }) => {
      if (settled) return;
      settled = true;
      resolve(res);
    };

    const params = new URLSearchParams({ root, path: relativePath });
    const xhr = new XMLHttpRequest();
    xhr.open('GET', `http://${cleanIp}:${cleanPort}/api/files/download?${params.toString()}`);
    xhr.setRequestHeader('Authorization', `Bearer ${cleanToken}`);
    xhr.responseType = 'blob';
    xhr.timeout = 120000;

    xhr.onprogress = (ev) => {
      if ((ev.lengthComputable && ev.total > BRIDGE_MAX_BYTES) || ev.loaded > BRIDGE_MAX_BYTES) {
        xhr.abort();
        finish({
          success: false,
          message: 'El archivo supera el límite de 20 MB del modo puente.',
        });
        return;
      }
      if (ev.lengthComputable && ev.total > 0 && onProgress) {
        onProgress(Math.min(100, Math.round((ev.loaded / ev.total) * 100)));
      }
    };

    xhr.onload = () => {
      if (xhr.status >= 200 && xhr.status < 300) {
        const blob = xhr.response as Blob | null;
        if (!blob || blob.size === 0) {
          finish({ success: false, message: 'El archivo recibido está vacío.' });
          return;
        }
        if (blob.size > BRIDGE_MAX_BYTES) {
          finish({
            success: false,
            message: 'El archivo supera el límite de 20 MB del modo puente.',
          });
          return;
        }
        finish({ success: true, blob, message: 'Archivo descargado en memoria.' });
      } else {
        finish({ success: false, message: `Error HTTP ${xhr.status} al leer el archivo del PC origen.` });
      }
    };

    xhr.onerror = () => {
      finish({ success: false, message: 'No se pudo descargar el archivo desde el PC origen.' });
    };

    xhr.ontimeout = () => {
      finish({ success: false, message: 'Tiempo de espera agotado al recibir del PC origen.' });
    };

    xhr.send();
  });
}

export function parseQrPairingString(raw: string): { ip: string; port: number; token: string; hostname?: string } | null {
  try {
    const trimmed = raw.trim();
    if (!trimmed.toLowerCase().startsWith('pcremote://')) return null;
    const url = new URL(trimmed.replace(/^pcremote:\/\//i, 'http://'));
    const ip = (url.searchParams.get('ip') || '').trim();
    const port = Number(url.searchParams.get('port') || '5050');
    const token = (url.searchParams.get('token') || '').trim().toUpperCase();
    const hostname = (url.searchParams.get('name') || '').trim().slice(0, 64);
    if (!isValidTargetEndpoint(ip, port) || !/^[A-Z0-9]{6}$/.test(token)) return null;
    return { ip, port, token, hostname };
  } catch {
    return null;
  }
}

async function probeHost(ip: string, port: number, timeoutMs = 550): Promise<DiscoveredPc | null> {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);
  try {
    const res = await fetch(`http://${ip}:${port}/api/discover`, {
      method: 'GET',
      signal: controller.signal,
    });
    if (!res.ok) return null;
    const data = await res.json();
    if (data?.product === 'PCRemoteHub') {
      return {
        hostname: data.hostname || ip,
        ip,
        port: Number(data.port) || port,
        version: data.version,
      };
    }
    return null;
  } catch {
    return null;
  } finally {
    clearTimeout(timer);
  }
}

export async function discoverPcsOnWifi(hintIp?: string, port = 5050): Promise<DiscoveredPc[]> {
  const prefixes = new Set<string>();
  if (hintIp && /^(\d{1,3}\.){3}\d{1,3}$/.test(hintIp.trim())) {
    prefixes.add(hintIp.trim().split('.').slice(0, 3).join('.'));
  }
  ['192.168.0', '192.168.1', '192.168.100', '10.0.0'].forEach((p) => prefixes.add(p));

  const found = new Map<string, DiscoveredPc>();

  // Wave 1: scan most common router DHCP ranges first (fast ~600ms hit!)
  const commonHosts = [
    ...Array.from({ length: 45 }, (_, i) => i + 2),
    ...Array.from({ length: 40 }, (_, i) => i + 100),
  ];

  const wave1Candidates: string[] = [];
  prefixes.forEach((prefix) => {
    commonHosts.forEach((h) => wave1Candidates.push(`${prefix}.${h}`));
  });

  const batchSize = 60;
  for (let i = 0; i < wave1Candidates.length; i += batchSize) {
    const slice = wave1Candidates.slice(i, i + batchSize);
    const results = await Promise.all(slice.map((ip) => probeHost(ip, port, 550)));
    results.forEach((r) => {
      if (r) found.set(`${r.ip}:${r.port}`, r);
    });
    if (found.size > 0) return Array.from(found.values());
  }

  // Wave 2: scan full remaining /24 on first two prefixes if nothing found in Wave 1
  const primaryPrefixes = Array.from(prefixes).slice(0, 2);
  const usedSet = new Set(commonHosts);
  const wave2Candidates: string[] = [];
  primaryPrefixes.forEach((prefix) => {
    for (let h = 2; h <= 254; h++) {
      if (!usedSet.has(h)) wave2Candidates.push(`${prefix}.${h}`);
    }
  });

  for (let i = 0; i < wave2Candidates.length; i += batchSize) {
    const slice = wave2Candidates.slice(i, i + batchSize);
    const results = await Promise.all(slice.map((ip) => probeHost(ip, port, 550)));
    results.forEach((r) => {
      if (r) found.set(`${r.ip}:${r.port}`, r);
    });
  }

  return Array.from(found.values());
}
