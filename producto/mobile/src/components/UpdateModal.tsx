import { useState } from 'react';
import {
  downloadAndInstallApk,
  sanitizeGitHubReleasePageUrl,
  type AppUpdateInfo,
} from '../services/updater';
import { XIcon } from './ui/Icons';

interface UpdateBannerProps {
  info: AppUpdateInfo;
  onOpenDetails: () => void;
  onDismiss: () => void;
}

export function UpdateBanner({ info, onOpenDetails, onDismiss }: UpdateBannerProps) {
  const firstChange = info.changelog.find((c) => c.kind === 'bullet')?.text;

  return (
    <div
      role="status"
      className="mb-4 p-3 rounded-2xl bg-gradient-to-r from-emerald-500/15 via-primary/15 to-card border border-emerald-500/40 shadow-lg flex items-center gap-3"
    >
      <div className="w-9 h-9 rounded-xl bg-emerald-500/20 border border-emerald-500/40 text-emerald-400 flex items-center justify-center flex-shrink-0 text-base font-bold">
        ↑
      </div>
      <button
        type="button"
        onClick={onOpenDetails}
        className="flex-1 min-w-0 text-left"
      >
        <div className="flex items-center gap-1.5">
          <span className="text-xs font-bold text-foreground truncate">
            Nueva actualización v{info.latestVersion}
          </span>
          <span className="px-1.5 py-0.5 rounded-md text-[10px] font-semibold bg-emerald-500/20 text-emerald-300">
            Disponible
          </span>
        </div>
        <p className="text-[11px] text-muted-foreground truncate mt-0.5">
          {firstChange || 'Toca para ver qué se implementó y actualizar'}
        </p>
      </button>
      <button
        type="button"
        onClick={onOpenDetails}
        className="px-3 h-8 rounded-xl bg-primary text-primary-foreground text-xs font-semibold flex-shrink-0 active:brightness-90"
      >
        Ver
      </button>
      <button
        type="button"
        onClick={onDismiss}
        aria-label="Ocultar aviso de actualización"
        className="p-1.5 rounded-lg text-muted-foreground active:bg-muted flex-shrink-0"
      >
        <XIcon className="w-4 h-4" />
      </button>
    </div>
  );
}

interface UpdateModalProps {
  isOpen: boolean;
  info: AppUpdateInfo | null;
  onClose: () => void;
  onNotify?: (message: string, type: 'success' | 'error') => void;
}

export default function UpdateModal({ isOpen, info, onClose, onNotify }: UpdateModalProps) {
  const [downloading, setDownloading] = useState(false);
  const [progress, setProgress] = useState(0);
  const [errorMsg, setErrorMsg] = useState<string | null>(null);

  if (!isOpen || !info) return null;

  const handleInstall = async () => {
    if (downloading) return;
    if (!info.apkDownloadUrl) {
      window.open(sanitizeGitHubReleasePageUrl(info.htmlUrl), '_blank', 'noopener,noreferrer');
      onClose();
      return;
    }

    setDownloading(true);
    setProgress(0);
    setErrorMsg(null);

    const res = await downloadAndInstallApk(info.apkDownloadUrl, info.expectedSha256, (pct) => {
      setProgress(pct);
    });

    setDownloading(false);
    if (res.success) {
      onNotify?.(res.message, 'success');
      onClose();
    } else {
      setErrorMsg(res.message);
      onNotify?.(res.message, 'error');
    }
  };

  return (
    <div
      className="fixed inset-0 z-50 flex items-end sm:items-center justify-center bg-black/65 backdrop-blur-sm p-0 sm:p-4"
      onClick={downloading ? undefined : onClose}
      role="dialog"
      aria-modal="true"
      aria-labelledby="update-modal-title"
    >
      <div
        className="bg-card border-t sm:border border-border rounded-t-3xl sm:rounded-2xl shadow-2xl max-w-md w-full max-h-[85vh] flex flex-col overflow-hidden"
        onClick={(e) => e.stopPropagation()}
      >
        {/* Header */}
        <div className="px-5 pt-5 pb-4 border-b border-border bg-gradient-to-b from-emerald-500/10 to-transparent">
          <div className="flex items-start justify-between gap-2">
            <div className="space-y-1.5 min-w-0">
              <div className="flex items-center gap-2 flex-wrap">
                <span className="px-2.5 py-0.5 rounded-full text-[10px] font-bold uppercase tracking-wider bg-emerald-500/20 text-emerald-300 border border-emerald-500/40">
                  ● Nueva actualización
                </span>
                <span className="px-2 py-0.5 rounded-full text-[11px] font-mono font-semibold bg-primary/15 text-primary border border-primary/30">
                  v{info.currentVersion} → v{info.latestVersion}
                </span>
              </div>
              <h2 id="update-modal-title" className="text-lg font-bold text-foreground truncate">
                {info.title}
              </h2>
            </div>
            {!downloading && (
              <button
                type="button"
                onClick={onClose}
                aria-label="Cerrar actualización"
                className="p-2 rounded-xl text-muted-foreground hover:text-foreground hover:bg-muted transition-colors"
              >
                <XIcon className="w-5 h-5" />
              </button>
            )}
          </div>
        </div>

        {/* Changelog body */}
        <div className="flex-1 overflow-y-auto px-5 py-4 space-y-3">
          <p className="text-[11px] font-bold uppercase tracking-wider text-muted-foreground">
            Novedades para Android (.apk)
          </p>
          <div className="p-3.5 rounded-2xl bg-background/60 border border-border space-y-2">
            {info.changelog.map((item, idx) =>
              item.kind === 'heading' ? (
                <p
                  key={`${item.text}-${idx}`}
                  className="text-xs font-bold text-primary pt-1 first:pt-0"
                >
                  {item.text}
                </p>
              ) : (
                <div key={`${item.text}-${idx}`} className="flex items-start gap-2 text-xs text-foreground/90 leading-relaxed">
                  <span className="text-emerald-400 font-bold mt-0.5">•</span>
                  <span>{item.text}</span>
                </div>
              )
            )}
          </div>

          {downloading && (
            <div className="p-3.5 rounded-xl bg-background/70 border border-primary/40 space-y-2">
              <div className="flex items-center justify-between text-xs">
                <span className="text-foreground font-medium">
                  {progress < 100 ? 'Descargando APK oficial...' : 'Abriendo instalador de Android...'}
                </span>
                <span className="font-mono text-primary font-semibold">{progress}%</span>
              </div>
              <div className="w-full h-2 rounded-full bg-muted overflow-hidden">
                <div
                  className="h-full bg-gradient-to-r from-primary to-emerald-400 transition-all duration-150"
                  style={{ width: `${progress}%` }}
                />
              </div>
            </div>
          )}

          {errorMsg && (
            <div className="p-3 rounded-xl bg-destructive/10 border border-destructive/30 text-xs text-destructive">
              {errorMsg}
            </div>
          )}
        </div>

        {/* Footer CTA */}
        <div className="p-4 border-t border-border bg-background/30 flex gap-2.5">
          <button
            type="button"
            disabled={downloading}
            onClick={onClose}
            className="px-4 h-11 rounded-xl text-xs font-semibold text-foreground bg-muted/70 border border-border disabled:opacity-40"
          >
            Más tarde
          </button>
          <button
            type="button"
            disabled={downloading}
            onClick={() => void handleInstall()}
            className="flex-1 h-11 rounded-xl text-xs font-bold bg-primary text-primary-foreground active:brightness-90 disabled:opacity-50"
          >
            {downloading ? `Descargando (${progress}%)...` : `Descargar e instalar v${info.latestVersion}`}
          </button>
        </div>
      </div>
    </div>
  );
}
