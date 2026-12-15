import { Capacitor, registerPlugin } from '@capacitor/core';

interface TlsTrustPluginApi {
  setPinnedHosts(options: { pins: Record<string, string> }): Promise<{ count: number }>;
  pinHost(options: { ip: string; fingerprint: string }): Promise<{ pinned: boolean }>;
  probeHost(options: {
    ip: string;
    port: number;
    autoPin?: boolean;
    nonce?: string;
  }): Promise<{
    found: boolean;
    hostname?: string;
    ip?: string;
    port?: number;
    version?: string;
    fingerprint?: string;
    proof?: string;
  }>;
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

export async function probeLanPcTls(
  ip: string,
  port = 5050,
  autoPin = false,
  nonce?: string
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
    return await TlsTrustNative.probeHost({ ip: ip.trim(), port, autoPin, nonce });
  } catch {
    return { found: false };
  }
}
