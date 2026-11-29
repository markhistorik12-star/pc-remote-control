import '@testing-library/jest-dom/vitest';
import '@testing-library/jest-dom/vitest';
import { describe, it, expect, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import AppList from '../AppList';
import type { AppItem } from '../../services/api';

describe('AppList running indicators and port badges', () => {
  const sampleApps: AppItem[] = [
    {
      id: '1',
      name: 'Google Chrome',
      exePath: 'C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe',
      arguments: '',
      kind: 'browser',
      selected: true,
      isRunning: false,
    },
    {
      id: '2',
      name: 'BT4decomp',
      exePath: 'G:\\Jueguitos\\BT4decomp\\BT4decomp.exe',
      arguments: '',
      kind: 'port',
      selected: true,
      isRunning: true,
    },
    {
      id: '3',
      name: 'Discord',
      exePath: 'C:\\Users\\Acer\\AppData\\Local\\Discord\\Update.exe',
      arguments: '--processStart Discord.exe',
      kind: 'standard',
      selected: true,
      isRunning: true,
    },
  ];

  it('displays running count, "Abierta" badges, Port label, and preserves list order', () => {
    render(
      <AppList
        apps={sampleApps}
        ip="192.168.1.10"
        port={5050}
        token="ABC234"
        onOpenApp={vi.fn()}
        onCloseApp={vi.fn()}
        onOpenBrowserRemote={vi.fn()}
        onOpenCatalog={vi.fn()}
      />
    );

    // Header running summary
    expect(screen.getByText('2 abiertas')).toBeInTheDocument();

    // Port subtitle
    expect(screen.getByText('Port / Portable')).toBeInTheDocument();

    // Running badges only on BT4decomp and Discord
    expect(screen.getByLabelText('BT4decomp abierta en el PC')).toBeInTheDocument();
    expect(screen.getByLabelText('Discord abierta en el PC')).toBeInTheDocument();
    expect(screen.queryByLabelText('Google Chrome abierta en el PC')).not.toBeInTheDocument();

    // Exact original order preserved (Google Chrome -> BT4decomp -> Discord)
    const items = screen.getAllByRole('listitem');
    expect(items).toHaveLength(3);
    expect(items[0]).toHaveTextContent('Google Chrome');
    expect(items[1]).toHaveTextContent('BT4decomp');
    expect(items[2]).toHaveTextContent('Discord');
  });
});
