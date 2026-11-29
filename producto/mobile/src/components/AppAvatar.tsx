import { useEffect, useState } from 'react';

interface AppAvatarProps {
  name: string;
  iconUrl?: string | null;
  sizeClass?: string;
  isRunning?: boolean;
}

const fallbackGradients = [
  'from-sky-500/80 to-blue-700/80',
  'from-violet-500/80 to-indigo-700/80',
  'from-emerald-500/80 to-teal-700/80',
  'from-amber-500/80 to-orange-700/80',
  'from-rose-500/80 to-pink-700/80',
  'from-cyan-500/80 to-blue-600/80',
];

function pickGradient(name: string): string {
  let hash = 0;
  for (let i = 0; i < name.length; i++) {
    hash = (hash * 31 + name.charCodeAt(i)) | 0;
  }
  return fallbackGradients[Math.abs(hash) % fallbackGradients.length];
}

export default function AppAvatar({
  name,
  iconUrl,
  sizeClass = 'w-11 h-11',
  isRunning = false,
}: AppAvatarProps) {
  const [failed, setFailed] = useState(false);

  useEffect(() => {
    setFailed(false);
  }, [iconUrl]);

  const initials =
    name
      .trim()
      .split(/\s+/)
      .slice(0, 2)
      .map((w) => w[0]?.toUpperCase() || '')
      .join('') || 'AP';

  return (
    <div className="relative flex-shrink-0">
      {iconUrl && !failed ? (
        <div
          className={`${sizeClass} rounded-xl bg-muted/75 border ${
            isRunning ? 'border-emerald-500/50' : 'border-border'
          } p-1.5 flex items-center justify-center shadow-inner transition-colors`}
        >
          <img
            src={iconUrl}
            alt=""
            onError={() => setFailed(true)}
            className="w-full h-full object-contain drop-shadow-[0_1px_2px_rgba(0,0,0,0.65)]"
            loading="lazy"
            decoding="async"
          />
        </div>
      ) : (
        <div
          className={`${sizeClass} rounded-xl bg-gradient-to-br ${pickGradient(name)} border ${
            isRunning ? 'border-emerald-400/70' : 'border-white/15'
          } flex items-center justify-center text-xs font-bold text-white shadow-inner transition-colors`}
        >
          {initials}
        </div>
      )}

      {isRunning && (
        <span
          title="Aplicación abierta en el PC"
          aria-hidden="true"
          className="absolute -bottom-0.5 -right-0.5 w-3 h-3 rounded-full bg-emerald-500 ring-2 ring-card shadow-sm"
        />
      )}
    </div>
  );
}
