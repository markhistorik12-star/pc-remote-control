import { Capacitor, registerPlugin } from '@capacitor/core';

export const APP_VERSION = '1.9.4';
const REPO_OWNER = 'markhistorik12-star';
const REPO_NAME = 'pc-remote-control';
const CANONICAL_RELEASES_URL = `https://github.com/${REPO_OWNER}/${REPO_NAME}/releases/latest`;
const LATEST_RELEASE_API = `https://api.github.com/repos/${REPO_OWNER}/${REPO_NAME}/releases/latest`;

export interface ChangelogItem {
  kind: 'heading' | 'bullet';
  text: string;
}

export interface AppUpdateInfo {
  updateAvailable: boolean;
  currentVersion: string;
  latestVersion: string;
  title: string;
  changelog: ChangelogItem[];
  apkDownloadUrl: string | null;
  expectedSha256?: string | null;
  htmlUrl: string;
  publishedAt?: string;
}

interface AppUpdaterPluginApi {
  fetchChecksums(options: { url: string }): Promise<{ text: string }>;
  downloadAndInstall(options: { url: string; expectedSha256: string }): Promise<{ started: boolean }>;
  addListener(
    eventName: 'downloadProgress',
    listenerFunc: (data: { percent: number }) => void
  ): Promise<{ remove: () => Promise<void> }>;
}

const AppUpdaterNative = registerPlugin<AppUpdaterPluginApi>('AppUpdater');

function parseVersionParts(raw: string): [number, number, number] {
  const clean = raw.trim().replace(/^v/i, '').split('-')[0];
  const parts = clean.split('.');
  const major = Number.parseInt(parts[0] || '0', 10) || 0;
  const minor = Number.parseInt(parts[1] || '0', 10) || 0;
  const patch = Number.parseInt(parts[2] || '0', 10) || 0;
  return [major, minor, patch];
}

export function compareSemver(remote: string, local: string): number {
  const r = parseVersionParts(remote);
  const l = parseVersionParts(local);
  for (let i = 0; i < 3; i++) {
    if (r[i] !== l[i]) return r[i] > l[i] ? 1 : -1;
  }
  return 0;
}

export function isAllowedGitHubAssetUrl(rawUrl: string | null | undefined): boolean {
  if (!rawUrl) return false;
  try {
    const parsed = new URL(rawUrl.trim());
    if (parsed.protocol !== 'https:') return false;
    const host = parsed.hostname.toLowerCase();
    if (host === 'github.com') {
      return parsed.pathname
        .toLowerCase()
        .startsWith(`/${REPO_OWNER}/${REPO_NAME}/releases/download/`);
    }
    return (
      host === 'objects.githubusercontent.com' ||
      host === 'release-assets.githubusercontent.com'
    );
  } catch {
    return false;
  }
}

export function isAllowedGitHubReleasePageUrl(rawUrl: string | null | undefined): boolean {
  if (!rawUrl) return false;
  try {
    const parsed = new URL(rawUrl.trim());
    if (parsed.protocol !== 'https:') return false;
    return (
      parsed.hostname.toLowerCase() === 'github.com' &&
      parsed.pathname.toLowerCase().startsWith(`/${REPO_OWNER}/${REPO_NAME}/releases`)
    );
  } catch {
    return false;
  }
}

export function sanitizeGitHubReleasePageUrl(rawUrl: string | null | undefined): string {
  return isAllowedGitHubReleasePageUrl(rawUrl) ? rawUrl!.trim() : CANONICAL_RELEASES_URL;
}

type NotesSectionKind = 'general' | 'android' | 'windows';

function classifyChangelogHeading(heading: string): NotesSectionKind {
  const h = heading.trim().toLowerCase();
  const isAndroid =
    h.includes('android') || h.includes('.apk') || h.includes('apk') || h.includes('móvil') || h.includes('movil');
  const isWindows =
    h.includes('windows') || h.includes('.exe') || h.includes('agente') || h.includes('instalador');

  if (isAndroid && !isWindows) return 'android';
  if (isWindows && !isAndroid) return 'windows';
  return 'general';
}

export function parseChangelogLines(rawMarkdown: string | null | undefined): ChangelogItem[] {
  if (!rawMarkdown || !rawMarkdown.trim()) {
    return [{ kind: 'bullet', text: 'Mejoras generales de estabilidad y rendimiento en Android.' }];
  }

  const lines = rawMarkdown.replace(/\r\n/g, '\n').split('\n');
  const androidItems: ChangelogItem[] = [];
  const generalItems: ChangelogItem[] = [];
  let hasPlatformSections = false;
  let currentSection: NotesSectionKind = 'general';

  for (const raw of lines) {
    const trimmed = raw.trim();
    if (!trimmed) continue;
    if (/^##\s+PC Remote Hub/i.test(trimmed)) continue;
    if (/^###\s+Archivos incluidos/i.test(trimmed)) break;

    if (trimmed.startsWith('### ') || trimmed.startsWith('## ')) {
      const headingText = trimmed.replace(/^#+\s*/, '').trim();
      currentSection = classifyChangelogHeading(headingText);
      if (currentSection === 'android' || currentSection === 'windows') {
        hasPlatformSections = true;
        continue;
      }
      generalItems.push({ kind: 'heading', text: headingText });
      continue;
    }

    if (currentSection === 'windows') {
      continue;
    }

    const clean = trimmed
      .replace(/^[-*]\s+/, '')
      .replace(/\*\*(.+?)\*\*/g, '$1')
      .replace(/`([^`]+)`/g, '$1')
      .replace(/\*(.+?)\*/g, '$1')
      .trim();

    if (/^[0-9a-fA-F]{64}\s+/.test(clean) || clean.startsWith('```')) {
      continue;
    }

    if (clean) {
      if (currentSection === 'android') {
        androidItems.push({ kind: 'bullet', text: clean });
      } else {
        generalItems.push({ kind: 'bullet', text: clean });
      }
    }
  }

  const selected = hasPlatformSections
    ? androidItems.length > 0
      ? androidItems
      : [{ kind: 'bullet' as const, text: 'Mejoras internas y compatibilidad en la app Android.' }]
    : generalItems;

  return selected.length > 0
    ? selected
    : [{ kind: 'bullet', text: 'Mejoras generales de estabilidad y rendimiento en Android.' }];
}

export function parseSha256Manifest(
  manifestText: string | null | undefined,
  expectedFileName: string
): string | null {
  if (!manifestText || !expectedFileName.trim()) return null;
  const target = expectedFileName.trim().toLowerCase();
  const lines = manifestText.replace(/\r\n/g, '\n').split('\n');
  for (const raw of lines) {
    const line = raw.trim();
    const match = /^([0-9a-fA-F]{64})\s+\*?(.+)$/.exec(line);
    if (!match) continue;
    const filePart = match[2]
      .trim()
      .replace(/^['"`]|['"`]$/g, '')
      .split(/[\\/]/)
      .pop()
      ?.toLowerCase();
    if (filePart === target) {
      return match[1].toLowerCase();
    }
  }
  return null;
}

export async function checkAppUpdate(): Promise<AppUpdateInfo | null> {
  const controller = new AbortController();
  const timeout = setTimeout(() => controller.abort(), 9000);

  try {
    const res = await fetch(LATEST_RELEASE_API, {
      method: 'GET',
      headers: { Accept: 'application/vnd.github+json' },
      signal: controller.signal,
    });
    if (!res.ok) return null;

    const data = (await res.json()) as {
      tag_name?: string;
      name?: string;
      body?: string;
      html_url?: string;
      published_at?: string;
      assets?: Array<{ name?: string; browser_download_url?: string; digest?: string | null }>;
    };

    const latestVersion = (data.tag_name || '').trim().replace(/^v/i, '');
    if (!latestVersion) return null;

    let apkDownloadUrl: string | null = null;
    let apkFileName = 'PCRemote-Product.apk';
    let checksumsUrl: string | null = null;
    let apiAssetSha256: string | null = null;
    if (Array.isArray(data.assets)) {
      const exact = data.assets.find(
        (a) => (a.name || '').toLowerCase() === 'pcremote-product.apk'
      );
      const anyApk = exact || data.assets.find((a) => (a.name || '').toLowerCase().endsWith('.apk'));
      if (anyApk?.browser_download_url && isAllowedGitHubAssetUrl(anyApk.browser_download_url)) {
        apkDownloadUrl = anyApk.browser_download_url;
        apkFileName = anyApk.name || apkFileName;
        if (typeof anyApk.digest === 'string') {
          const digestMatch = /^sha256:([0-9a-fA-F]{64})$/i.exec(anyApk.digest.trim());
          if (digestMatch) {
            apiAssetSha256 = digestMatch[1].toLowerCase();
          }
        }
      }

      const sums = data.assets.find((a) => {
        const n = (a.name || '').toLowerCase();
        return n === 'sha256sums.txt' || n === 'sha256sums';
      });
      if (sums?.browser_download_url && isAllowedGitHubAssetUrl(sums.browser_download_url)) {
        checksumsUrl = sums.browser_download_url;
      }
    }

    let expectedSha256: string | null = null;
    if (checksumsUrl) {
      try {
        if (Capacitor.isNativePlatform()) {
          const nativeSums = await AppUpdaterNative.fetchChecksums({ url: checksumsUrl });
          if (nativeSums?.text && nativeSums.text.length <= 65536) {
            expectedSha256 = parseSha256Manifest(nativeSums.text, apkFileName);
          }
        } else {
          const sumRes = await fetch(checksumsUrl, { method: 'GET', signal: controller.signal });
          if (sumRes.ok) {
            const text = await sumRes.text();
            if (text.length <= 65536) {
              expectedSha256 = parseSha256Manifest(text, apkFileName);
            }
          }
        }
      } catch {
        // Fallback to GitHub API digest or release body below
      }
    }
    if (!expectedSha256 && apiAssetSha256) {
      expectedSha256 = apiAssetSha256;
    }
    if (!expectedSha256) {
      expectedSha256 = parseSha256Manifest(data.body, apkFileName);
    }

    return {
      updateAvailable: compareSemver(latestVersion, APP_VERSION) > 0,
      currentVersion: APP_VERSION,
      latestVersion,
      title: data.name?.trim() || `PC Remote Hub v${latestVersion}`,
      changelog: parseChangelogLines(data.body),
      apkDownloadUrl,
      expectedSha256,
      htmlUrl: sanitizeGitHubReleasePageUrl(data.html_url),
      publishedAt: data.published_at,
    };
  } catch {
    return null;
  } finally {
    clearTimeout(timeout);
  }
}

export async function downloadAndInstallApk(
  apkUrl: string,
  expectedSha256?: string | null,
  onProgress?: (percent: number) => void
): Promise<{ success: boolean; message: string }> {
  if (!isAllowedGitHubAssetUrl(apkUrl)) {
    return { success: false, message: 'URL de actualización no válida.' };
  }

  const cleanSha = (expectedSha256 || '').trim().toLowerCase();
  if (!/^[0-9a-f]{64}$/.test(cleanSha)) {
    return {
      success: false,
      message: 'El Release no incluye verificación SHA-256 (SHA256SUMS.txt). Por seguridad no se instalará el APK.',
    };
  }

  if (!Capacitor.isNativePlatform()) {
    window.open(apkUrl, '_blank', 'noopener,noreferrer');
    return { success: true, message: 'Descarga iniciada en el navegador.' };
  }

  let listenerHandle: { remove: () => Promise<void> } | null = null;
  try {
    if (onProgress) {
      listenerHandle = await AppUpdaterNative.addListener('downloadProgress', (ev) => {
        onProgress(Math.min(100, Math.max(0, Number(ev.percent) || 0)));
      });
    }
    await AppUpdaterNative.downloadAndInstall({ url: apkUrl, expectedSha256: cleanSha });
    return { success: true, message: 'APK verificado (SHA-256). Abriendo instalador de Android...' };
  } catch (err) {
    const msg = err instanceof Error ? err.message : 'No se pudo instalar la actualización.';
    return { success: false, message: msg };
  } finally {
    if (listenerHandle) {
      await listenerHandle.remove().catch(() => {});
    }
  }
}
