import { useState, useCallback, useRef, useEffect } from 'react';
import type { AppItem } from '../services/api';
import { normalizeSha256Fingerprint, syncPinnedHosts } from '../services/tlsTrust';
import {
  deleteProfileSecrets,
  getMemoryProfileSecrets,
  isNativeSecureStorageAvailable,
  loadAllProfileSecrets,
  saveProfileSecrets,
  setMemoryProfileSecrets,
  type ProfileSecrets,
} from '../services/secureStorage';

export type ProfileIconKey = 'desktop' | 'laptop' | 'gaming' | 'work';

export interface DeviceProfile {
  id: string;
  name: string;
  icon: ProfileIconKey;
  ip: string;
  port: number;
  token: string;
  hostname?: string;
  certFingerprint?: string;
  proofKey?: string;
  cachedApps?: AppItem[];
  lastConnectedAt?: number;
}

export interface Settings {
  ip: string;
  port: number;
  token: string;
  hostname?: string;
}

interface StoredProfileMetadata {
  id: string;
  name: string;
  icon: ProfileIconKey;
  ip: string;
  port: number;
  hostname?: string;
  certFingerprint?: string;
  cachedApps?: AppItem[];
  lastConnectedAt?: number;
}

interface StoredProfilesState {
  profiles: DeviceProfile[];
  activeProfileId: string | null;
}

interface InitialLoadResult {
  state: StoredProfilesState;
  pendingNativeMetadata: StoredProfileMetadata[];
  preferredActiveId: string | null;
  migratedSecrets: Array<{ id: string; secrets: ProfileSecrets }>;
}

const PROFILES_STORAGE_KEY = 'pcRemoteHubProfiles_v1';
const LEGACY_STORAGE_KEY = 'pcRemoteHubSettings';

function generateId(): string {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
    return crypto.randomUUID();
  }
  return `pc_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 8)}`;
}

function normalizeIcon(icon?: string): ProfileIconKey {
  if (icon === 'laptop' || icon === 'gaming' || icon === 'work' || icon === 'desktop') {
    return icon;
  }
  return 'desktop';
}

function normalizeProofKey(raw?: string): string | undefined {
  if (typeof raw !== 'string') return undefined;
  const clean = raw.trim().toLowerCase();
  return /^[0-9a-f]{64}$/.test(clean) ? clean : undefined;
}

function toSafeMetadata(p: DeviceProfile): StoredProfileMetadata {
  return {
    id: p.id,
    name: p.name,
    icon: p.icon,
    ip: p.ip,
    port: p.port,
    hostname: p.hostname,
    certFingerprint: p.certFingerprint,
    cachedApps: p.cachedApps,
    lastConnectedAt: p.lastConnectedAt,
  };
}

function persistMetadataOnly(profiles: StoredProfileMetadata[], activeProfileId: string | null) {
  try {
    localStorage.setItem(
      PROFILES_STORAGE_KEY,
      JSON.stringify({
        profiles,
        activeProfileId,
      })
    );
  } catch {
    // Ignore quota errors
  }
}

function persistState(next: StoredProfilesState) {
  // MED-08: Never persist Bearer tokens or HMAC proofKeys in WebView localStorage
  persistMetadataOnly(next.profiles.map(toSafeMetadata), next.activeProfileId);
}

function loadInitialState(): InitialLoadResult {
  const migratedSecrets: Array<{ id: string; secrets: ProfileSecrets }> = [];
  const pendingNativeMetadata: StoredProfileMetadata[] = [];

  try {
    const raw = localStorage.getItem(PROFILES_STORAGE_KEY);
    if (raw) {
      const parsed = JSON.parse(raw);
      if (Array.isArray(parsed?.profiles)) {
        const profiles: DeviceProfile[] = [];
        let foundPlaintextSecrets = false;

        for (const p of parsed.profiles as Array<Partial<DeviceProfile>>) {
          if (!p || !p.ip) continue;
          const id = p.id || generateId();
          const meta: StoredProfileMetadata = {
            id,
            name: (p.name || p.hostname || p.ip || 'Mi PC').trim(),
            icon: normalizeIcon(p.icon),
            ip: String(p.ip).trim(),
            port: Number(p.port) || 5050,
            hostname: p.hostname || '',
            certFingerprint: normalizeSha256Fingerprint(p.certFingerprint),
            cachedApps: Array.isArray(p.cachedApps) ? p.cachedApps : [],
            lastConnectedAt: p.lastConnectedAt,
          };

          const legacyToken = typeof p.token === 'string' ? p.token.trim().toUpperCase() : '';
          const legacyProofKey = normalizeProofKey(p.proofKey);
          if (legacyToken || legacyProofKey) {
            foundPlaintextSecrets = true;
          }

          if (legacyToken) {
            const secrets: ProfileSecrets = legacyProofKey
              ? { token: legacyToken, proofKey: legacyProofKey }
              : { token: legacyToken };
            setMemoryProfileSecrets(id, secrets);
            migratedSecrets.push({ id, secrets });
            profiles.push({
              ...meta,
              token: legacyToken,
              proofKey: legacyProofKey,
            });
            continue;
          }

          const memSecrets = getMemoryProfileSecrets(id);
          if (memSecrets?.token) {
            profiles.push({
              ...meta,
              token: memSecrets.token,
              proofKey: memSecrets.proofKey,
            });
          } else {
            // Token lives in Android Keystore SecureStorage; hydrate asynchronously
            pendingNativeMetadata.push(meta);
          }
        }

        const preferredActiveId =
          typeof parsed.activeProfileId === 'string' ? parsed.activeProfileId : null;

        if (foundPlaintextSecrets) {
          // Immediately scrub plaintext tokens/proofKeys from localStorage
          const allMetadata = [...profiles.map(toSafeMetadata), ...pendingNativeMetadata];
          persistMetadataOnly(allMetadata, preferredActiveId);
        }

        const hasActive = profiles.some((p) => p.id === preferredActiveId);
        return {
          state: {
            profiles,
            activeProfileId: hasActive ? preferredActiveId : profiles[0]?.id ?? null,
          },
          pendingNativeMetadata,
          preferredActiveId,
          migratedSecrets,
        };
      }
    }

    // Migrate legacy single-PC settings automatically if present, then scrub legacy key
    const legacyRaw = localStorage.getItem(LEGACY_STORAGE_KEY);
    if (legacyRaw) {
      const legacy = JSON.parse(legacyRaw);
      if (legacy?.ip && legacy?.token) {
        const id = generateId();
        const token = String(legacy.token).trim().toUpperCase();
        const migrated: DeviceProfile = {
          id,
          name: (legacy.hostname || legacy.ip || 'Mi PC').trim(),
          icon: 'desktop',
          ip: String(legacy.ip).trim(),
          port: Number(legacy.port) || 5050,
          token,
          hostname: legacy.hostname || '',
          cachedApps: [],
          lastConnectedAt: Date.now(),
        };
        const secrets: ProfileSecrets = { token };
        setMemoryProfileSecrets(id, secrets);
        migratedSecrets.push({ id, secrets });

        const initial: StoredProfilesState = {
          profiles: [migrated],
          activeProfileId: migrated.id,
        };
        persistState(initial);
        localStorage.removeItem(LEGACY_STORAGE_KEY);
        return {
          state: initial,
          pendingNativeMetadata: [],
          preferredActiveId: migrated.id,
          migratedSecrets,
        };
      }
    }
  } catch {
    // Ignore storage read errors
  }

  return {
    state: { profiles: [], activeProfileId: null },
    pendingNativeMetadata: [],
    preferredActiveId: null,
    migratedSecrets,
  };
}

export interface UpsertProfileInput {
  id?: string;
  name?: string;
  icon?: ProfileIconKey;
  ip: string;
  port: number;
  token: string;
  hostname?: string;
  certFingerprint?: string;
  proofKey?: string;
}

export function useSettings() {
  const initialLoadRef = useRef<InitialLoadResult | null>(null);
  if (initialLoadRef.current === null) {
    initialLoadRef.current = loadInitialState();
  }

  const [state, setState] = useState<StoredProfilesState>(() => initialLoadRef.current!.state);
  const [isHydrated, setIsHydrated] = useState<boolean>(
    () => initialLoadRef.current!.pendingNativeMetadata.length === 0 || !isNativeSecureStorageAvailable()
  );
  const stateRef = useRef<StoredProfilesState>(state);
  stateRef.current = state;

  useEffect(() => {
    const initial = initialLoadRef.current;
    if (!initial) return;
    let cancelled = false;

    const hydrateAndMigrate = async () => {
      try {
        // 1) Persist any legacy secrets scrubbed from localStorage into native Android Keystore
        for (const item of initial.migratedSecrets) {
          await saveProfileSecrets(item.id, item.secrets);
        }

        // 2) Hydrate profiles whose tokens live exclusively in native SecureStorage
        if (initial.pendingNativeMetadata.length > 0 && isNativeSecureStorageAvailable()) {
          const secretsMap = await loadAllProfileSecrets();
          if (cancelled) return;

          const hydrated: DeviceProfile[] = [];
          for (const meta of initial.pendingNativeMetadata) {
            const sec = secretsMap[meta.id];
            if (sec?.token) {
              hydrated.push({
                ...meta,
                token: sec.token,
                proofKey: sec.proofKey,
              });
            }
          }

          if (hydrated.length > 0) {
            setState((prev) => {
              const existingIds = new Set(prev.profiles.map((p) => p.id));
              const merged = [...prev.profiles];
              for (const h of hydrated) {
                if (!existingIds.has(h.id)) {
                  merged.push(h);
                }
              }
              const preferred = initial.preferredActiveId ?? prev.activeProfileId;
              const nextActive = merged.some((p) => p.id === preferred)
                ? preferred
                : merged[0]?.id ?? null;
              const nextState = { profiles: merged, activeProfileId: nextActive };
              stateRef.current = nextState;
              return nextState;
            });
          }
        }
      } finally {
        if (!cancelled) {
          setIsHydrated(true);
        }
      }
    };

    void hydrateAndMigrate();
    return () => {
      cancelled = true;
    };
  }, []);

  useEffect(() => {
    if (!isHydrated) return;
    void syncPinnedHosts(state.profiles);
  }, [state.profiles, isHydrated]);

  const commit = useCallback((next: StoredProfilesState) => {
    stateRef.current = next;
    persistState(next);
    setState(next);
  }, []);

  const activeProfile =
    state.profiles.find((p) => p.id === state.activeProfileId) ?? state.profiles[0] ?? null;

  const selectProfile = useCallback(
    (id: string) => {
      const prev = stateRef.current;
      if (!prev.profiles.some((p) => p.id === id)) return;
      commit({ ...prev, activeProfileId: id });
    },
    [commit]
  );

  const upsertProfile = useCallback(
    (input: UpsertProfileInput): DeviceProfile => {
      const prev = stateRef.current;
      const cleanIp = input.ip.trim();
      const cleanPort = Number(input.port) || 5050;
      const cleanToken = input.token.trim().toUpperCase();
      const cleanHostname = (input.hostname || '').trim();
      const cleanFp = normalizeSha256Fingerprint(input.certFingerprint);
      const customName = (input.name || '').trim();
      const chosenIcon = normalizeIcon(input.icon);

      // Edit mode by explicit ID, or deduplicate if adding an already-saved IP:port
      const existingIndex = input.id
        ? prev.profiles.findIndex((p) => p.id === input.id)
        : prev.profiles.findIndex((p) => p.ip === cleanIp && p.port === cleanPort);

      let savedProfile: DeviceProfile;
      let nextProfiles: DeviceProfile[];

      if (existingIndex >= 0) {
        const existing = prev.profiles[existingIndex];
        const resolvedHost = cleanHostname || existing.hostname || '';
        const resolvedName = customName || existing.name || resolvedHost || cleanIp;
        const incomingProofKey = normalizeProofKey(input.proofKey);
        const preservedProofKey =
          incomingProofKey ?? (existing.token === cleanToken ? existing.proofKey : undefined);

        savedProfile = {
          ...existing,
          name: resolvedName,
          icon: input.icon ? chosenIcon : existing.icon,
          ip: cleanIp,
          port: cleanPort,
          token: cleanToken,
          hostname: resolvedHost,
          certFingerprint: cleanFp || existing.certFingerprint,
          proofKey: preservedProofKey,
          lastConnectedAt: Date.now(),
        };
        nextProfiles = [...prev.profiles];
        nextProfiles[existingIndex] = savedProfile;
      } else {
        const resolvedName = customName || cleanHostname || cleanIp;
        savedProfile = {
          id: generateId(),
          name: resolvedName,
          icon: chosenIcon,
          ip: cleanIp,
          port: cleanPort,
          token: cleanToken,
          hostname: cleanHostname,
          certFingerprint: cleanFp,
          proofKey: normalizeProofKey(input.proofKey),
          cachedApps: [],
          lastConnectedAt: Date.now(),
        };
        nextProfiles = [...prev.profiles, savedProfile];
      }

      void saveProfileSecrets(savedProfile.id, {
        token: savedProfile.token,
        proofKey: savedProfile.proofKey,
      });

      commit({
        profiles: nextProfiles,
        activeProfileId: savedProfile.id,
      });

      return savedProfile;
    },
    [commit]
  );

  const updateProfileMeta = useCallback(
    (
      id: string,
      patch: Partial<
        Pick<
          DeviceProfile,
          | 'name'
          | 'icon'
          | 'hostname'
          | 'certFingerprint'
          | 'proofKey'
          | 'cachedApps'
          | 'lastConnectedAt'
        >
      >
    ) => {
      const prev = stateRef.current;
      const idx = prev.profiles.findIndex((p) => p.id === id);
      if (idx < 0) return;
      const current = prev.profiles[idx];

      let nextName = patch.name !== undefined ? patch.name.trim() : current.name;
      if (
        patch.name === undefined &&
        patch.hostname &&
        (current.name === current.ip || current.name === current.hostname)
      ) {
        nextName = patch.hostname;
      }
      if (!nextName) {
        nextName = patch.hostname || current.hostname || current.ip;
      }

      const normalizedPatch: typeof patch = {
        ...patch,
        ...(patch.certFingerprint !== undefined
          ? { certFingerprint: normalizeSha256Fingerprint(patch.certFingerprint) }
          : {}),
        ...(patch.proofKey !== undefined
          ? { proofKey: normalizeProofKey(patch.proofKey) }
          : {}),
      };

      const updated: DeviceProfile = {
        ...current,
        ...normalizedPatch,
        name: nextName,
      };
      if (patch.proofKey !== undefined) {
        void saveProfileSecrets(updated.id, {
          token: updated.token,
          proofKey: updated.proofKey,
        });
      }
      const nextProfiles = [...prev.profiles];
      nextProfiles[idx] = updated;
      commit({ ...prev, profiles: nextProfiles });
    },
    [commit]
  );

  const deleteProfile = useCallback(
    (id: string) => {
      const prev = stateRef.current;
      const remaining = prev.profiles.filter((p) => p.id !== id);
      const nextActive =
        prev.activeProfileId === id ? remaining[0]?.id ?? null : prev.activeProfileId;
      void deleteProfileSecrets(id);
      commit({
        profiles: remaining,
        activeProfileId: nextActive,
      });
    },
    [commit]
  );

  const settings: Settings = activeProfile
    ? {
        ip: activeProfile.ip,
        port: activeProfile.port,
        token: activeProfile.token,
        hostname: activeProfile.hostname,
      }
    : { ip: '', port: 5050, token: '', hostname: '' };

  return {
    settings,
    profiles: state.profiles,
    activeProfile,
    activeProfileId: activeProfile?.id ?? null,
    selectProfile,
    upsertProfile,
    updateProfileMeta,
    deleteProfile,
  };
}
