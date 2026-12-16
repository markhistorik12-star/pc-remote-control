import { describe, it, expect, afterEach } from 'vitest';
import {
  createNativeQrDetectorIfSupported,
  decodeQrFromRgbaPixels,
  decodeQrFromVideoElement,
} from '../qrScanner';

describe('qrScanner — Android WebView Hybrid QR Engine', () => {
  afterEach(() => {
    delete window.BarcodeDetector;
  });

  it('returns null when BarcodeDetector exists in Blink but getSupportedFormats omits qr_code', async () => {
    window.BarcodeDetector = class {
      static async getSupportedFormats() {
        return []; // Typical stubbed Android System WebView response
      }
      async detect() {
        return [];
      }
    };

    const detector = await createNativeQrDetectorIfSupported();
    expect(detector).toBeNull();
  });

  it('creates native detector when BarcodeDetector explicitly supports qr_code', async () => {
    window.BarcodeDetector = class {
      static async getSupportedFormats() {
        return ['ean_13', 'qr_code'];
      }
      async detect() {
        return [{ rawValue: 'pcremote://pair?ip=192.168.0.10&port=5050&token=ABC234' }];
      }
    };

    const detector = await createNativeQrDetectorIfSupported();
    expect(detector).not.toBeNull();
  });

  it('falls back safely without throwing when native detector throws NotSupportedError or invalid buffer is given', async () => {
    const brokenDetector = {
      detect: async () => {
        throw new DOMException('Barcode detection service unavailable', 'NotSupportedError');
      },
    };

    const dummyVideo = {
      readyState: 0,
      videoWidth: 0,
      videoHeight: 0,
    } as unknown as HTMLVideoElement;

    await expect(decodeQrFromVideoElement(dummyVideo, null, brokenDetector)).resolves.toBeNull();
    expect(decodeQrFromRgbaPixels(new Uint8ClampedArray(10), 10, 10)).toBeNull();
  });
});
