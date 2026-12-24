import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { render, screen, fireEvent, waitFor, cleanup } from '@testing-library/react';
import FileTransferModal from '../FileTransferModal';
import type { DeviceProfile } from '../../hooks/useSettings';

describe('FileTransferModal', () => {
  const originalFetch = globalThis.fetch;

  beforeEach(() => {
    vi.restoreAllMocks();
  });

  afterEach(() => {
    cleanup();
    globalThis.fetch = originalFetch;
  });

  it('renders send/receive tabs and lists PC files cleanly', async () => {
    const fetchMock = vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({
        success: true,
        message: 'OK',
        root: 'downloads',
        currentPath: '',
        entries: [
          {
            name: 'Proyecto',
            relativePath: 'Proyecto',
            isDirectory: true,
            size: 0,
            modifiedAt: Date.now(),
          },
          {
            name: 'factura.pdf',
            relativePath: 'factura.pdf',
            isDirectory: false,
            size: 2048,
            modifiedAt: Date.now(),
          },
        ],
      }),
    });
    globalThis.fetch = fetchMock as unknown as typeof fetch;

    render(
      <FileTransferModal
        isOpen
        onClose={vi.fn()}
        ip="192.168.0.10"
        port={5050}
        token="ABC234"
        pcName="MI-PC"
        onNotify={vi.fn()}
      />
    );

    expect(screen.getByText('↑ Enviar al PC')).toBeTruthy();
    expect(screen.getByText('↓ Descargar del PC')).toBeTruthy();
    expect(screen.getByText('⇄ PC a PC')).toBeTruthy();
    expect(screen.getByText('Toca para elegir archivos del teléfono')).toBeTruthy();

    fireEvent.click(screen.getByText('↓ Descargar del PC'));

    await waitFor(() => {
      expect(screen.getByText('Proyecto')).toBeTruthy();
      expect(screen.getByText('factura.pdf')).toBeTruthy();
    });

    const searchInput = screen.getByPlaceholderText('Filtrar archivo o carpeta...');
    fireEvent.change(searchInput, { target: { value: 'factura' } });
    expect(screen.getByText('factura.pdf')).toBeTruthy();
    expect(screen.queryByText('Proyecto')).toBeNull();
  });

  it('supports PC-to-PC bridge tab with 1 GB limit and profile swapping', async () => {
    const profiles: DeviceProfile[] = [
      { id: 'pc1', name: 'PC Personal', icon: 'desktop', ip: '192.168.0.10', port: 5050, token: 'AAA111' },
      { id: 'pc2', name: 'Notebook', icon: 'laptop', ip: '192.168.0.20', port: 5050, token: 'BBB222' },
    ];

    const fetchMock = vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({
        success: true,
        message: 'OK',
        root: 'downloads',
        currentPath: '',
        entries: [
          {
            name: 'video-4k.mp4',
            relativePath: 'video-4k.mp4',
            isDirectory: false,
            size: 650 * 1024 * 1024, // 650 MB (now allowed up to 1 GB!)
            modifiedAt: Date.now(),
          },
          {
            name: 'imagen-iso.iso',
            relativePath: 'imagen-iso.iso',
            isDirectory: false,
            size: 1300 * 1024 * 1024, // 1.3 GB (blocked > 1 GB)
            modifiedAt: Date.now(),
          },
        ],
      }),
    });
    globalThis.fetch = fetchMock as unknown as typeof fetch;

    const onSyncProfiles = vi.fn();

    render(
      <FileTransferModal
        isOpen
        onClose={vi.fn()}
        ip="192.168.0.10"
        port={5050}
        token="AAA111"
        pcName="PC Personal"
        profiles={profiles}
        activeProfileId="pc1"
        profileStatuses={{ pc1: 'online', pc2: 'online' }}
        onSyncProfiles={onSyncProfiles}
        onNotify={vi.fn()}
      />
    );

    expect(screen.getByText(/hasta 1 GB c\/u/i)).toBeTruthy();

    fireEvent.click(screen.getByText('⇄ PC a PC'));
    expect(onSyncProfiles).toHaveBeenCalled();

    await waitFor(() => {
      expect(screen.getByText('video-4k.mp4')).toBeTruthy();
      expect(screen.getByText('imagen-iso.iso')).toBeTruthy();
    });

    const passBtn = screen.getByText('Pasar →') as HTMLButtonElement;
    const tooLargeBtn = screen.getByText('> 1 GB') as HTMLButtonElement;
    expect(passBtn.disabled).toBe(false);
    expect(tooLargeBtn.disabled).toBe(true);

    // Swap source and target PCs
    const sourceSelect = screen.getByLabelText('PC Origen') as HTMLSelectElement;
    const targetSelect = screen.getByLabelText('PC Destino') as HTMLSelectElement;
    expect(sourceSelect.value).toBe('pc1');
    expect(targetSelect.value).toBe('pc2');

    fireEvent.click(screen.getByLabelText('Intercambiar PC origen y destino'));
    expect(sourceSelect.value).toBe('pc2');
    expect(targetSelect.value).toBe('pc1');
  });
});
