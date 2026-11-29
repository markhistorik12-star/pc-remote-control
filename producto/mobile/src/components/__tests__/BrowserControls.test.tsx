import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent, cleanup } from '@testing-library/react';
import BrowserControls from '../BrowserControls';
import type { AppItem } from '../../services/api';

describe('BrowserControls', () => {
  afterEach(() => {
    cleanup();
  });

  const sampleBrowser: AppItem = {
    id: 'browser-brave',
    name: 'Brave',
    exePath: 'C:\\Program Files\\BraveSoftware\\Brave-Browser\\Application\\brave.exe',
    arguments: '',
    kind: 'browser',
    selected: true,
  };

  it('supports normal and incognito navigation plus quick private window launch', () => {
    const onNavigate = vi.fn();
    const onAction = vi.fn();

    render(
      <BrowserControls
        isOpen
        browser={sampleBrowser}
        ip="192.168.0.10"
        port={5050}
        token="ABC234"
        onClose={vi.fn()}
        onNavigate={onNavigate}
        onAction={onAction}
      />
    );

    // Normal search
    const input = screen.getByPlaceholderText('Buscar o abrir URL (ej: youtube.com)');
    fireEvent.change(input, { target: { value: 'github.com' } });
    fireEvent.click(screen.getByText('Ir'));
    expect(onNavigate).toHaveBeenCalledWith('github.com', 'browser-brave', false);

    // Enable incognito mode
    fireEvent.click(screen.getByRole('switch'));
    expect(screen.getByText('Incógnito activo')).toBeTruthy();

    // Quick site opens in incognito
    fireEvent.click(screen.getByText('YouTube'));
    expect(onNavigate).toHaveBeenCalledWith('https://www.youtube.com', 'browser-brave', true);

    // Blank private window button
    fireEvent.click(screen.getByText('+ Ventana privada'));
    expect(onAction).toHaveBeenCalledWith('incognito', 'browser-brave');
  });
});
