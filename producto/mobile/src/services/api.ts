import { Capacitor } from '@capacitor/core';
import * as tlsTrust from './tlsTrust';
import {
  nativePinnedDownloadFile,
  normalizeSha256Fingerprint,
  pinHostCertificate,
  probeLanPcTls,
} from './tlsTrust';

export interface ApiResponse {
  success: boolean;
  message: string;
}

export interface DiscoveredPc {
  hostname: string;
  ip: string;
  port: number;
  version?: string;
  fingerprint?: string;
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
  return `https://${cleanIp}:${cleanPort}/api/apps/icon/${encodeURIComponent(appId)}?token=${encodeURIComponent(token.trim())}`;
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
  return `wss://${cleanIp}:${cleanPort}/api/desktop/ws?${params.toString()}`;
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

  if (Capacitor.isNativePlatform()) {
    try {
      const nativeRes = await tlsTrust.nativePinnedRequestJson({
        ip: cleanIp,
        port: cleanPort,
        endpoint,
        method,
        token: token.trim(),
        bodyJson: method !== 'GET' && body !== undefined ? JSON.stringify(body) : undefined,
        timeoutMs,
      });
      const data = nativeRes.body ? JSON.parse(nativeRes.body) : {};
      if (nativeRes.status < 200 || nativeRes.status >= 300) {
        return {
          ...data,
          success: false,
          message: data?.message || `Error HTTP ${nativeRes.status}`,
        };
      }
      return { success: true, message: data?.message || 'OK', ...data };
    } catch (err) {
      const rawErr = err instanceof Error ? err.message : String(err || '');
      if (/fingerprint mismatch/i.test(rawErr)) {
        return {
          success: false,
          message:
            'El certificado de seguridad del PC cambió. Vuelve a escanear el QR actual en tu PC o usa la pestaña Wi-Fi.',
        } as T & ApiResponse;
      }
      if (/private LAN|Host LAN/i.test(rawErr)) {
        return {
          success: false,
          message: `La dirección ${cleanIp} no es una IP de red Wi-Fi local (usa 192.168.x.x, 10.x.x.x o 172.16-31.x.x).`,
        } as T & ApiResponse;
      }
      return {
        success: false,
        message: `No se pudo conectar con ${cleanIp}:${cleanPort}. Verifica que PC Remote Hub esté abierto en Windows, en el mismo Wi-Fi y permitido en el Firewall.`,
      } as T & ApiResponse;
    }
  }

  const url = `https://${cleanIp}:${cleanPort}${endpoint}`;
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
  token: string,
  certFingerprint?: string
): Promise<
  ApiResponse & {
    hostname?: string;
    steamInstalled?: boolean;
    fingerprint?: string;
    proofKey?: string;
  }
> {
  const cleanIp = ip.trim();
  const cleanPort = Number(port) || 5050;
  const cleanToken = sanitizeTokenInput(token);

  if (!isValidTargetEndpoint(cleanIp, cleanPort)) {
    return {
      success: false,
      message: 'Dirección IP o puerto no válidos (ej: 192.168.0.11 y puerto 5050).',
    };
  }
  if (cleanToken.length !== 6) {
    return {
      success: false,
      message: 'El Token debe tener exactamente 6 caracteres alfanuméricos.',
    };
  }

  let effectiveFp = normalizeSha256Fingerprint(certFingerprint);
  if (effectiveFp) {
    const pinned = await pinHostCertificate(cleanIp, effectiveFp);
    if (!pinned && Capacitor.isNativePlatform()) {
      return {
        success: false,
        message: `La IP ${cleanIp} del código QR no pertenece a una red Wi-Fi local válida (desactiva VPNs como Radmin/Tailscale en el PC).`,
      };
    }
  } else if (Capacitor.isNativePlatform()) {
    const probed = await probeLanPcTls(cleanIp, cleanPort, true, undefined, 3500);
    if (!probed.found) {
      return {
        success: false,
        message: `Sin respuesta de ${cleanIp}:${cleanPort}. Verifica que el celular y el PC estén en el mismo Wi-Fi y que el Firewall de Windows permita PC Remote Hub.`,
      };
    }
    if (probed.fingerprint) {
      effectiveFp = normalizeSha256Fingerprint(probed.fingerprint);
    }
  }

  const res = await requestApi<{
    hostname?: string;
    steamInstalled?: boolean;
    fingerprint?: string;
    proofKey?: string;
  }>(
    cleanIp,
    cleanPort,
    cleanToken,
    '/api/pair/verify',
    'POST',
    {}
  );
  return {
    ...res,
    fingerprint: normalizeSha256Fingerprint(res.fingerprint) || effectiveFp,
  };
}

export async function checkHealth(
  ip: string,
  port: number,
  token: string
): Promise<
  ApiResponse & {
    hostname?: string;
    steamInstalled?: boolean;
    fingerprint?: string;
    proofKey?: string;
  }
> {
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
  return `https://${cleanIp}:${cleanPort}/api/files/download?${params.toString()}`;
}

export const openPcFolder = (
  ip: string,
  port: number,
  token: string,
  root: FileRootKey,
  path = ''
) => requestApi(ip, port, token, '/api/files/open-folder', 'POST', { root, path });

export const MAX_FILE_TRANSFER_BYTES = 1024 * 1024 * 1024; // 1 GB (1024 MB)
export const BRIDGE_MAX_BYTES = MAX_FILE_TRANSFER_BYTES; // 1 GB max for PC <-> PC transfer
const UPLOAD_CHUNK_BYTES = 4 * 1024 * 1024; // 4 MB streaming chunks (low RAM, smooth progress)

function blobToBase64(blob: Blob): Promise<string> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => {
      const result = typeof reader.result === 'string' ? reader.result : '';
      const comma = result.indexOf(',');
      resolve(comma >= 0 ? result.slice(comma + 1) : result);
    };
    reader.onerror = () => reject(new Error('No se pudo leer el archivo.'));
    reader.readAsDataURL(blob);
  });
}

function base64ToBlob(base64: string, contentType: string): Blob {
  const binary = atob(base64);
  const len = binary.length;
  const bytes = new Uint8Array(len);
  for (let i = 0; i < len; i++) {
    bytes[i] = binary.charCodeAt(i);
  }
  return new Blob([bytes], { type: contentType || 'application/octet-stream' });
}

export async function uploadFileToPc(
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
  const cleanToken = token.trim();
  if (!isValidTargetEndpoint(cleanIp, cleanPort)) {
    return { success: false, message: 'Dirección IP o puerto no válidos.' };
  }
  if (file.size <= 0) {
    return { success: false, message: 'El archivo seleccionado está vacío.' };
  }
  if (file.size > MAX_FILE_TRANSFER_BYTES) {
    return { success: false, message: 'El archivo supera el límite máximo permitido de 1 GB.' };
  }

  const finalName = overrideFileName || (file instanceof File ? file.name : 'archivo.bin');

  if (Capacitor.isNativePlatform()) {
    // Files > 4 MB up to 1 GB stream in 4 MB chunks so WebView & Java heap never exceed ~8 MB RAM
    if (file.size > UPLOAD_CHUNK_BYTES) {
      let uploadId: string | undefined;
      try {
        onProgress?.(1);
        const initRes = await requestApi<{ uploadId?: string }>(
          cleanIp,
          cleanPort,
          cleanToken,
          '/api/files/upload/init',
          'POST',
          {
            root,
            path,
            fileName: finalName,
            totalSize: file.size,
          }
        );
        if (!initRes.success || !initRes.uploadId) {
          return {
            success: false,
            message: initRes.message || 'No se pudo iniciar la transferencia al PC.',
          };
        }
        uploadId = initRes.uploadId;

        for (let offset = 0; offset < file.size; offset += UPLOAD_CHUNK_BYTES) {
          const slice = file.slice(offset, Math.min(file.size, offset + UPLOAD_CHUNK_BYTES));
          const base64Chunk = await blobToBase64(slice);
          const chunkRes = await tlsTrust.nativePinnedUploadChunk({
            ip: cleanIp,
            port: cleanPort,
            token: cleanToken,
            uploadId,
            offset: String(offset),
            base64Chunk,
            timeoutMs: 120000,
          });
          if (chunkRes.status < 200 || chunkRes.status >= 300) {
            let errMsg = `Error HTTP ${chunkRes.status} al enviar fragmento.`;
            try {
              const parsed = chunkRes.body ? JSON.parse(chunkRes.body) : null;
              if (parsed?.message) errMsg = parsed.message;
            } catch {
              // Keep HTTP status message
            }
            void requestApi(cleanIp, cleanPort, cleanToken, '/api/files/upload/cancel', 'POST', {
              uploadId,
            });
            return { success: false, message: errMsg };
          }
          const sentBytes = Math.min(file.size, offset + slice.size);
          onProgress?.(Math.min(99, Math.max(1, Math.round((sentBytes / file.size) * 100))));
        }

        const doneRes = await requestApi<{
          fileName?: string;
          relativePath?: string;
          size?: number;
        }>(cleanIp, cleanPort, cleanToken, '/api/files/upload/complete', 'POST', { uploadId }, 30000);
        if (doneRes.success) {
          onProgress?.(100);
        }
        return doneRes;
      } catch {
        if (uploadId) {
          void requestApi(cleanIp, cleanPort, cleanToken, '/api/files/upload/cancel', 'POST', {
            uploadId,
          });
        }
        return {
          success: false,
          message: 'Se interrumpió la conexión Wi-Fi durante el envío del archivo.',
        };
      }
    }

    try {
      onProgress?.(15);
      const base64Data = await blobToBase64(file);
      onProgress?.(45);
      const nativeRes = await tlsTrust.nativePinnedUploadFile({
        ip: cleanIp,
        port: cleanPort,
        token: cleanToken,
        root,
        path,
        fileName: finalName,
        mimeType: file.type || 'application/octet-stream',
        base64Data,
        timeoutMs: 180000,
      });
      onProgress?.(100);
      try {
        const data = nativeRes.body ? JSON.parse(nativeRes.body) : {};
        if (nativeRes.status >= 200 && nativeRes.status < 300) {
          return { success: true, message: data?.message || 'Archivo enviado', ...data };
        }
        return { success: false, message: data?.message || `Error HTTP ${nativeRes.status}` };
      } catch {
        return {
          success: nativeRes.status >= 200 && nativeRes.status < 300,
          message:
            nativeRes.status >= 200 && nativeRes.status < 300
              ? 'Archivo enviado'
              : `Error HTTP ${nativeRes.status}`,
        };
      }
    } catch {
      return {
        success: false,
        message: 'No se pudo enviar el archivo. Verifica la conexión Wi-Fi con el PC.',
      };
    }
  }

  return new Promise((resolve) => {
    const xhr = new XMLHttpRequest();
    xhr.open('POST', `https://${cleanIp}:${cleanPort}/api/files/upload`);
    xhr.setRequestHeader('Authorization', `Bearer ${cleanToken}`);
    xhr.timeout = 600000; // 10 min for up to 1 GB transfers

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

export async function downloadFileFromPcToDevice(
  ip: string,
  port: number,
  token: string,
  root: FileRootKey,
  relativePath: string,
  fileName: string,
  onProgress?: (percent: number) => void
): Promise<ApiResponse & { savedLocation?: string }> {
  const cleanIp = ip.trim();
  const cleanPort = Number(port);
  const cleanToken = token.trim();
  if (!isValidTargetEndpoint(cleanIp, cleanPort) || !cleanToken || !relativePath.trim()) {
    return { success: false, message: 'Parámetros de descarga no válidos.' };
  }

  if (Capacitor.isNativePlatform()) {
    let handle: { remove: () => Promise<void> } | null = null;
    try {
      if (onProgress) {
        handle = await tlsTrust.onNativeTransferProgress('download', onProgress);
      }
      const res = await tlsTrust.nativePinnedDownloadFileToDevice({
        ip: cleanIp,
        port: cleanPort,
        token: cleanToken,
        root,
        path: relativePath,
        fileName,
      });
      if (res.status >= 200 && res.status < 300) {
        return {
          success: true,
          savedLocation: res.savedLocation,
          message: res.savedLocation
            ? `Guardado en ${res.savedLocation}`
            : `Descargado: ${fileName}`,
        };
      }
      return {
        success: false,
        message: `Error HTTP ${res.status} al descargar el archivo del PC.`,
      };
    } catch {
      return {
        success: false,
        message: 'No se pudo descargar el archivo. Verifica la conexión Wi-Fi con el PC.',
      };
    } finally {
      if (handle) {
        await handle.remove().catch(() => {});
      }
    }
  }

  const url = getFileDownloadUrl(cleanIp, cleanPort, cleanToken, root, relativePath);
  if (!url) {
    return { success: false, message: 'URL de descarga inválida.' };
  }
  const link = document.createElement('a');
  link.href = url;
  link.download = fileName;
  link.target = '_blank';
  link.rel = 'noopener noreferrer';
  document.body.appendChild(link);
  link.click();
  document.body.removeChild(link);
  return { success: true, message: `Descargando ${fileName}...` };
}

export async function bridgeFileBetweenPcs(options: {
  sourceIp: string;
  sourcePort: number;
  sourceToken: string;
  sourceRoot: FileRootKey;
  sourcePath: string;
  targetIp: string;
  targetPort: number;
  targetToken: string;
  targetRoot: FileRootKey;
  targetPath?: string;
  fileName: string;
  fileSize: number;
  onProgress?: (percent: number) => void;
}): Promise<ApiResponse & { fileName?: string }> {
  if (options.fileSize > BRIDGE_MAX_BYTES) {
    return {
      success: false,
      message: 'El modo puente entre PCs admite archivos de hasta 1 GB.',
    };
  }

  if (Capacitor.isNativePlatform()) {
    let handle: { remove: () => Promise<void> } | null = null;
    try {
      if (options.onProgress) {
        handle = await tlsTrust.onNativeTransferProgress('bridge', options.onProgress);
      }
      const res = await tlsTrust.nativePinnedBridgeFile({
        sourceIp: options.sourceIp.trim(),
        sourcePort: Number(options.sourcePort),
        sourceToken: options.sourceToken.trim(),
        sourceRoot: options.sourceRoot,
        sourcePath: options.sourcePath,
        targetIp: options.targetIp.trim(),
        targetPort: Number(options.targetPort),
        targetToken: options.targetToken.trim(),
        targetRoot: options.targetRoot,
        targetPath: options.targetPath || '',
        fileName: options.fileName,
      });
      const data = res.body ? JSON.parse(res.body) : {};
      if (res.status >= 200 && res.status < 300) {
        return {
          success: true,
          fileName: data?.fileName || options.fileName,
          message: data?.message || 'Archivo transferido al PC destino',
        };
      }
      return {
        success: false,
        message: data?.message || `Error HTTP ${res.status} al transferir entre PCs.`,
      };
    } catch {
      return {
        success: false,
        message: 'Se interrumpió la transferencia directa entre ambos PCs.',
      };
    } finally {
      if (handle) {
        await handle.remove().catch(() => {});
      }
    }
  }

  // Browser fallback (non-native)
  const dl = await downloadFileBlobFromPc(
    options.sourceIp,
    options.sourcePort,
    options.sourceToken,
    options.sourceRoot,
    options.sourcePath,
    (pct) => options.onProgress?.(Math.round(pct * 0.5))
  );
  if (!dl.success || !dl.blob) {
    return { success: false, message: dl.message };
  }
  return uploadFileToPc(
    options.targetIp,
    options.targetPort,
    options.targetToken,
    dl.blob,
    options.targetRoot,
    options.targetPath || '',
    (pct) => options.onProgress?.(50 + Math.round(pct * 0.5)),
    options.fileName
  );
}

export async function downloadFileBlobFromPc(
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
    return { success: false, message: 'Parámetros de descarga no válidos.' };
  }

  if (Capacitor.isNativePlatform()) {
    try {
      onProgress?.(20);
      const nativeRes = await nativePinnedDownloadFile({
        ip: cleanIp,
        port: cleanPort,
        token: cleanToken,
        root,
        path: relativePath,
        timeoutMs: 120000,
      });
      onProgress?.(90);
      if (nativeRes.status < 200 || nativeRes.status >= 300 || !nativeRes.base64Data) {
        return {
          success: false,
          message: `Error HTTP ${nativeRes.status} al leer el archivo del PC origen.`,
        };
      }
      const blob = base64ToBlob(
        nativeRes.base64Data,
        nativeRes.contentType || 'application/octet-stream'
      );
      if (blob.size === 0) {
        return { success: false, message: 'El archivo recibido está vacío.' };
      }
      if (blob.size > BRIDGE_MAX_BYTES) {
        return { success: false, message: 'El archivo supera el límite de 1 GB del modo puente.' };
      }
      onProgress?.(100);
      return { success: true, blob, message: 'Archivo descargado en memoria.' };
    } catch {
      return { success: false, message: 'No se pudo descargar el archivo desde el PC origen.' };
    }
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
    xhr.open('GET', `https://${cleanIp}:${cleanPort}/api/files/download?${params.toString()}`);
    xhr.setRequestHeader('Authorization', `Bearer ${cleanToken}`);
    xhr.responseType = 'blob';
    xhr.timeout = 600000;

    xhr.onprogress = (ev) => {
      if ((ev.lengthComputable && ev.total > BRIDGE_MAX_BYTES) || ev.loaded > BRIDGE_MAX_BYTES) {
        xhr.abort();
        finish({
          success: false,
          message: 'El archivo supera el límite de 1 GB del modo puente.',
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
            message: 'El archivo supera el límite de 1 GB del modo puente.',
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

export function sanitizeTokenInput(raw?: string | null): string {
  return (raw || '').replace(/[^a-zA-Z0-9]/g, '').toUpperCase().slice(0, 6);
}

export function parseQrPairingString(
  raw: string
): { ip: string; port: number; token: string; hostname?: string; certFingerprint?: string } | null {
  try {
    const trimmed = raw.trim();
    if (!trimmed.toLowerCase().startsWith('pcremote://')) return null;
    const url = new URL(trimmed.replace(/^pcremote:\/\//i, 'https://'));
    const ip = (url.searchParams.get('ip') || '').trim();
    const port = Number(url.searchParams.get('port') || '5050');
    const token = sanitizeTokenInput(url.searchParams.get('token'));
    const hostname = (url.searchParams.get('name') || '').trim().slice(0, 64);
    const certFingerprint = normalizeSha256Fingerprint(url.searchParams.get('fp'));
    if (!isValidTargetEndpoint(ip, port) || !/^[A-Z0-9]{6}$/.test(token)) return null;
    return certFingerprint
      ? { ip, port, token, hostname, certFingerprint }
      : { ip, port, token, hostname };
  } catch {
    return null;
  }
}

export function parseManualConnectionInput(raw: string): {
  ip?: string;
  port?: number;
  token?: string;
  hostname?: string;
  certFingerprint?: string;
} | null {
  const trimmed = (raw || '').trim();
  if (!trimmed) return null;

  if (trimmed.toLowerCase().startsWith('pcremote://')) {
    return parseQrPairingString(trimmed);
  }

  // Matches "IP: 192.168.0.11:5050 | Token: 4AU75D" (or spaced token "4 A U 7 5 D")
  const hasClipboardLabels = /\b(ip|token)\s*:/i.test(trimmed) || trimmed.includes('|');
  if (hasClipboardLabels) {
    const ipPortMatch =
      /(?:ip\s*:\s*)?((?:\d{1,3}\.){3}\d{1,3}|[a-zA-Z0-9.-]+\.local)(?::(\d{1,5}))?/i.exec(
        trimmed
      );
    const tokenMatch = /token\s*:\s*([a-zA-Z0-9][a-zA-Z0-9\s-]{4,16})/i.exec(trimmed);
    const ip = ipPortMatch?.[1]?.trim();
    const port = ipPortMatch?.[2] ? Number(ipPortMatch[2]) : undefined;
    const token = tokenMatch ? sanitizeTokenInput(tokenMatch[1]) : undefined;
    if (ip && isValidTargetEndpoint(ip, port || 5050)) {
      return {
        ip,
        ...(port && port >= 1 && port <= 65535 ? { port } : {}),
        ...(token && token.length === 6 ? { token } : {}),
      };
    }
  }

  // Matches "https://192.168.0.11:5050" or "http://192.168.0.11:5050"
  if (/^https?:\/\//i.test(trimmed)) {
    try {
      const parsed = new URL(trimmed);
      const ip = parsed.hostname.trim();
      const port = parsed.port ? Number(parsed.port) : undefined;
      if (isValidTargetEndpoint(ip, port || 5050)) {
        return { ip, ...(port ? { port } : {}) };
      }
    } catch {
      return null;
    }
  }

  // Matches "192.168.0.11:5050"
  const hostPortMatch = /^([a-zA-Z0-9.-]+):(\d{1,5})$/.exec(trimmed);
  if (hostPortMatch) {
    const ip = hostPortMatch[1].trim();
    const port = Number(hostPortMatch[2]);
    if (isValidTargetEndpoint(ip, port)) {
      return { ip, port };
    }
  }

  return null;
}

const SHA256_K = new Uint32Array([
  0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
  0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
  0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
  0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
  0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
  0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
  0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
  0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
]);

function rotr32(x: number, n: number): number {
  return (x >>> n) | (x << (32 - n));
}

function sha256Bytes(data: Uint8Array): Uint8Array {
  let h0 = 0x6a09e667;
  let h1 = 0xbb67ae85;
  let h2 = 0x3c6ef372;
  let h3 = 0xa54ff53a;
  let h4 = 0x510e527f;
  let h5 = 0x9b05688c;
  let h6 = 0x1f83d9ab;
  let h7 = 0x5be0cd19;

  const bitLen = data.length * 8;
  const padLen = (data.length + 9 + 63) & ~63;
  const padded = new Uint8Array(padLen);
  padded.set(data);
  padded[data.length] = 0x80;
  const view = new DataView(padded.buffer);
  view.setUint32(padLen - 8, Math.floor(bitLen / 0x100000000), false);
  view.setUint32(padLen - 4, bitLen >>> 0, false);

  const w = new Uint32Array(64);
  for (let offset = 0; offset < padLen; offset += 64) {
    for (let i = 0; i < 16; i++) {
      w[i] = view.getUint32(offset + i * 4, false);
    }
    for (let i = 16; i < 64; i++) {
      const s0 = rotr32(w[i - 15], 7) ^ rotr32(w[i - 15], 18) ^ (w[i - 15] >>> 3);
      const s1 = rotr32(w[i - 2], 17) ^ rotr32(w[i - 2], 19) ^ (w[i - 2] >>> 10);
      w[i] = (w[i - 16] + s0 + w[i - 7] + s1) >>> 0;
    }

    let a = h0;
    let b = h1;
    let c = h2;
    let d = h3;
    let e = h4;
    let f = h5;
    let g = h6;
    let h = h7;

    for (let i = 0; i < 64; i++) {
      const S1 = rotr32(e, 6) ^ rotr32(e, 11) ^ rotr32(e, 25);
      const ch = (e & f) ^ (~e & g);
      const temp1 = (h + S1 + ch + SHA256_K[i] + w[i]) >>> 0;
      const S0 = rotr32(a, 2) ^ rotr32(a, 13) ^ rotr32(a, 22);
      const maj = (a & b) ^ (a & c) ^ (b & c);
      const temp2 = (S0 + maj) >>> 0;

      h = g;
      g = f;
      f = e;
      e = (d + temp1) >>> 0;
      d = c;
      c = b;
      b = a;
      a = (temp1 + temp2) >>> 0;
    }

    h0 = (h0 + a) >>> 0;
    h1 = (h1 + b) >>> 0;
    h2 = (h2 + c) >>> 0;
    h3 = (h3 + d) >>> 0;
    h4 = (h4 + e) >>> 0;
    h5 = (h5 + f) >>> 0;
    h6 = (h6 + g) >>> 0;
    h7 = (h7 + h) >>> 0;
  }

  const out = new Uint8Array(32);
  const outView = new DataView(out.buffer);
  outView.setUint32(0, h0, false);
  outView.setUint32(4, h1, false);
  outView.setUint32(8, h2, false);
  outView.setUint32(12, h3, false);
  outView.setUint32(16, h4, false);
  outView.setUint32(20, h5, false);
  outView.setUint32(24, h6, false);
  outView.setUint32(28, h7, false);
  return out;
}

function bytesToHex(bytes: Uint8Array): string {
  let hex = '';
  for (let i = 0; i < bytes.length; i++) {
    hex += bytes[i].toString(16).padStart(2, '0');
  }
  return hex;
}

function hmacSha256Hex(keyUtf8: string, messageUtf8: string): string {
  const encoder = new TextEncoder();
  let keyBytes: Uint8Array = encoder.encode(keyUtf8);
  const msgBytes = encoder.encode(messageUtf8);
  if (keyBytes.length > 64) {
    keyBytes = sha256Bytes(keyBytes);
  }

  const kPad = new Uint8Array(64);
  kPad.set(keyBytes);

  const inner = new Uint8Array(64 + msgBytes.length);
  for (let i = 0; i < 64; i++) inner[i] = kPad[i] ^ 0x36;
  inner.set(msgBytes, 64);
  const innerHash = sha256Bytes(inner);

  const outer = new Uint8Array(64 + 32);
  for (let i = 0; i < 64; i++) outer[i] = kPad[i] ^ 0x5c;
  outer.set(innerHash, 64);
  return bytesToHex(sha256Bytes(outer));
}

function constantTimeEqualAscii(a: string, b: string): boolean {
  if (a.length !== b.length) return false;
  let diff = 0;
  for (let i = 0; i < a.length; i++) {
    diff |= a.charCodeAt(i) ^ b.charCodeAt(i);
  }
  return diff === 0;
}

function generateChallengeNonce(): string {
  const bytes = new Uint8Array(16);
  crypto.getRandomValues(bytes);
  return bytesToHex(bytes);
}

export function computeDiscoveryProof(proofKey: string, nonce: string): string {
  const cleanKey = proofKey.trim().toLowerCase();
  return hmacSha256Hex(cleanKey, `pcremote-server-auth-v1:${nonce}`);
}

export async function verifyDiscoveredHostIdentity(
  ip: string,
  port: number,
  expectedHostname: string,
  proofKey: string,
  expectedCertFingerprint?: string,
  timeoutMs = 1500
): Promise<boolean> {
  const cleanIp = ip.trim();
  const cleanPort = Number(port);
  const cleanHost = expectedHostname.trim();
  const cleanProofKey = (proofKey || '').trim().toLowerCase();
  const requiredFp = normalizeSha256Fingerprint(expectedCertFingerprint);

  if (
    !isValidTargetEndpoint(cleanIp, cleanPort) ||
    !cleanHost ||
    !/^[0-9a-f]{64}$/.test(cleanProofKey)
  ) {
    return false;
  }

  const nonce = generateChallengeNonce();

  if (Capacitor.isNativePlatform()) {
    const probed = await probeLanPcTls(cleanIp, cleanPort, false, nonce);
    if (!probed.found) return false;
    if ((probed.hostname || '').trim().toLowerCase() !== cleanHost.toLowerCase()) {
      return false;
    }
    if (requiredFp) {
      const actualFp = normalizeSha256Fingerprint(probed.fingerprint);
      if (!actualFp || !constantTimeEqualAscii(actualFp, requiredFp)) {
        return false;
      }
    }
    const receivedProof = (probed.proof || '').trim().toLowerCase();
    if (receivedProof.length !== 64) return false;
    const expectedProof = computeDiscoveryProof(cleanProofKey, nonce);
    return constantTimeEqualAscii(receivedProof, expectedProof);
  }

  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);

  try {
    // Deliberately sends ZERO credentials/headers: server must prove knowledge of proofKey first
    const res = await fetch(
      `https://${cleanIp}:${cleanPort}/api/discover?nonce=${encodeURIComponent(nonce)}`,
      {
        method: 'GET',
        signal: controller.signal,
      }
    );
    if (!res.ok) return false;
    const data = await res.json();
    if (
      data?.product !== 'PCRemoteHub' ||
      typeof data?.hostname !== 'string' ||
      data.hostname.trim().toLowerCase() !== cleanHost.toLowerCase() ||
      typeof data?.proof !== 'string'
    ) {
      return false;
    }

    if (requiredFp) {
      const actualFp = normalizeSha256Fingerprint(data?.fingerprint);
      if (!actualFp || !constantTimeEqualAscii(actualFp, requiredFp)) {
        return false;
      }
    }

    const receivedProof = data.proof.trim().toLowerCase();
    if (receivedProof.length !== 64) return false;
    const expectedProof = computeDiscoveryProof(cleanProofKey, nonce);
    return constantTimeEqualAscii(receivedProof, expectedProof);
  } catch {
    return false;
  } finally {
    clearTimeout(timer);
  }
}

async function probeHost(ip: string, port: number, timeoutMs = 550): Promise<DiscoveredPc | null> {
  if (Capacitor.isNativePlatform()) {
    const nativeRes = await probeLanPcTls(ip, port, false, undefined, 950);
    if (!nativeRes.found) return null;
    return {
      hostname: nativeRes.hostname || ip,
      ip: nativeRes.ip || ip,
      port: Number(nativeRes.port) || port,
      version: nativeRes.version,
      fingerprint: normalizeSha256Fingerprint(nativeRes.fingerprint),
    };
  }

  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);
  try {
    const res = await fetch(`https://${ip}:${port}/api/discover`, {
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
        fingerprint: normalizeSha256Fingerprint(data.fingerprint),
      };
    }
    return null;
  } catch {
    return null;
  } finally {
    clearTimeout(timer);
  }
}

export async function discoverPcsOnWifi(
  hintIp?: string,
  port = 5050,
  options?: { completePrimarySubnetWave?: boolean }
): Promise<DiscoveredPc[]> {
  const localIps = await tlsTrust.getLocalLanIps();
  const ownIpSet = new Set(localIps);
  const activeLocalPrefixes = new Set<string>();
  for (const lip of localIps) {
    if (/^(\d{1,3}\.){3}\d{1,3}$/.test(lip)) {
      activeLocalPrefixes.add(lip.split('.').slice(0, 3).join('.'));
    }
  }

  const prefixes = new Set<string>(activeLocalPrefixes);
  if (hintIp && /^(\d{1,3}\.){3}\d{1,3}$/.test(hintIp.trim())) {
    prefixes.add(hintIp.trim().split('.').slice(0, 3).join('.'));
  }
  ['192.168.0', '192.168.1', '192.168.100', '10.0.0'].forEach((p) => prefixes.add(p));

  const found = new Map<string, DiscoveredPc>();
  const batchSize = 48;

  const commonHosts = [
    ...Array.from({ length: 45 }, (_, i) => i + 2),
    ...Array.from({ length: 40 }, (_, i) => i + 100),
  ];
  const commonSet = new Set(commonHosts);

  const scanCandidateList = async (candidates: string[], minDoneBeforeEarlyExit = 1) => {
    for (let i = 0; i < candidates.length; i += batchSize) {
      const slice = candidates.slice(i, i + batchSize);
      const results = await Promise.all(slice.map((ip) => probeHost(ip, port, 550)));
      results.forEach((r) => {
        if (r) found.set(`${r.ip}:${r.port}`, r);
      });
      if (found.size > 0 && i + batchSize >= minDoneBeforeEarlyExit) {
        return true;
      }
    }
    return found.size > 0;
  };

  // Wave 0: If we know the phone's actual active Wi-Fi /24 subnet(s), scan the full /24 there FIRST!
  if (activeLocalPrefixes.size > 0) {
    const activeFast: string[] = [];
    const activeRest: string[] = [];
    activeLocalPrefixes.forEach((prefix) => {
      commonHosts.forEach((h) => {
        const candidate = `${prefix}.${h}`;
        if (!ownIpSet.has(candidate)) activeFast.push(candidate);
      });
      for (let h = 2; h <= 254; h++) {
        if (!commonSet.has(h)) {
          const candidate = `${prefix}.${h}`;
          if (!ownIpSet.has(candidate)) activeRest.push(candidate);
        }
      }
    });

    // Complete both batches of common DHCP hosts on the phone's active Wi-Fi subnet (<1s total)
    // so households with multiple PCs (e.g. .10 and .105) always see every PC in the list.
    if (await scanCandidateList(activeFast, activeFast.length)) {
      return Array.from(found.values());
    }
    if (await scanCandidateList(activeRest, activeRest.length)) {
      return Array.from(found.values());
    }
  }

  // Wave 1: scan most common router DHCP ranges on remaining prefixes
  const fallbackPrefixes = Array.from(prefixes).filter((p) => !activeLocalPrefixes.has(p));
  const wave1Candidates: string[] = [];
  fallbackPrefixes.forEach((prefix) => {
    commonHosts.forEach((h) => {
      const candidate = `${prefix}.${h}`;
      if (!ownIpSet.has(candidate)) wave1Candidates.push(candidate);
    });
  });

  const minWave1Count = options?.completePrimarySubnetWave ? commonHosts.length : 1;
  if (await scanCandidateList(wave1Candidates, minWave1Count)) {
    return Array.from(found.values());
  }

  // Wave 2: scan full remaining /24 on first two fallback prefixes if nothing found yet
  const primaryFallback = fallbackPrefixes.slice(0, 2);
  const wave2Candidates: string[] = [];
  primaryFallback.forEach((prefix) => {
    for (let h = 2; h <= 254; h++) {
      if (!commonSet.has(h)) {
        const candidate = `${prefix}.${h}`;
        if (!ownIpSet.has(candidate)) wave2Candidates.push(candidate);
      }
    }
  });

  await scanCandidateList(wave2Candidates, wave2Candidates.length);
  return Array.from(found.values());
}
