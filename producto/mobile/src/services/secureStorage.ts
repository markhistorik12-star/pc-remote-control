import { Capacitor, registerPlugin } from '@capacitor/core';

export interface ProfileSecrets {
  token: string;
  proofKey?: string;
}

interface SecureStorageNativePlugin {
  getAll(): Promise<{ entries?: Record<string, string> }>;
  set(options: { key: string; value: string }): Promise<{ saved: boolean }>;
  remove(options: { key: string }): Promise<{ removed: boolean }>;
  clear(): Promise<{ cleared: boolean }>;
}

const SecureStorageNative = registerPlugin<SecureStorageNativePlugin>('SecureStorage');

const SECRET_KEY_PREFIX = 'profile:';

// In-memory session vault for web/test environments (never written to localStorage)
const memoryVault = new Map<string, ProfileSecrets>();

function toVaultKey(profileId: string): string {
  return `${SECRET_KEY_PREFIX}${profileId}`;
}

function normalizeSecrets(raw: Partial<ProfileSecrets> | null | undefined): ProfileSecrets | null {
  if (!raw || typeof raw.token !== 'string') return null;
  const token = raw.token.trim().toUpperCase();
  if (!token) return null;
  const cleanProofKey =
    typeof raw.proofKey === 'string' && /^[0-9a-f]{64}$/i.test(raw.proofKey.trim())
      ? raw.proofKey.trim().toLowerCase()
      : undefined;
  return cleanProofKey ? { token, proofKey: cleanProofKey } : { token };
}

export function isNativeSecureStorageAvailable(): boolean {
  return Capacitor.isNativePlatform();
}

export function getMemoryProfileSecrets(profileId: string): ProfileSecrets | undefined {
  return memoryVault.get(profileId);
}

export function setMemoryProfileSecrets(profileId: string, secrets: ProfileSecrets): void {
  const normalized = normalizeSecrets(secrets);
  if (normalized) {
    memoryVault.set(profileId, normalized);
  }
}

export function clearMemorySecretsForTests(): void {
  memoryVault.clear();
}

export async function loadAllProfileSecrets(): Promise<Record<string, ProfileSecrets>> {
  const result: Record<string, ProfileSecrets> = {};

  if (Capacitor.isNativePlatform()) {
    try {
      const res = await SecureStorageNative.getAll();
      const entries = res?.entries ?? {};
      for (const [key, rawJson] of Object.entries(entries)) {
        if (!key.startsWith(SECRET_KEY_PREFIX) || typeof rawJson !== 'string') continue;
        const profileId = key.slice(SECRET_KEY_PREFIX.length);
        try {
          const parsed = normalizeSecrets(JSON.parse(rawJson) as Partial<ProfileSecrets>);
          if (parsed) {
            result[profileId] = parsed;
            memoryVault.set(profileId, parsed);
          }
        } catch {
          // Ignore malformed entry
        }
      }
    } catch {
      // Fallback to whatever is already in memory
    }
  }

  for (const [profileId, secrets] of memoryVault.entries()) {
    if (!result[profileId]) {
      result[profileId] = secrets;
    }
  }

  return result;
}

export async function saveProfileSecrets(profileId: string, secrets: ProfileSecrets): Promise<void> {
  const normalized = normalizeSecrets(secrets);
  if (!normalized) return;

  memoryVault.set(profileId, normalized);

  if (Capacitor.isNativePlatform()) {
    try {
      await SecureStorageNative.set({
        key: toVaultKey(profileId),
        value: JSON.stringify(normalized),
      });
    } catch {
      // Non-fatal: secrets remain available in memory for current session
    }
  }
}

export async function deleteProfileSecrets(profileId: string): Promise<void> {
  memoryVault.delete(profileId);

  if (Capacitor.isNativePlatform()) {
    try {
      await SecureStorageNative.remove({ key: toVaultKey(profileId) });
    } catch {
      // Ignore native delete errors
    }
  }
}
