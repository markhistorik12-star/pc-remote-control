import '@testing-library/jest-dom/vitest';
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { render, screen, fireEvent, waitFor, cleanup } from '@testing-library/react';
import PairingModal from '../PairingModal';
import * as api from '../../services/api';
import * as qrScanner from '../../services/qrScanner';

describe('PairingModal — All 3 Connection Modes (QR, Wi-Fi, Manual)', () => {
  const sampleFp = 'B'.repeat(64);
  const sampleQr = `pcremote://pair?ip=192.168.0.11&port=5050&token=4au75d&name=DESKTOP-CASA&fp=${sampleFp}`;

  let stopTrackMock: ReturnType<typeof vi.fn>;
  let getUserMediaMock: ReturnType<typeof vi.fn>;

  beforeEach(() => {
    vi.restoreAllMocks();
    vi.spyOn(api, 'discoverPcsOnWifi').mockResolvedValue([]);

    stopTrackMock = vi.fn();
    getUserMediaMock = vi.fn().mockResolvedValue({
      getTracks: () => [{ stop: stopTrackMock }],
    } as unknown as MediaStream);

    Object.defineProperty(navigator, 'mediaDevices', {
      configurable: true,
      writable: true,
      value: { getUserMedia: getUserMediaMock },
    });

    vi.spyOn(HTMLMediaElement.prototype, 'play').mockResolvedValue(undefined);
  });

  afterEach(() => {
    cleanup();
    delete window.BarcodeDetector;
  });

  it('decodes QR via pure-JS canvas fallback even when Android WebView BarcodeDetector is missing or returns empty', async () => {
    // Simulate Android System WebView where BarcodeDetector exists in Blink but returns [] silently
    window.BarcodeDetector = class {
      async detect() {
        return [];
      }
    };

    vi.spyOn(qrScanner, 'decodeQrFromVideoElement').mockResolvedValue(sampleQr);

    const onConnect = vi.fn().mockResolvedValue({
      success: true,
      message: 'Vinculado con DESKTOP-CASA',
    });
    const onClose = vi.fn();

    render(<PairingModal isOpen={true} mode="add" onClose={onClose} onConnect={onConnect} />);

    fireEvent.click(screen.getByRole('button', { name: /Código QR/i }));

    await waitFor(() => {
      expect(onConnect).toHaveBeenCalledWith(
        expect.objectContaining({
          ip: '192.168.0.11',
          port: 5050,
          token: '4AU75D',
          hostname: 'DESKTOP-CASA',
          certFingerprint: sampleFp,
        })
      );
    });

    await waitFor(() => {
      expect(onClose).toHaveBeenCalledTimes(1);
    });
  });

  it('displays visible diagnostic error, retry button, and offline-save with fingerprint when QR connection fails', async () => {
    delete window.BarcodeDetector;
    vi.spyOn(qrScanner, 'decodeQrFromVideoElement').mockResolvedValue(sampleQr);

    const onConnect = vi
      .fn()
      .mockResolvedValueOnce({
        success: false,
        message: 'No se pudo conectar a 192.168.0.11:5050. Revisa el Wi-Fi o el Firewall.',
      })
      .mockResolvedValueOnce({
        success: true,
        message: 'Perfil guardado',
      });
    const onClose = vi.fn();

    render(<PairingModal isOpen={true} mode="add" onClose={onClose} onConnect={onConnect} />);

    fireEvent.click(screen.getByRole('button', { name: /Código QR/i }));

    // Error MUST be visibly shown inside the QR tab (never swallowed or hidden!)
    const errAlert = await screen.findByText(
      /No se pudo conectar a 192\.168\.0\.11:5050\. Revisa el Wi-Fi o el Firewall\./i
    );
    expect(errAlert).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Escanear otro QR/i })).toBeInTheDocument();

    const saveOfflineBtn = screen.getByRole('button', { name: /Guardar perfil sin conectar ahora/i });
    fireEvent.click(saveOfflineBtn);

    await waitFor(() => {
      expect(onConnect).toHaveBeenLastCalledWith(
        expect.objectContaining({
          ip: '192.168.0.11',
          port: 5050,
          token: '4AU75D',
          hostname: 'DESKTOP-CASA',
          certFingerprint: sampleFp,
          skipVerify: true,
        })
      );
      expect(onClose).toHaveBeenCalled();
    });
  });

  it('does NOT restart camera stream when parent re-renders with new callbacks or user types profile name', async () => {
    delete window.BarcodeDetector;
    vi.spyOn(qrScanner, 'decodeQrFromVideoElement').mockResolvedValue(null);

    const { rerender } = render(
      <PairingModal
        isOpen={true}
        mode="add"
        onClose={() => {}}
        onConnect={async () => ({ success: true, message: 'OK' })}
      />
    );

    fireEvent.click(screen.getByRole('button', { name: /Código QR/i }));
    await waitFor(() => expect(getUserMediaMock).toHaveBeenCalledTimes(1));

    // Type profile name while camera is open
    fireEvent.change(screen.getByPlaceholderText(/PC Escritorio/i), {
      target: { value: 'Mi Notebook' },
    });

    // Simulate parent App re-render passing brand-new inline functions
    rerender(
      <PairingModal
        isOpen={true}
        mode="add"
        onClose={() => {}}
        onConnect={async () => ({ success: true, message: 'OK' })}
      />
    );

    expect(getUserMediaMock).toHaveBeenCalledTimes(1);
    expect(stopTrackMock).not.toHaveBeenCalled();
  });

  it('shows clear feedback without killing camera when scanning a non-PCRemote QR code', async () => {
    delete window.BarcodeDetector;
    vi.spyOn(qrScanner, 'decodeQrFromVideoElement').mockResolvedValueOnce('https://example.com/menu');

    render(
      <PairingModal
        isOpen={true}
        mode="add"
        onClose={() => {}}
        onConnect={async () => ({ success: true, message: 'OK' })}
      />
    );

    fireEvent.click(screen.getByRole('button', { name: /Código QR/i }));

    expect(
      await screen.findByText(/no pertenece a PC Remote Hub/i)
    ).toBeInTheDocument();
    expect(stopTrackMock).not.toHaveBeenCalled();
  });

  it('Wi-Fi mode auto-selects first discovered PC, accepts spaced tokens, and forwards TLS fingerprint', async () => {
    vi.spyOn(api, 'discoverPcsOnWifi').mockResolvedValue([
      { hostname: 'PC-SALA', ip: '192.168.31.10', port: 5050, fingerprint: sampleFp },
      { hostname: 'PC-OFICINA', ip: '192.168.31.22', port: 5050, fingerprint: 'C'.repeat(64) },
    ]);

    const onConnect = vi.fn().mockResolvedValue({ success: true, message: 'Conectado' });
    const onClose = vi.fn();

    render(<PairingModal isOpen={true} mode="add" onClose={onClose} onConnect={onConnect} />);

    await screen.findByText('PC-SALA');

    // User pastes spaced token like "4 A U 7 5 D" shown on the PC window
    const tokenInput = screen.getByPlaceholderText('ABC234');
    fireEvent.change(tokenInput, { target: { value: '4 a u 7 5 d' } });

    fireEvent.click(screen.getByRole('button', { name: /Guardar y conectar/i }));

    await waitFor(() => {
      expect(onConnect).toHaveBeenCalledWith(
        expect.objectContaining({
          ip: '192.168.31.10',
          port: 5050,
          token: '4AU75D',
          hostname: 'PC-SALA',
          certFingerprint: sampleFp,
        })
      );
    });
  });

  it('Manual mode smart-pastes "IP: x.x.x.x:port | Token: XXXXXX" and re-probes rotated cert in edit mode', async () => {
    const onConnect = vi.fn().mockResolvedValue({ success: true, message: 'Actualizado' });
    const onClose = vi.fn();

    render(
      <PairingModal
        isOpen={true}
        mode="edit"
        editingProfile={{
          id: 'prof_1',
          name: 'PC Viejo',
          icon: 'desktop',
          ip: '192.168.0.10',
          port: 5050,
          token: 'OLDTOK',
          hostname: 'OLD-PC',
          certFingerprint: 'D'.repeat(64),
        }}
        onClose={onClose}
        onConnect={onConnect}
      />
    );

    const ipInput = screen.getByPlaceholderText('192.168.0.10');
    fireEvent.change(ipInput, {
      target: { value: 'IP: 192.168.0.11:5055 | Token: 4 A U 7 5 D' },
    });

    fireEvent.click(screen.getByRole('button', { name: /Guardar cambios/i }));

    await waitFor(() => {
      expect(onConnect).toHaveBeenCalledWith(
        expect.objectContaining({
          id: 'prof_1',
          ip: '192.168.0.11',
          port: 5055,
          token: '4AU75D',
          certFingerprint: undefined, // Must NOT pass stale 'D'.repeat(64) when credentials changed in Manual tab!
          skipVerify: false,
        })
      );
    });
  });
});
