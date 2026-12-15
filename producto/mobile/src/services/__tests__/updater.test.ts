import { describe, it, expect } from 'vitest';
import {
  compareSemver,
  isAllowedGitHubAssetUrl,
  sanitizeGitHubReleasePageUrl,
  parseChangelogLines,
  parseSha256Manifest,
  downloadAndInstallApk,
} from '../updater';

describe('Mobile Auto-Updater Service', () => {
  it('compares semantic versions accurately', () => {
    expect(compareSemver('v1.8.0', '1.7.0')).toBe(1);
    expect(compareSemver('1.7.1', '1.7.0')).toBe(1);
    expect(compareSemver('1.7.0', '1.7.0')).toBe(0);
    expect(compareSemver('1.6.5', '1.7.0')).toBe(-1);
  });

  it('strictly validates official GitHub HTTPS release URLs', () => {
    expect(
      isAllowedGitHubAssetUrl(
        'https://github.com/markhistorik12-star/pc-remote-control/releases/download/v1.8.0/PCRemote-Product.apk'
      )
    ).toBe(true);
    expect(
      isAllowedGitHubAssetUrl('https://objects.githubusercontent.com/assets/apk')
    ).toBe(true);
    expect(
      isAllowedGitHubAssetUrl('https://raw.githubusercontent.com/attacker/repo/main/evil.apk')
    ).toBe(false);
    expect(
      isAllowedGitHubAssetUrl('https://github.com/markhistorik12-star/pc-remote-control/blob/main/a.apk')
    ).toBe(false);
    expect(isAllowedGitHubAssetUrl('http://github.com/markhistorik12-star/pc-remote-control/a.apk')).toBe(false);
    expect(isAllowedGitHubAssetUrl('https://evil.com/PCRemote-Product.apk')).toBe(false);

    expect(sanitizeGitHubReleasePageUrl('javascript:alert(1)')).toBe(
      'https://github.com/markhistorik12-star/pc-remote-control/releases/latest'
    );
  });

  it('parses markdown release notes into clean headings and bullets', () => {
    const items = parseChangelogLines(`## PC Remote Hub v1.8.0

### Novedades
- **Actualizaciones automáticas:** aviso dentro de la app.
- Parche de \`Wi-Fi\`.

### Archivos incluidos
- PCRemote-Product.apk`);

    expect(items).toEqual([
      { kind: 'heading', text: 'Novedades' },
      { kind: 'bullet', text: 'Actualizaciones automáticas: aviso dentro de la app.' },
      { kind: 'bullet', text: 'Parche de Wi-Fi.' },
    ]);
  });

  it('extracts ONLY Android (.apk) notes and excludes Windows (.exe) notes when separated', () => {
    const items = parseChangelogLines(`## PC Remote Hub v1.8.1

### Novedades Windows (.exe)
- Parche de elevación UAC en Windows.

### Novedades Android (.apk)
- **Lupa 3x:** precisión para botones pequeños.
- Pantalla completa horizontal real.

### Archivos incluidos
- PCRemote-Setup.exe
- PCRemote-Product.apk`);

    expect(items).toEqual([
      { kind: 'bullet', text: 'Lupa 3x: precisión para botones pequeños.' },
      { kind: 'bullet', text: 'Pantalla completa horizontal real.' },
    ]);
  });

  it('parses SHA256SUMS manifest and fails closed when expectedSha256 is missing', async () => {
    const manifest = `${'a'.repeat(64)}  PCRemote-Setup.exe\n${'b'.repeat(64)} *PCRemote-Product.apk\n`;
    expect(parseSha256Manifest(manifest, 'PCRemote-Product.apk')).toBe('b'.repeat(64));
    expect(parseSha256Manifest(manifest, 'missing.apk')).toBeNull();

    const res = await downloadAndInstallApk(
      'https://github.com/markhistorik12-star/pc-remote-control/releases/download/v1.9.0/PCRemote-Product.apk',
      null
    );
    expect(res.success).toBe(false);
    expect(res.message).toContain('SHA-256');
  });
});
