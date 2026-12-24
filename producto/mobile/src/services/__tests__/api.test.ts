import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { Capacitor } from '@capacitor/core';
import {
  MAX_FILE_TRANSFER_BYTES,
  BRIDGE_MAX_BYTES,
  isValidTargetEndpoint,
  parseQrPairingString,
  parseManualConnectionInput,
  sanitizeTokenInput,
  discoverPcsOnWifi,
  uploadFileToPc,
  getAppIconUrl,
  getDesktopWsUrl,
  getFileDownloadUrl,
  checkHealth,
  openApp,
  computeDiscoveryProof,
  verifyDiscoveredHostIdentity,
} from '../api';
import * as tlsTrust from '../tlsTrust';

describe('API Security & Validation', () => {
  const originalFetch = globalThis.fetch;

  beforeEach(() => {
    vi.restoreAllMocks();
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
  });

  it('validates target host and port strictly against URL injection', () => {
    expect(isValidTargetEndpoint('192.168.0.10', 5050)).toBe(true);
    expect(isValidTargetEndpoint('my-pc.local', 5050)).toBe(true);
    expect(isValidTargetEndpoint('', 5050)).toBe(false);
    expect(isValidTargetEndpoint('192.168.0.10/evil', 5050)).toBe(false);
    expect(isValidTargetEndpoint('evil.com?x=1#', 5050)).toBe(false);
    expect(isValidTargetEndpoint('user@192.168.0.10', 5050)).toBe(false);
    expect(isValidTargetEndpoint('192.168.0.10', 0)).toBe(false);
    expect(isValidTargetEndpoint('192.168.0.10', 70000)).toBe(false);
  });

  it('parses valid QR pairing URIs including SHA-256 TLS fingerprint and rejects malformed payloads', () => {
    const sampleFp = 'A'.repeat(64);
    const valid = parseQrPairingString(
      `pcremote://pair?ip=192.168.1.25&port=5050&token=ab34cd&name=DESKTOP-GAMING&fp=${sampleFp.toLowerCase()}`
    );
    expect(valid).toEqual({
      ip: '192.168.1.25',
      port: 5050,
      token: 'AB34CD',
      hostname: 'DESKTOP-GAMING',
      certFingerprint: sampleFp,
    });

    expect(parseQrPairingString('https://example.com?ip=1.1.1.1&token=ABCDEF')).toBeNull();
    expect(parseQrPairingString('pcremote://pair?ip=192.168.1.25/attack&port=5050&token=AB34CD')).toBeNull();
    expect(parseQrPairingString('pcremote://pair?ip=192.168.1.25&port=99999&token=AB34CD')).toBeNull();
    expect(parseQrPairingString('pcremote://pair?ip=192.168.1.25&port=5050&token=SHORT')).toBeNull();
  });

  it('builds encrypted HTTPS/WSS URLs safely and rejects invalid hosts', () => {
    expect(getAppIconUrl('192.168.0.10', 5050, 'ABC234', 'steam_1')).toBe(
      'https://192.168.0.10:5050/api/apps/icon/steam_1?token=ABC234'
    );
    expect(getAppIconUrl('192.168.0.10/bad', 5050, 'ABC234', 'steam_1')).toBe('');

    const wsUrl = getDesktopWsUrl('192.168.0.10', 5050, 'ABC234', {
      monitor: 1,
      quality: 72,
      maxWidth: 1920,
      fps: 12,
    });
    expect(wsUrl).toBe(
      'wss://192.168.0.10:5050/api/desktop/ws?token=ABC234&monitor=1&quality=72&maxWidth=1920&fps=12'
    );
    expect(getDesktopWsUrl('192.168.0.10/evil', 5050, 'ABC234')).toBe('');
    expect(getDesktopWsUrl('192.168.0.10', 5050, '')).toBe('');

    const dlUrl = getFileDownloadUrl('192.168.0.10', 5050, 'ABC234', 'downloads', 'Mis Fotos/foto 1.jpg');
    expect(dlUrl).toBe(
      'https://192.168.0.10:5050/api/files/download?root=downloads&path=Mis+Fotos%2Ffoto+1.jpg&token=ABC234'
    );
    expect(getFileDownloadUrl('192.168.0.10/bad', 5050, 'ABC234', 'downloads', 'a.txt')).toBe('');
    expect(getFileDownloadUrl('192.168.0.10', 5050, 'ABC234', 'downloads', '')).toBe('');
  });

  it('sends GET requests without body and attaches Bearer header', async () => {
    const fetchMock = vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({ success: true, message: 'Conectado', hostname: 'TEST-PC' }),
    });
    globalThis.fetch = fetchMock as unknown as typeof fetch;

    const res = await checkHealth('192.168.0.10', 5050, 'ABC234');
    expect(res.success).toBe(true);
    expect(res.hostname).toBe('TEST-PC');

    const [, init] = fetchMock.mock.calls[0];
    expect(init.method).toBe('GET');
    expect(init.body).toBeUndefined();
    expect(init.headers.Authorization).toBe('Bearer ABC234');
  });

  it('handles HTTP 401 and network failures gracefully without throwing', async () => {
    globalThis.fetch = vi.fn().mockResolvedValue({
      ok: false,
      status: 401,
      json: async () => ({ success: false, message: 'Token inválido o ausente' }),
    }) as unknown as typeof fetch;

    const unauthorized = await openApp('192.168.0.10', 5050, 'WRONG1', 'app123');
    expect(unauthorized.success).toBe(false);
    expect(unauthorized.message).toContain('Token');

    globalThis.fetch = vi.fn().mockRejectedValue(new Error('Network down')) as unknown as typeof fetch;
    const offline = await openApp('192.168.0.10', 5050, 'ABC234', 'app123');
    expect(offline.success).toBe(false);
  });

  it('computes RFC 2104 HMAC-SHA256 discovery proof identical to .NET agent and rejects impostor proofs', async () => {
    const proofKey = '0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef';
    const fixedNonce = 'aabbccddeeff00112233445566778899';

    expect(computeDiscoveryProof(proofKey, fixedNonce)).toBe(
      'd1b1637240baa9fa725ca585da5132e97120b6d4c2790911729028666e1f3362'
    );

    // Rejects invalid proofKey without making network calls
    const badKeyFetch = vi.fn();
    globalThis.fetch = badKeyFetch as unknown as typeof fetch;
    expect(await verifyDiscoveredHostIdentity('192.168.0.25', 5050, 'MY-PC', 'short')).toBe(false);
    expect(badKeyFetch).not.toHaveBeenCalled();

    // Rejects impostor returning forged proof without ever sending Authorization header
    globalThis.fetch = vi.fn(async (_url: RequestInfo | URL, init?: RequestInit) => {
      const headers = (init?.headers || {}) as Record<string, string>;
      expect(headers.Authorization).toBeUndefined();
      return {
        ok: true,
        status: 200,
        json: async () => ({
          product: 'PCRemoteHub',
          hostname: 'MY-PC',
          proof: 'a'.repeat(64),
        }),
      } as Response;
    }) as unknown as typeof fetch;

    expect(await verifyDiscoveredHostIdentity('192.168.0.25', 5050, 'MY-PC', proofKey)).toBe(false);

    // Accepts genuine host signing the exact random challenge nonce
    globalThis.fetch = vi.fn(async (url: RequestInfo | URL, init?: RequestInit) => {
      const headers = (init?.headers || {}) as Record<string, string>;
      expect(headers.Authorization).toBeUndefined();
      const nonce = new URL(String(url)).searchParams.get('nonce') || '';
      expect(nonce.length).toBeGreaterThanOrEqual(32);
      return {
        ok: true,
        status: 200,
        json: async () => ({
          product: 'PCRemoteHub',
          hostname: 'MY-PC',
          proof: computeDiscoveryProof(proofKey, nonce),
        }),
      } as Response;
    }) as unknown as typeof fetch;

    expect(await verifyDiscoveredHostIdentity('192.168.0.25', 5050, 'MY-PC', proofKey)).toBe(true);
  });

  it('parses manual pasted connection text, host:port strings, QR URIs, and spaced tokens', () => {
    expect(sanitizeTokenInput('4 a u-7 5 d!!')).toBe('4AU75D');
    expect(sanitizeTokenInput('  ab12cd34  ')).toBe('AB12CD');

    expect(parseManualConnectionInput('IP: 192.168.0.11:5050 | Token: 4 A U 7 5 D')).toEqual({
      ip: '192.168.0.11',
      port: 5050,
      token: '4AU75D',
    });

    expect(parseManualConnectionInput('192.168.31.18:5055')).toEqual({
      ip: '192.168.31.18',
      port: 5055,
    });

    expect(parseManualConnectionInput('https://10.0.0.45:5050/')).toEqual({
      ip: '10.0.0.45',
      port: 5050,
    });

    const fp = 'E'.repeat(64);
    expect(
      parseManualConnectionInput(
        `pcremote://pair?ip=192.168.1.99&port=5050&token=zz99aa&name=WORK-PC&fp=${fp}`
      )
    ).toEqual({
      ip: '192.168.1.99',
      port: 5050,
      token: 'ZZ99AA',
      hostname: 'WORK-PC',
      certFingerprint: fp,
    });
  });

  it('discoverPcsOnWifi prioritizes device active Wi-Fi subnet and skips phone own IP', async () => {
    vi.spyOn(tlsTrust, 'getLocalLanIps').mockResolvedValue(['192.168.68.105']);

    const probedUrls: string[] = [];
    globalThis.fetch = vi.fn(async (url: RequestInfo | URL) => {
      const urlStr = String(url);
      probedUrls.push(urlStr);
      if (urlStr.includes('192.168.68.12:5050')) {
        return {
          ok: true,
          status: 200,
          json: async () => ({
            product: 'PCRemoteHub',
            hostname: 'DECO-PC',
            port: 5050,
            version: '1.9.4',
            fingerprint: 'F'.repeat(64),
          }),
        } as Response;
      }
      throw new Error('timeout');
    }) as unknown as typeof fetch;

    const found = await discoverPcsOnWifi(undefined, 5050);
    expect(found).toEqual([
      {
        hostname: 'DECO-PC',
        ip: '192.168.68.12',
        port: 5050,
        version: '1.9.4',
        fingerprint: 'F'.repeat(64),
      },
    ]);
    // Phone's own IP (192.168.68.105) must never be probed
    expect(probedUrls.some((u) => u.includes('192.168.68.105:'))).toBe(false);
    // Found on non-hardcoded 192.168.68.x mesh subnet in first wave!
    expect(probedUrls[0]).toContain('192.168.68.');
  });

  it('enforces 1 GB transfer limit and streams multi-megabyte native uploads in 4 MB chunks', async () => {
    expect(MAX_FILE_TRANSFER_BYTES).toBe(1024 * 1024 * 1024);
    expect(BRIDGE_MAX_BYTES).toBe(1024 * 1024 * 1024);

    // Rejects > 1 GB before making network calls
    const oversizedMock = { size: MAX_FILE_TRANSFER_BYTES + 1, name: 'too-big.iso' } as File;
    const rejected = await uploadFileToPc('192.168.0.10', 5050, 'ABC234', oversizedMock);
    expect(rejected.success).toBe(false);
    expect(rejected.message).toMatch(/1 GB/);

    // Simulate 9 MB file on native Android -> must split into 3 chunks (4 MB + 4 MB + 1 MB)
    vi.spyOn(Capacitor, 'isNativePlatform').mockReturnValue(true);
    const reqJsonSpy = vi
      .spyOn(tlsTrust, 'nativePinnedRequestJson')
      .mockImplementation(async ({ endpoint }) => {
        if (endpoint === '/api/files/upload/init') {
          return {
            status: 200,
            body: JSON.stringify({ success: true, uploadId: '0123456789abcdef0123456789abcdef' }),
          };
        }
        if (endpoint === '/api/files/upload/complete') {
          return {
            status: 200,
            body: JSON.stringify({
              success: true,
              message: 'Guardado en el PC: clip.mp4',
              fileName: 'clip.mp4',
              size: 9 * 1024 * 1024,
            }),
          };
        }
        return { status: 200, body: '{"success":true}' };
      });

    const chunkOffsets: string[] = [];
    vi.spyOn(tlsTrust, 'nativePinnedUploadChunk').mockImplementation(async ({ offset }) => {
      chunkOffsets.push(offset);
      return { status: 200, body: '{"success":true}' };
    });

    const nineMbBlob = new Blob([new Uint8Array(9 * 1024 * 1024)], { type: 'video/mp4' });
    const progressMarks: number[] = [];
    const res = await uploadFileToPc(
      '192.168.0.10',
      5050,
      'ABC234',
      nineMbBlob,
      'received',
      '',
      (pct) => progressMarks.push(pct),
      'clip.mp4'
    );

    expect(res.success).toBe(true);
    expect(res.fileName).toBe('clip.mp4');
    expect(reqJsonSpy).toHaveBeenCalledTimes(2); // init + complete
    expect(chunkOffsets).toEqual(['0', String(4 * 1024 * 1024), String(8 * 1024 * 1024)]);
    expect(progressMarks[progressMarks.length - 1]).toBe(100);
  });
});
