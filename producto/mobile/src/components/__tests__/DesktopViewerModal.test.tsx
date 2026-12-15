import { render, screen, fireEvent, waitFor, cleanup, act } from '@testing-library/react';
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import DesktopViewerModal from '../DesktopViewerModal';

class MockWebSocket {
  static OPEN = 1;
  static instances: MockWebSocket[] = [];

  url: string;
  readyState = MockWebSocket.OPEN;
  binaryType = 'blob';
  sentMessages: string[] = [];
  closed = false;
  onopen: (() => void) | null = null;
  onmessage: ((ev: { data: unknown }) => void) | null = null;
  onerror: (() => void) | null = null;
  onclose: (() => void) | null = null;

  constructor(url: string) {
    this.url = url;
    MockWebSocket.instances.push(this);
    queueMicrotask(() => {
      this.onopen?.();
    });
  }

  send(data: string) {
    this.sentMessages.push(data);
  }

  close() {
    this.closed = true;
    this.readyState = 3;
  }
}

describe('DesktopViewerModal (Interactive Remote Desktop)', () => {
  const originalWs = globalThis.WebSocket;
  const originalFetch = globalThis.fetch;

  beforeEach(() => {
    MockWebSocket.instances = [];
    globalThis.WebSocket = MockWebSocket as unknown as typeof WebSocket;
    globalThis.fetch = vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({
        success: true,
        monitors: [
          { index: 0, name: 'Pantalla 1 (Principal)', x: 0, y: 0, width: 1920, height: 1080, isPrimary: true },
          { index: 1, name: 'Pantalla 2', x: 1920, y: 0, width: 1920, height: 1080, isPrimary: false },
        ],
      }),
    }) as unknown as typeof fetch;
  });

  afterEach(() => {
    cleanup();
    vi.useRealTimers();
    globalThis.WebSocket = originalWs;
    globalThis.fetch = originalFetch;
  });

  it('connects at 60 FPS on canvas, cycles presets, toggles immersive fullscreen, and cleans up on close', async () => {
    const onClose = vi.fn();
    const { unmount } = render(
      <DesktopViewerModal
        isOpen={true}
        onClose={onClose}
        ip="192.168.0.10"
        port={5050}
        token="ABC234"
        pcName="PC Escritorio"
      />
    );

    expect(MockWebSocket.instances).toHaveLength(1);
    const ws = MockWebSocket.instances[0];
    expect(ws.url).toContain('wss://192.168.0.10:5050/api/desktop/ws?token=ABC234');
    expect(ws.url).toContain('fps=60');

    // Renders on accelerated <canvas>
    const canvas = screen.getByLabelText('Pantalla del PC');
    expect(canvas.tagName.toLowerCase()).toBe('canvas');

    await waitFor(() => {
      expect(screen.getByLabelText('Cambiar monitor')).toBeTruthy();
    });

    // Send a quick Windows shortcut (Mostrar Escritorio)
    fireEvent.click(screen.getByText('Escritorio'));
    expect(ws.sentMessages.some((m) => m.includes('"key":"show-desktop"'))).toBe(true);

    // Open keyboard input bar and send Unicode text
    fireEvent.click(screen.getByText('⌨️ Teclado'));
    const input = screen.getByPlaceholderText('Escribe texto o contraseña para enviar al PC...');
    fireEvent.change(input, { target: { value: 'Hola Mundo!' } });
    fireEvent.click(screen.getByText('Enviar'));
    expect(ws.sentMessages.some((m) => m.includes('"type":"text"') && m.includes('Hola Mundo!'))).toBe(true);

    // Cycle presets: 60 FPS -> 30 FPS -> 720p -> 1080p -> Ahorro
    const qualityBtn = screen.getByLabelText('Cambiar calidad y FPS');
    expect(qualityBtn.textContent).toBe('60 FPS');
    fireEvent.click(qualityBtn);
    expect(qualityBtn.textContent).toBe('30 FPS');
    fireEvent.click(qualityBtn);
    expect(qualityBtn.textContent).toBe('720p');
    fireEvent.click(qualityBtn);
    expect(qualityBtn.textContent).toBe('1080p');
    expect(ws.sentMessages.some((m) => m.includes('"maxWidth":1920'))).toBe(true);
    fireEvent.click(qualityBtn);
    expect(qualityBtn.textContent).toBe('Ahorro');
    expect(ws.sentMessages.some((m) => m.includes('"maxWidth":960') && m.includes('"fps":10'))).toBe(true);

    // Enter immersive horizontal fullscreen -> hides bars and displays floating menu button
    fireEvent.click(screen.getByLabelText('Pantalla completa horizontal'));
    expect(screen.queryByText('Escritorio')).toBeNull();
    const floatingMenu = screen.getByLabelText('Mostrar herramientas');
    expect(floatingMenu).toBeTruthy();

    // Open overlay HUD from floating button and exit fullscreen
    fireEvent.click(floatingMenu);
    expect(screen.getByText('Escritorio')).toBeTruthy();
    fireEvent.click(screen.getByLabelText('Salir de pantalla completa'));
    expect(screen.queryByLabelText('Mostrar herramientas')).toBeNull();

    // Unmount closes the WebSocket cleanly so PC returns to 0% CPU
    unmount();
    expect(ws.closed).toBe(true);
  });

  it('activates 3x precision magnifier on hold+drag in direct mode and clicks accurately on release', async () => {
    vi.useFakeTimers();
    render(
      <DesktopViewerModal
        isOpen={true}
        onClose={vi.fn()}
        ip="192.168.0.10"
        port={5050}
        token="ABC234"
        pcName="PC Escritorio"
      />
    );

    const ws = MockWebSocket.instances[0];
    const canvas = screen.getByLabelText('Pantalla del PC') as HTMLCanvasElement;
    const stage = canvas.parentElement as HTMLDivElement;

    // Mock bounding boxes so normalized coordinates compute cleanly in jsdom
    vi.spyOn(canvas, 'getBoundingClientRect').mockReturnValue({
      left: 0,
      top: 0,
      width: 400,
      height: 225,
      right: 400,
      bottom: 225,
      x: 0,
      y: 0,
      toJSON: () => ({}),
    });
    vi.spyOn(stage, 'getBoundingClientRect').mockReturnValue({
      left: 0,
      top: 0,
      width: 400,
      height: 300,
      right: 400,
      bottom: 300,
      x: 0,
      y: 0,
      toJSON: () => ({}),
    });

    // Hold finger on stage for 240ms -> opens 3x Precision Magnifier
    fireEvent.pointerDown(stage, { pointerId: 1, clientX: 200, clientY: 150 });
    act(() => {
      vi.advanceTimersByTime(240);
    });

    expect(screen.getByTestId('precision-magnifier')).toBeTruthy();

    // Slide finger toward top-right (e.g. aiming for a window close 'X')
    act(() => {
      vi.advanceTimersByTime(50);
    });
    fireEvent.pointerMove(stage, { pointerId: 1, clientX: 380, clientY: 20 });
    expect(ws.sentMessages.some((m) => m.includes('"type":"move"'))).toBe(true);

    // Release finger -> sends exact click at (0.95, ~0.089) and hides magnifier
    fireEvent.pointerUp(stage, { pointerId: 1, clientX: 380, clientY: 20 });
    expect(screen.queryByTestId('precision-magnifier')).toBeNull();
    expect(
      ws.sentMessages.some((m) => m.includes('"type":"click"') && m.includes('"button":"left"') && m.includes('0.95'))
    ).toBe(true);
  });

  it('streams at native monitor width and higher quality while zoomed, then returns to the preset', async () => {
    globalThis.fetch = vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({
        success: true,
        monitors: [{ index: 0, name: 'Pantalla 1', x: 0, y: 0, width: 2560, height: 1440, isPrimary: true }],
      }),
    }) as unknown as typeof fetch;

    render(
      <DesktopViewerModal isOpen={true} onClose={vi.fn()} ip="192.168.0.10" port={5050} token="ABC234" pcName="PC" />
    );
    const ws = MockWebSocket.instances[0];
    const lastConfig = () => JSON.parse([...ws.sentMessages].reverse().find((m) => m.includes('"type":"config"'))!);

    expect(lastConfig()).toMatchObject({ maxWidth: 1280, quality: 54 });

    fireEvent.click(screen.getByLabelText('Acercar zoom'));
    // native width arrives with the async monitor list
    await waitFor(() => expect(lastConfig()).toMatchObject({ maxWidth: 2560, quality: 82, fps: 60 }));

    fireEvent.click(screen.getByLabelText('Alejar zoom'));
    expect(lastConfig()).toMatchObject({ maxWidth: 1280, quality: 54 });

    // Ahorro mode keeps its low resolution even when zoomed, to save data
    const qualityBtn = screen.getByLabelText('Cambiar calidad y FPS');
    while (qualityBtn.textContent !== 'Ahorro') fireEvent.click(qualityBtn);
    fireEvent.click(screen.getByLabelText('Acercar zoom'));
    expect(lastConfig()).toMatchObject({ maxWidth: 960, quality: 45, fps: 10 });
  });
});
