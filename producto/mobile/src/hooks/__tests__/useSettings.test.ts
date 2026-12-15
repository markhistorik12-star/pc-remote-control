import { renderHook, act } from '@testing-library/react';
import { describe, it, expect, beforeEach } from 'vitest';
import { useSettings } from '../useSettings';
import { clearMemorySecretsForTests } from '../../services/secureStorage';

describe('useSettings (multi-device profiles)', () => {
  beforeEach(() => {
    localStorage.clear();
    clearMemorySecretsForTests();
  });

  it('starts empty when no profiles or legacy settings exist', () => {
    const { result } = renderHook(() => useSettings());
    expect(result.current.profiles).toEqual([]);
    expect(result.current.activeProfile).toBeNull();
  });

  it('migrates legacy single-PC settings automatically', () => {
    localStorage.setItem(
      'pcRemoteHubSettings',
      JSON.stringify({ ip: '192.168.0.10', port: 5050, token: 'abc123', hostname: 'DESKTOP-MAIN' })
    );

    const { result } = renderHook(() => useSettings());
    expect(result.current.profiles).toHaveLength(1);
    expect(result.current.activeProfile?.name).toBe('DESKTOP-MAIN');
    expect(result.current.activeProfile?.token).toBe('ABC123');
  });

  it('supports adding multiple profiles, switching, editing, and deleting', () => {
    const { result } = renderHook(() => useSettings());

    let pc1Id = '';
    let pc2Id = '';

    act(() => {
      const p1 = result.current.upsertProfile({
        name: 'PC Sala',
        icon: 'gaming',
        ip: '192.168.0.10',
        port: 5050,
        token: 'aaa111',
        hostname: 'SALA-PC',
      });
      pc1Id = p1.id;
    });

    act(() => {
      const p2 = result.current.upsertProfile({
        name: 'Notebook Trabajo',
        icon: 'laptop',
        ip: '192.168.0.25',
        port: 5050,
        token: 'bbb222',
        hostname: 'WORK-LT',
      });
      pc2Id = p2.id;
    });

    expect(result.current.profiles).toHaveLength(2);
    expect(result.current.activeProfileId).toBe(pc2Id);

    // Switch back to PC 1
    act(() => {
      result.current.selectProfile(pc1Id);
    });
    expect(result.current.activeProfile?.name).toBe('PC Sala');

    // Rename PC 1
    act(() => {
      result.current.updateProfileMeta(pc1Id, { name: 'PC Principal' });
    });
    expect(result.current.activeProfile?.name).toBe('PC Principal');

    // Delete active profile -> falls back to remaining profile
    act(() => {
      result.current.deleteProfile(pc1Id);
    });
    expect(result.current.profiles).toHaveLength(1);
    expect(result.current.activeProfileId).toBe(pc2Id);
  });

  it('persists 64-hex proofKey and clears stale proofKey when token is manually changed offline', () => {
    const { result } = renderHook(() => useSettings());
    const validProofKey = 'ABCDEF0123456789'.repeat(4);
    let profileId = '';

    act(() => {
      const saved = result.current.upsertProfile({
        name: 'PC Seguro',
        icon: 'desktop',
        ip: '192.168.0.15',
        port: 5050,
        token: 'TOK111',
        hostname: 'SAFE-PC',
        proofKey: validProofKey,
      });
      profileId = saved.id;
    });

    expect(result.current.activeProfile?.proofKey).toBe(validProofKey.toLowerCase());

    // Editing name/IP while keeping same token preserves proofKey
    act(() => {
      result.current.upsertProfile({
        id: profileId,
        name: 'PC Seguro Renombrado',
        icon: 'desktop',
        ip: '192.168.0.15',
        port: 5050,
        token: 'TOK111',
        hostname: 'SAFE-PC',
      });
    });
    expect(result.current.activeProfile?.proofKey).toBe(validProofKey.toLowerCase());

    // Changing token offline without new server verification clears stale proofKey
    act(() => {
      result.current.upsertProfile({
        id: profileId,
        name: 'PC Seguro Renombrado',
        icon: 'desktop',
        ip: '192.168.0.15',
        port: 5050,
        token: 'TOK222',
        hostname: 'SAFE-PC',
      });
    });
    expect(result.current.activeProfile?.proofKey).toBeUndefined();
  });

  it('MED-08: never persists Bearer token or proofKey in localStorage and scrubs legacy plaintext entries', () => {
    const legacyProofKey = '0123456789abcdef'.repeat(4);
    localStorage.setItem(
      'pcRemoteHubSettings',
      JSON.stringify({ ip: '192.168.0.50', port: 5050, token: 'SECRET_LEGACY_TOK', hostname: 'LEGACY-PC' })
    );

    const { result } = renderHook(() => useSettings());
    expect(result.current.activeProfile?.token).toBe('SECRET_LEGACY_TOK');
    expect(localStorage.getItem('pcRemoteHubSettings')).toBeNull();
    expect(localStorage.getItem('pcRemoteHubProfiles_v1') || '').not.toContain('SECRET_LEGACY_TOK');

    act(() => {
      result.current.upsertProfile({
        name: 'PC Bóveda',
        icon: 'work',
        ip: '192.168.0.60',
        port: 5050,
        token: 'TOP_SECRET_BEARER',
        hostname: 'VAULT-PC',
        proofKey: legacyProofKey,
      });
    });

    const storedRaw = localStorage.getItem('pcRemoteHubProfiles_v1') || '';
    expect(storedRaw).toContain('VAULT-PC');
    expect(storedRaw).not.toContain('TOP_SECRET_BEARER');
    expect(storedRaw).not.toContain(legacyProofKey);
    expect(result.current.activeProfile?.token).toBe('TOP_SECRET_BEARER');
    expect(result.current.activeProfile?.proofKey).toBe(legacyProofKey);
  });
});
