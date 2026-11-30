import { DevicesIcon, PaletteIcon, PlusIcon, RefreshCwIcon } from './ui/Icons';

interface HeaderProps {
  activeProfileName?: string;
  profileCount: number;
  hasUpdate?: boolean;
  checkingUpdate?: boolean;
  onCheckUpdate: () => void;
  onOpenThemes: () => void;
  onOpenProfiles: () => void;
  onAddDevice: () => void;
}

export default function Header({
  activeProfileName,
  profileCount,
  hasUpdate,
  checkingUpdate,
  onCheckUpdate,
  onOpenThemes,
  onOpenProfiles,
  onAddDevice,
}: HeaderProps) {
  return (
    <header className="flex justify-between items-end mb-4 pt-2 gap-3">
      <div className="min-w-0">
        <p className="text-[11px] uppercase tracking-[0.18em] text-primary mb-0.5 truncate">
          {activeProfileName ? `Equipo activo · ${activeProfileName}` : 'Control remoto universal'}
        </p>
        <h1 className="text-2xl sm:text-3xl font-bold text-foreground tracking-tight truncate">
          PC Remote Hub
        </h1>
      </div>

      <div className="flex items-center gap-1.5 flex-shrink-0">
        <button
          type="button"
          onClick={onCheckUpdate}
          disabled={checkingUpdate}
          title={hasUpdate ? 'Actualización disponible' : 'Buscar actualizaciones'}
          className={`relative w-10 h-10 flex items-center justify-center rounded-xl border bg-card active:bg-muted transition-colors disabled:opacity-60 ${
            hasUpdate ? 'border-emerald-500/60 text-emerald-400' : 'border-border text-muted-foreground'
          }`}
          aria-label="Buscar actualizaciones"
        >
          <RefreshCwIcon className={`w-4 h-4 ${hasUpdate ? 'text-emerald-400' : 'text-primary'} ${checkingUpdate ? 'animate-spin' : ''}`} />
          {hasUpdate && (
            <span
              className="absolute top-1.5 right-1.5 w-2 h-2 rounded-full bg-emerald-400 ring-2 ring-card"
              aria-hidden="true"
            />
          )}
        </button>
        <button
          type="button"
          onClick={onOpenThemes}
          className="w-10 h-10 flex items-center justify-center rounded-xl border border-border bg-card text-muted-foreground active:bg-muted transition-colors"
          aria-label="Temas de colores"
        >
          <PaletteIcon className="w-4 h-4 text-primary" />
        </button>
        <button
          type="button"
          onClick={onOpenProfiles}
          className="h-10 px-2.5 flex items-center gap-1.5 rounded-xl border border-border bg-card active:bg-muted transition-colors"
          aria-label="Mis dispositivos"
        >
          <DevicesIcon className="w-4 h-4 text-primary" />
          <span className="text-xs font-semibold text-foreground">{profileCount}</span>
        </button>
        <button
          type="button"
          onClick={onAddDevice}
          className="w-10 h-10 flex items-center justify-center rounded-xl border border-primary/40 bg-primary/15 text-primary active:bg-primary/25 transition-colors"
          aria-label="Agregar nuevo dispositivo"
        >
          <PlusIcon className="w-4 h-4" />
        </button>
      </div>
    </header>
  );
}
