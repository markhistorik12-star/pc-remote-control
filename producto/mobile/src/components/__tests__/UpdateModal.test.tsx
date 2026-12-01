import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent, cleanup } from '@testing-library/react';
import UpdateModal, { UpdateBanner } from '../UpdateModal';
import type { AppUpdateInfo } from '../../services/updater';

describe('UpdateBanner & UpdateModal', () => {
  afterEach(() => {
    cleanup();
  });

  const sampleUpdate: AppUpdateInfo = {
    updateAvailable: true,
    currentVersion: '1.7.0',
    latestVersion: '1.8.0',
    title: 'PC Remote Hub v1.8.0',
    changelog: [
      { kind: 'heading', text: 'Novedades' },
      { kind: 'bullet', text: 'Auto-actualización con un toque' },
      { kind: 'bullet', text: 'Parche de estabilidad en Escritorio en Vivo' },
    ],
    apkDownloadUrl:
      'https://github.com/markhistorik12-star/pc-remote-control/releases/download/v1.8.0/PCRemote-Product.apk',
    htmlUrl: 'https://github.com/markhistorik12-star/pc-remote-control/releases/tag/v1.8.0',
  };

  it('renders UpdateBanner with preview and opens details modal on click', () => {
    const onOpen = vi.fn();
    const onDismiss = vi.fn();
    render(<UpdateBanner info={sampleUpdate} onOpenDetails={onOpen} onDismiss={onDismiss} />);

    expect(screen.getByText('Nueva actualización v1.8.0')).toBeTruthy();
    expect(screen.getByText('Auto-actualización con un toque')).toBeTruthy();
    fireEvent.click(screen.getByText('Ver'));
    expect(onOpen).toHaveBeenCalledTimes(1);
  });

  it('renders UpdateModal showing version transition and changelog items', () => {
    render(<UpdateModal isOpen info={sampleUpdate} onClose={vi.fn()} />);

    expect(screen.getByText('v1.7.0 → v1.8.0')).toBeTruthy();
    expect(screen.getByText('Novedades para Android (.apk)')).toBeTruthy();
    expect(screen.getByText('Auto-actualización con un toque')).toBeTruthy();
    expect(screen.getByText('Parche de estabilidad en Escritorio en Vivo')).toBeTruthy();
    expect(screen.getByText('Descargar e instalar v1.8.0')).toBeTruthy();
  });
});
