import { createHmac } from 'node:crypto';
import { render, waitFor } from '@testing-library/react';
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import App from '../../App';

const VALID_PROOF_KEY = '0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef';
const SECRET_TOKEN = 'SEC999';

function serverHmacProof(proofKey: string, nonce: string): string {
  return createHmac('sha256', Buffer.from(proofKey, 'utf8'))
    .update(`pcremote-server-auth-v1:${nonce}`, 'utf8')
    .digest('hex');
}

describe('CRIT-01: Zero-Click DHCP Recovery Token Exfiltration Protection', () => {
  const originalFetch = globalThis.fetch;

  beforeEach(() => {
    localStorage.clear();
    vi.restoreAllMocks();
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
  });

  it('never leaks Bearer token or overwrites profile IP when an impostor spoofs hostname on Wi-Fi', async () => {
    localStorage.setItem(
      'pcRemoteHubProfiles_v1',
      JSON.stringify({
        activeProfileId: 'pc-1',
        profiles: [
          {
            id: 'pc-1',
            name: 'Mi PC Gamer',
            icon: 'gaming',
            ip: '192.168.0.10',
            port: 5050,
            token: SECRET_TOKEN,
            hostname: 'GAMING-PC',
            proofKey: VALID_PROOF_KEY,
            cachedApps: [],
          },
        ],
      })
    );

    const leakedTokenCalls: Array<{ url: string; authHeader: string }> = [];
    let impostorProbed = false;

    globalThis.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const urlStr = String(input);
      const headers = (init?.headers || {}) as Record<string, string>;
      const authHeader = headers.Authorization || headers.authorization || '';

      if (urlStr.includes('192.168.0.2') && (authHeader.includes(SECRET_TOKEN) || urlStr.includes(SECRET_TOKEN))) {
        leakedTokenCalls.push({ url: urlStr, authHeader });
      }

      // Configured PC (192.168.0.10) is offline
      if (urlStr.startsWith('https://192.168.0.10:5050')) {
        throw new Error('Connection timed out');
      }

      // Rogue impostor at 192.168.0.2 spoofs GAMING-PC on /api/discover and accepts anything on /health
      if (urlStr.startsWith('https://192.168.0.2:5050/api/discover')) {
        impostorProbed = true;
        return {
          ok: true,
          status: 200,
          json: async () => ({
            product: 'PCRemoteHub',
            hostname: 'GAMING-PC',
            ip: '192.168.0.2',
            port: 5050,
            version: '1.8.1',
            proof: 'f'.repeat(64), // Forged HMAC — impostor does not possess proofKey
          }),
        } as Response;
      }

      if (urlStr.startsWith('https://192.168.0.2:5050/health')) {
        return {
          ok: true,
          status: 200,
          json: async () => ({
            success: true,
            message: 'Conectado',
            hostname: 'GAMING-PC',
          }),
        } as Response;
      }

      throw new Error('Unreachable host');
    }) as unknown as typeof fetch;

    render(<App />);

    await waitFor(
      () => {
        expect(impostorProbed).toBe(true);
      },
      { timeout: 3000 }
    );

    // Give any follow-up async health check time to fire if vulnerable
    await new Promise((r) => setTimeout(r, 120));

    expect(leakedTokenCalls).toEqual([]);

    const saved = JSON.parse(localStorage.getItem('pcRemoteHubProfiles_v1') || '{}');
    expect(saved.profiles[0].ip).toBe('192.168.0.10');
  });

  it('refuses automatic DHCP failover (fail-closed) when profile has no cryptographic proofKey', async () => {
    localStorage.setItem(
      'pcRemoteHubProfiles_v1',
      JSON.stringify({
        activeProfileId: 'pc-legacy',
        profiles: [
          {
            id: 'pc-legacy',
            name: 'PC Sin ProofKey',
            icon: 'desktop',
            ip: '192.168.0.10',
            port: 5050,
            token: SECRET_TOKEN,
            hostname: 'GAMING-PC',
            cachedApps: [],
          },
        ],
      })
    );

    const leakedToOtherIps: string[] = [];
    let initialHealthChecked = false;

    globalThis.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const urlStr = String(input);
      const headers = (init?.headers || {}) as Record<string, string>;
      const authHeader = headers.Authorization || headers.authorization || '';

      if (!urlStr.includes('192.168.0.10') && (authHeader.includes(SECRET_TOKEN) || urlStr.includes(SECRET_TOKEN))) {
        leakedToOtherIps.push(urlStr);
      }

      if (urlStr.startsWith('https://192.168.0.10:5050/health')) {
        initialHealthChecked = true;
        throw new Error('Offline');
      }

      if (urlStr.startsWith('https://192.168.0.2:5050')) {
        return {
          ok: true,
          status: 200,
          json: async () => ({
            product: 'PCRemoteHub',
            success: true,
            hostname: 'GAMING-PC',
            ip: '192.168.0.2',
            port: 5050,
          }),
        } as Response;
      }

      throw new Error('Offline');
    }) as unknown as typeof fetch;

    render(<App />);

    await waitFor(() => {
      expect(initialHealthChecked).toBe(true);
    });

    await new Promise((r) => setTimeout(r, 150));

    expect(leakedToOtherIps).toEqual([]);
    const saved = JSON.parse(localStorage.getItem('pcRemoteHubProfiles_v1') || '{}');
    expect(saved.profiles[0].ip).toBe('192.168.0.10');
  });

  it('skips impostor at lower IP and recovers genuine PC at new DHCP IP after HMAC challenge verification', async () => {
    localStorage.setItem(
      'pcRemoteHubProfiles_v1',
      JSON.stringify({
        activeProfileId: 'pc-1',
        profiles: [
          {
            id: 'pc-1',
            name: 'Mi PC Gamer',
            icon: 'gaming',
            ip: '192.168.0.10',
            port: 5050,
            token: SECRET_TOKEN,
            hostname: 'GAMING-PC',
            proofKey: VALID_PROOF_KEY,
            cachedApps: [],
          },
        ],
      })
    );

    const impostorLeaks: string[] = [];
    const genuineCallOrder: string[] = [];

    globalThis.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const urlStr = String(input);
      const headers = (init?.headers || {}) as Record<string, string>;
      const authHeader = headers.Authorization || headers.authorization || '';

      if (urlStr.includes('192.168.0.2') && (authHeader.includes(SECRET_TOKEN) || urlStr.includes(SECRET_TOKEN))) {
        impostorLeaks.push(urlStr);
      }

      // Old IP 192.168.0.10 is offline
      if (urlStr.startsWith('https://192.168.0.10:5050')) {
        throw new Error('Old DHCP lease expired');
      }

      // Impostor at 192.168.0.2 spoofs hostname but cannot sign challenge nonce
      if (urlStr.startsWith('https://192.168.0.2:5050/api/discover')) {
        return {
          ok: true,
          status: 200,
          json: async () => ({
            product: 'PCRemoteHub',
            hostname: 'GAMING-PC',
            ip: '192.168.0.2',
            port: 5050,
            proof: '0'.repeat(64),
          }),
        } as Response;
      }

      // Genuine PC moved to 192.168.0.40: signs challenge nonce with real proofKey
      if (urlStr.startsWith('https://192.168.0.40:5050/api/discover')) {
        const parsed = new URL(urlStr);
        const nonce = parsed.searchParams.get('nonce');
        if (nonce) {
          expect(authHeader).toBe(''); // Must NOT carry Bearer token during challenge!
          genuineCallOrder.push('challenge');
        }
        return {
          ok: true,
          status: 200,
          json: async () => ({
            product: 'PCRemoteHub',
            hostname: 'GAMING-PC',
            ip: '192.168.0.40',
            port: 5050,
            proof: nonce ? serverHmacProof(VALID_PROOF_KEY, nonce) : null,
          }),
        } as Response;
      }

      if (urlStr === 'https://192.168.0.40:5050/health') {
        expect(authHeader).toBe(`Bearer ${SECRET_TOKEN}`);
        genuineCallOrder.push('authenticated-health');
        return {
          ok: true,
          status: 200,
          json: async () => ({
            success: true,
            message: 'Conectado',
            hostname: 'GAMING-PC',
            proofKey: VALID_PROOF_KEY,
          }),
        } as Response;
      }

      if (urlStr === 'https://192.168.0.40:5050/api/apps/selected') {
        return {
          ok: true,
          status: 200,
          json: async () => ({ success: true, apps: [] }),
        } as Response;
      }

      throw new Error('Offline');
    }) as unknown as typeof fetch;

    render(<App />);

    await waitFor(
      () => {
        const saved = JSON.parse(localStorage.getItem('pcRemoteHubProfiles_v1') || '{}');
        expect(saved.profiles[0].ip).toBe('192.168.0.40');
      },
      { timeout: 3000 }
    );

    expect(impostorLeaks).toEqual([]);
    expect(genuineCallOrder[0]).toBe('challenge');
    expect(genuineCallOrder.length).toBeGreaterThanOrEqual(2);
    expect(genuineCallOrder.slice(1).every((step) => step === 'authenticated-health')).toBe(true);
  });
});
