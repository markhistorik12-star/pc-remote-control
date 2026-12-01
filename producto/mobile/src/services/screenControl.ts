import { Capacitor, registerPlugin } from '@capacitor/core';

interface ScreenControlPluginApi {
  setImmersiveLandscape(options: { enabled: boolean }): Promise<{ enabled: boolean }>;
}

const ScreenControlNative = registerPlugin<ScreenControlPluginApi>('ScreenControl');

export async function setImmersiveLandscape(enabled: boolean): Promise<void> {
  if (Capacitor.isNativePlatform()) {
    try {
      await ScreenControlNative.setImmersiveLandscape({ enabled });
    } catch {
      // Ignore native failures gracefully
    }
    return;
  }

  // Web/PWA fallback: attempt Fullscreen API + Screen Orientation lock silently
  try {
    if (enabled) {
      if (document.documentElement.requestFullscreen && !document.fullscreenElement) {
        await document.documentElement.requestFullscreen();
      }
      const orientation = screen.orientation as ScreenOrientation & {
        lock?: (mode: string) => Promise<void>;
      };
      if (orientation?.lock) {
        await orientation.lock('landscape');
      }
    } else {
      const orientation = screen.orientation as ScreenOrientation & {
        unlock?: () => void;
      };
      if (orientation?.unlock) {
        orientation.unlock();
      }
      if (document.fullscreenElement && document.exitFullscreen) {
        await document.exitFullscreen();
      }
    }
  } catch {
    // Fullscreen / orientation lock may be unavailable in non-fullscreen contexts
  }
}
