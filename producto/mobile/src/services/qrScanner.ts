import jsQR from 'jsqr';

export interface BarcodeDetectorLike {
  detect: (source: ImageBitmapSource) => Promise<Array<{ rawValue: string }>>;
}

interface BarcodeDetectorConstructorLike {
  new (options?: { formats: string[] }): BarcodeDetectorLike;
  getSupportedFormats?: () => Promise<string[]>;
}

export async function createNativeQrDetectorIfSupported(): Promise<BarcodeDetectorLike | null> {
  if (typeof window === 'undefined' || !window.BarcodeDetector) {
    return null;
  }
  const Ctor = window.BarcodeDetector as unknown as BarcodeDetectorConstructorLike;
  try {
    if (typeof Ctor.getSupportedFormats === 'function') {
      const formats = await Ctor.getSupportedFormats();
      if (!Array.isArray(formats) || !formats.includes('qr_code')) {
        return null;
      }
    }
    return new Ctor({ formats: ['qr_code'] });
  } catch {
    return null;
  }
}

export function decodeQrFromRgbaPixels(
  data: Uint8ClampedArray,
  width: number,
  height: number
): string | null {
  if (!width || !height || data.length < width * height * 4) {
    return null;
  }
  try {
    const code = jsQR(data, width, height, { inversionAttempts: 'attemptBoth' });
    return code?.data?.trim() || null;
  } catch {
    return null;
  }
}

export async function decodeQrFromVideoElement(
  video: HTMLVideoElement,
  canvas?: HTMLCanvasElement | null,
  nativeDetector?: BarcodeDetectorLike | null
): Promise<string | null> {
  if (nativeDetector) {
    try {
      const detected = await nativeDetector.detect(video);
      if (detected.length > 0 && detected[0]?.rawValue?.trim()) {
        return detected[0].rawValue.trim();
      }
    } catch {
      // Fall through immediately to pure-JS canvas decoder
    }
  }

  const vw = video.videoWidth;
  const vh = video.videoHeight;
  if (video.readyState < 2 || vw <= 0 || vh <= 0) {
    return null;
  }

  const workCanvas = canvas ?? document.createElement('canvas');
  const ctx = workCanvas.getContext('2d', { willReadFrequently: true });
  if (!ctx) {
    return null;
  }

  // Pass 1: Full camera frame scaled to max 680px (detects QR anywhere in camera field of view)
  const maxDim = 680;
  const scale = Math.min(1, maxDim / Math.max(vw, vh));
  const fw = Math.max(1, Math.round(vw * scale));
  const fh = Math.max(1, Math.round(vh * scale));
  workCanvas.width = fw;
  workCanvas.height = fh;
  ctx.drawImage(video, 0, 0, fw, fh);
  const fullImg = ctx.getImageData(0, 0, fw, fh);
  const fullHit = decodeQrFromRgbaPixels(fullImg.data, fw, fh);
  if (fullHit) {
    return fullHit;
  }

  // Pass 2: High-detail center square crop for dense Version-9 QR codes (with SHA-256 fp)
  const minSide = Math.min(vw, vh);
  if (minSide >= 320) {
    const cropSourceSide = Math.round(minSide * 0.68);
    const sx = Math.round((vw - cropSourceSide) / 2);
    const sy = Math.round((vh - cropSourceSide) / 2);
    const targetSide = Math.min(560, cropSourceSide);
    workCanvas.width = targetSide;
    workCanvas.height = targetSide;
    ctx.drawImage(video, sx, sy, cropSourceSide, cropSourceSide, 0, 0, targetSide, targetSide);
    const cropImg = ctx.getImageData(0, 0, targetSide, targetSide);
    const cropHit = decodeQrFromRgbaPixels(cropImg.data, targetSide, targetSide);
    if (cropHit) {
      return cropHit;
    }
  }

  return null;
}

export async function decodeQrFromImageFile(file: File): Promise<string | null> {
  if (typeof document === 'undefined') return null;

  const loadBitmap = (): Promise<HTMLImageElement> =>
    new Promise((resolve, reject) => {
      const url = URL.createObjectURL(file);
      const img = new Image();
      img.onload = () => {
        URL.revokeObjectURL(url);
        resolve(img);
      };
      img.onerror = () => {
        URL.revokeObjectURL(url);
        reject(new Error('No se pudo cargar la imagen'));
      };
      img.src = url;
    });

  try {
    const img = await loadBitmap();
    const nw = img.naturalWidth || img.width;
    const nh = img.naturalHeight || img.height;
    if (nw <= 0 || nh <= 0) return null;

    const canvas = document.createElement('canvas');
    const ctx = canvas.getContext('2d', { willReadFrequently: true });
    if (!ctx) return null;

    for (const targetMax of [900, 1500]) {
      const scale = Math.min(1, targetMax / Math.max(nw, nh));
      const w = Math.max(1, Math.round(nw * scale));
      const h = Math.max(1, Math.round(nh * scale));
      canvas.width = w;
      canvas.height = h;
      ctx.drawImage(img, 0, 0, w, h);
      const imageData = ctx.getImageData(0, 0, w, h);
      const decoded = decodeQrFromRgbaPixels(imageData.data, w, h);
      if (decoded) return decoded;
    }
    return null;
  } catch {
    return null;
  }
}
