import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import type { DeviceProfile } from '../hooks/useSettings';
import {
  BRIDGE_MAX_BYTES,
  MAX_FILE_TRANSFER_BYTES,
  bridgeFileBetweenPcs,
  downloadFileFromPcToDevice,
  listPcFiles,
  openPcFolder,
  uploadFileToPc,
  type FileEntryItem,
  type FileRootKey,
} from '../services/api';
import { CheckCircleIcon, RefreshCwIcon, SearchIcon, XIcon } from './ui/Icons';

interface FileTransferModalProps {
  isOpen: boolean;
  onClose: () => void;
  ip: string;
  port: number;
  token: string;
  pcName?: string;
  profiles?: DeviceProfile[];
  activeProfileId?: string;
  profileStatuses?: Record<string, 'online' | 'offline' | 'checking'>;
  onSyncProfiles?: () => void;
  onNotify?: (message: string, type: 'success' | 'error') => void;
}

const UPLOAD_DESTINATIONS: Array<{ key: FileRootKey; label: string }> = [
  { key: 'received', label: 'Descargas / PC Remote' },
  { key: 'desktop', label: 'Escritorio' },
  { key: 'documents', label: 'Documentos' },
  { key: 'pictures', label: 'Imágenes' },
];

const BROWSE_ROOTS: Array<{ key: FileRootKey; label: string }> = [
  { key: 'downloads', label: 'Descargas' },
  { key: 'desktop', label: 'Escritorio' },
  { key: 'documents', label: 'Documentos' },
  { key: 'pictures', label: 'Imágenes' },
  { key: 'received', label: 'Recibidos' },
];

function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
  return `${(bytes / (1024 * 1024 * 1024)).toFixed(2)} GB`;
}

export default function FileTransferModal({
  isOpen,
  onClose,
  ip,
  port,
  token,
  pcName,
  profiles = [],
  activeProfileId,
  profileStatuses = {},
  onSyncProfiles,
  onNotify,
}: FileTransferModalProps) {
  const [tab, setTab] = useState<'send' | 'browse' | 'bridge'>('send');

  // Upload state (Phone -> PC)
  const [uploadRoot, setUploadRoot] = useState<FileRootKey>('received');
  const [uploading, setUploading] = useState(false);
  const [uploadProgress, setUploadProgress] = useState(0);
  const [uploadLabel, setUploadLabel] = useState('');
  const [recentUploads, setRecentUploads] = useState<Array<{ name: string; size: number; root: FileRootKey }>>([]);
  const fileInputRef = useRef<HTMLInputElement | null>(null);

  // Browse/Download state (PC -> Phone)
  const [browseRoot, setBrowseRoot] = useState<FileRootKey>('downloads');
  const [currentPath, setCurrentPath] = useState('');
  const [entries, setEntries] = useState<FileEntryItem[]>([]);
  const [loadingList, setLoadingList] = useState(false);
  const [browseError, setBrowseError] = useState<string | null>(null);
  const [search, setSearch] = useState('');
  const [downloadingName, setDownloadingName] = useState<string | null>(null);
  const [downloadProgress, setDownloadProgress] = useState(0);

  // PC <-> PC Bridge state (Phone as Bridge, max 1 GB)
  const [sourceProfileId, setSourceProfileId] = useState<string>('');
  const [targetProfileId, setTargetProfileId] = useState<string>('');
  const [bridgeSourceRoot, setBridgeSourceRoot] = useState<FileRootKey>('downloads');
  const [bridgeTargetRoot, setBridgeTargetRoot] = useState<FileRootKey>('received');
  const [bridgePath, setBridgePath] = useState('');
  const [bridgeEntries, setBridgeEntries] = useState<FileEntryItem[]>([]);
  const [loadingBridgeList, setLoadingBridgeList] = useState(false);
  const [bridgeError, setBridgeError] = useState<string | null>(null);
  const [bridgeSearch, setBridgeSearch] = useState('');
  const [bridging, setBridging] = useState(false);
  const [bridgeProgress, setBridgeProgress] = useState(0);
  const [bridgeStatusLabel, setBridgeStatusLabel] = useState('');

  const configuredProfiles = useMemo(
    () => profiles.filter((p) => Boolean(p.ip && p.token)),
    [profiles]
  );

  // Ensure valid default source & target profiles when opening bridge mode
  useEffect(() => {
    if (!isOpen || configuredProfiles.length < 2) return;
    setSourceProfileId((prev) => {
      if (prev && configuredProfiles.some((p) => p.id === prev)) return prev;
      return activeProfileId && configuredProfiles.some((p) => p.id === activeProfileId)
        ? activeProfileId
        : configuredProfiles[0].id;
    });
  }, [isOpen, configuredProfiles, activeProfileId]);

  useEffect(() => {
    if (!isOpen || configuredProfiles.length < 2) return;
    setTargetProfileId((prev) => {
      if (prev && prev !== sourceProfileId && configuredProfiles.some((p) => p.id === prev)) {
        return prev;
      }
      const otherOnline = configuredProfiles.find(
        (p) => p.id !== sourceProfileId && profileStatuses[p.id] === 'online'
      );
      const otherAny = configuredProfiles.find((p) => p.id !== sourceProfileId);
      return otherOnline?.id || otherAny?.id || '';
    });
  }, [isOpen, configuredProfiles, sourceProfileId, profileStatuses]);

  const sourceProfile = useMemo(
    () => configuredProfiles.find((p) => p.id === sourceProfileId) || null,
    [configuredProfiles, sourceProfileId]
  );

  const targetProfile = useMemo(
    () => configuredProfiles.find((p) => p.id === targetProfileId) || null,
    [configuredProfiles, targetProfileId]
  );

  const loadDirectory = useCallback(
    async (root: FileRootKey, subPath: string) => {
      if (!ip || !token) return;
      setLoadingList(true);
      setBrowseError(null);
      const res = await listPcFiles(ip, port, token, root, subPath);
      if (res.success) {
        setEntries(res.entries);
        setCurrentPath(res.currentPath);
      } else {
        setEntries([]);
        setBrowseError(res.message || 'No se pudo listar la carpeta del PC.');
      }
      setLoadingList(false);
    },
    [ip, port, token]
  );

  const loadBridgeDirectory = useCallback(
    async (profile: DeviceProfile | null, root: FileRootKey, subPath: string) => {
      if (!profile) return;
      setLoadingBridgeList(true);
      setBridgeError(null);
      const res = await listPcFiles(profile.ip, profile.port, profile.token, root, subPath);
      if (res.success) {
        setBridgeEntries(res.entries);
        setBridgePath(res.currentPath);
      } else {
        setBridgeEntries([]);
        setBridgeError(res.message || `No se pudo leer la carpeta de ${profile.name}.`);
      }
      setLoadingBridgeList(false);
    },
    []
  );

  useEffect(() => {
    if (!isOpen) return;
    setSearch('');
    setBrowseError(null);
    if (tab === 'browse') {
      void loadDirectory(browseRoot, currentPath);
    } else if (tab === 'bridge') {
      onSyncProfiles?.();
    }
  }, [isOpen, tab, browseRoot, currentPath, loadDirectory, onSyncProfiles]);

  useEffect(() => {
    if (!isOpen || tab !== 'bridge' || !sourceProfile) return;
    void loadBridgeDirectory(sourceProfile, bridgeSourceRoot, bridgePath);
  }, [isOpen, tab, sourceProfile, bridgeSourceRoot, bridgePath, loadBridgeDirectory]);

  const filteredEntries = useMemo(() => {
    const q = search.trim().toLowerCase();
    if (!q) return entries;
    return entries.filter((e) => e.name.toLowerCase().includes(q));
  }, [entries, search]);

  const filteredBridgeEntries = useMemo(() => {
    const q = bridgeSearch.trim().toLowerCase();
    if (!q) return bridgeEntries;
    return bridgeEntries.filter((e) => e.name.toLowerCase().includes(q));
  }, [bridgeEntries, bridgeSearch]);

  if (!isOpen) return null;

  const handleFilesChosen = async (fileList: FileList | null) => {
    if (!fileList || fileList.length === 0 || uploading) return;
    const files = Array.from(fileList);
    setUploading(true);
    let okCount = 0;

    for (let i = 0; i < files.length; i++) {
      const f = files[i];
      if (f.size > MAX_FILE_TRANSFER_BYTES) {
        onNotify?.(`"${f.name}" supera el límite máximo permitido de 1 GB.`, 'error');
        continue;
      }
      setUploadProgress(0);
      setUploadLabel(`Enviando ${i + 1}/${files.length}: ${f.name}`);

      const res = await uploadFileToPc(ip, port, token, f, uploadRoot, '', (pct) => {
        setUploadProgress(pct);
      });

      if (res.success) {
        okCount += 1;
        setRecentUploads((prev) => [
          { name: res.fileName || f.name, size: res.size ?? f.size, root: uploadRoot },
          ...prev.slice(0, 9),
        ]);
      } else {
        onNotify?.(res.message || `Error al enviar ${f.name}`, 'error');
      }
    }

    setUploading(false);
    setUploadProgress(0);
    setUploadLabel('');
    if (fileInputRef.current) fileInputRef.current.value = '';

    if (okCount > 0) {
      onNotify?.(
        okCount === 1
          ? 'Archivo enviado al PC correctamente'
          : `${okCount} archivos enviados al PC`,
        'success'
      );
    }
  };

  const handleOpenFolderOnPc = async (root: FileRootKey, path = '') => {
    const res = await openPcFolder(ip, port, token, root, path);
    onNotify?.(res.message, res.success ? 'success' : 'error');
  };

  const handleDownloadFile = async (entry: FileEntryItem) => {
    if (downloadingName) return;
    setDownloadingName(entry.name);
    setDownloadProgress(0);

    const res = await downloadFileFromPcToDevice(
      ip,
      port,
      token,
      browseRoot,
      entry.relativePath,
      entry.name,
      (pct) => setDownloadProgress(pct)
    );

    setDownloadingName(null);
    setDownloadProgress(0);
    onNotify?.(res.message, res.success ? 'success' : 'error');
  };

  const handleBridgeTransfer = async (entry: FileEntryItem) => {
    if (bridging || !sourceProfile || !targetProfile) return;
    if (sourceProfile.id === targetProfile.id) {
      onNotify?.('Selecciona dos PCs distintos para transferir.', 'error');
      return;
    }
    if (entry.size > BRIDGE_MAX_BYTES) {
      onNotify?.('El modo puente entre PCs admite archivos de hasta 1 GB.', 'error');
      return;
    }

    setBridging(true);
    setBridgeProgress(0);
    setBridgeStatusLabel(`Transfiriendo ${entry.name}: ${sourceProfile.name} → ${targetProfile.name}`);

    const res = await bridgeFileBetweenPcs({
      sourceIp: sourceProfile.ip,
      sourcePort: sourceProfile.port,
      sourceToken: sourceProfile.token,
      sourceRoot: bridgeSourceRoot,
      sourcePath: entry.relativePath,
      targetIp: targetProfile.ip,
      targetPort: targetProfile.port,
      targetToken: targetProfile.token,
      targetRoot: bridgeTargetRoot,
      fileName: entry.name,
      fileSize: entry.size,
      onProgress: (pct) => setBridgeProgress(pct),
    });

    setBridging(false);
    setBridgeProgress(0);
    setBridgeStatusLabel('');

    if (res.success) {
      onNotify?.(`Enviado a ${targetProfile.name}: ${res.fileName || entry.name}`, 'success');
    } else {
      onNotify?.(res.message || `Error al enviar a ${targetProfile.name}`, 'error');
    }
  };

  const handleSwapBridgePcs = () => {
    if (!sourceProfileId || !targetProfileId || bridging) return;
    const oldSource = sourceProfileId;
    setSourceProfileId(targetProfileId);
    setTargetProfileId(oldSource);
    setBridgePath('');
    setBridgeSearch('');
  };

  const goParentDirectory = () => {
    if (!currentPath) return;
    const parts = currentPath.split('/').filter(Boolean);
    parts.pop();
    setCurrentPath(parts.join('/'));
  };

  const goBridgeParentDirectory = () => {
    if (!bridgePath) return;
    const parts = bridgePath.split('/').filter(Boolean);
    parts.pop();
    setBridgePath(parts.join('/'));
  };

  const statusDot = (id: string) => {
    const st = profileStatuses[id];
    if (st === 'online') return '🟢';
    if (st === 'checking') return '🟡';
    return '⚪';
  };

  return (
    <div
      className="fixed inset-0 z-50 flex items-end sm:items-center justify-center bg-black/65 backdrop-blur-sm"
      onClick={onClose}
      role="dialog"
      aria-modal="true"
      aria-labelledby="files-modal-title"
    >
      <div
        className="bg-card border-t sm:border border-border rounded-t-3xl sm:rounded-2xl shadow-2xl max-w-md w-full h-[88vh] flex flex-col overflow-hidden"
        onClick={(e) => e.stopPropagation()}
      >
        {/* Header */}
        <div className="px-5 pt-4 pb-3 border-b border-border flex items-center justify-between gap-2">
          <div className="min-w-0">
            <h2 id="files-modal-title" className="text-base font-bold text-foreground truncate">
              Archivos PC ↔ Teléfono
            </h2>
            <p className="text-xs text-muted-foreground truncate">
              {tab === 'bridge'
                ? 'Puente móvil entre PCs sincronizados (máx. 1 GB)'
                : `${pcName ? `${pcName} · ` : ''}Transferencia directa en red Wi-Fi local (hasta 1 GB)`}
            </p>
          </div>
          <button
            type="button"
            onClick={onClose}
            aria-label="Cerrar transferencia de archivos"
            className="p-2 rounded-xl text-muted-foreground hover:text-foreground hover:bg-muted transition-colors"
          >
            <XIcon className="w-5 h-5" />
          </button>
        </div>

        {/* Mode Tabs */}
        <div className="px-4 pt-3 pb-2 border-b border-border bg-background/30">
          <div className="grid grid-cols-3 gap-1 p-1 rounded-xl bg-background/70 border border-border">
            <button
              type="button"
              onClick={() => setTab('send')}
              className={`py-2 px-1 rounded-lg text-[11px] font-semibold transition-colors truncate ${
                tab === 'send'
                  ? 'bg-primary text-primary-foreground'
                  : 'text-muted-foreground'
              }`}
            >
              ↑ Enviar al PC
            </button>
            <button
              type="button"
              onClick={() => setTab('browse')}
              className={`py-2 px-1 rounded-lg text-[11px] font-semibold transition-colors truncate ${
                tab === 'browse'
                  ? 'bg-primary text-primary-foreground'
                  : 'text-muted-foreground'
              }`}
            >
              ↓ Descargar del PC
            </button>
            <button
              type="button"
              onClick={() => setTab('bridge')}
              className={`py-2 px-1 rounded-lg text-[11px] font-semibold transition-colors truncate ${
                tab === 'bridge'
                  ? 'bg-primary text-primary-foreground'
                  : 'text-muted-foreground'
              }`}
            >
              ⇄ PC a PC
            </button>
          </div>
        </div>

        {tab === 'send' ? (
          <div className="flex-1 overflow-y-auto p-4 space-y-4">
            {/* Destination selector */}
            <div>
              <span className="block text-[11px] font-medium text-muted-foreground mb-1.5">
                Guardar en carpeta del PC
              </span>
              <div className="flex flex-wrap gap-1.5">
                {UPLOAD_DESTINATIONS.map((dest) => (
                  <button
                    key={dest.key}
                    type="button"
                    disabled={uploading}
                    onClick={() => setUploadRoot(dest.key)}
                    className={`px-3 py-1.5 rounded-lg text-xs font-medium border transition-colors ${
                      uploadRoot === dest.key
                        ? 'bg-primary/15 border-primary text-primary'
                        : 'bg-background/50 border-border text-muted-foreground'
                    }`}
                  >
                    {dest.label}
                  </button>
                ))}
              </div>
            </div>

            {/* File picker card */}
            <input
              ref={fileInputRef}
              type="file"
              multiple
              aria-label="Seleccionar archivos para enviar al PC"
              className="hidden"
              onChange={(e) => void handleFilesChosen(e.target.files)}
            />

            <button
              type="button"
              disabled={uploading}
              onClick={() => fileInputRef.current?.click()}
              className="w-full p-6 rounded-2xl border-2 border-dashed border-primary/45 bg-primary/5 active:bg-primary/10 transition-colors text-center space-y-2 disabled:opacity-50"
            >
              <div className="w-12 h-12 mx-auto rounded-2xl bg-primary/15 text-primary flex items-center justify-center text-xl font-bold">
                ↑
              </div>
              <p className="text-sm font-semibold text-foreground">
                {uploading ? 'Enviando archivos...' : 'Toca para elegir archivos del teléfono'}
              </p>
              <p className="text-xs text-muted-foreground">
                Fotos, videos, PDFs, documentos o ZIPs (hasta 1 GB c/u)
              </p>
            </button>

            {uploading && (
              <div className="p-3.5 rounded-xl bg-background/60 border border-border space-y-2">
                <div className="flex items-center justify-between text-xs">
                  <span className="text-foreground font-medium truncate pr-2">{uploadLabel}</span>
                  <span className="font-mono text-primary font-semibold">{uploadProgress}%</span>
                </div>
                <div className="w-full h-2 rounded-full bg-muted overflow-hidden">
                  <div
                    className="h-full bg-primary transition-all duration-150"
                    style={{ width: `${uploadProgress}%` }}
                  />
                </div>
              </div>
            )}

            {recentUploads.length > 0 && (
              <div className="space-y-2">
                <div className="flex items-center justify-between">
                  <span className="text-xs font-semibold text-muted-foreground">
                    Enviados en esta sesión
                  </span>
                  <button
                    type="button"
                    onClick={() => void handleOpenFolderOnPc(uploadRoot)}
                    className="text-xs font-semibold text-primary"
                  >
                    Abrir carpeta en PC
                  </button>
                </div>
                <ul className="rounded-xl border border-border bg-background/40 divide-y divide-border overflow-hidden">
                  {recentUploads.map((item, idx) => (
                    <li key={`${item.name}-${idx}`} className="px-3 py-2.5 flex items-center gap-2.5">
                      <CheckCircleIcon className="w-4 h-4 text-emerald-400 flex-shrink-0" />
                      <div className="flex-1 min-w-0">
                        <p className="text-xs font-medium text-foreground truncate">{item.name}</p>
                        <p className="text-[11px] text-muted-foreground">{formatBytes(item.size)}</p>
                      </div>
                    </li>
                  ))}
                </ul>
              </div>
            )}

            <button
              type="button"
              onClick={() => void handleOpenFolderOnPc(uploadRoot)}
              className="w-full h-10 rounded-xl border border-border bg-muted/50 text-xs font-semibold text-foreground active:bg-muted"
            >
              Abrir carpeta destino en el PC
            </button>
          </div>
        ) : tab === 'browse' ? (
          <div className="flex-1 flex flex-col overflow-hidden">
            {/* Folder root chips + search */}
            <div className="px-4 py-3 space-y-2.5 border-b border-border bg-background/25">
              <div className="flex gap-1.5 overflow-x-auto no-scrollbar pb-0.5">
                {BROWSE_ROOTS.map((r) => (
                  <button
                    key={r.key}
                    type="button"
                    onClick={() => {
                      setBrowseRoot(r.key);
                      setCurrentPath('');
                    }}
                    className={`px-3 py-1.5 rounded-lg text-xs font-medium whitespace-nowrap transition-colors ${
                      browseRoot === r.key
                        ? 'bg-primary text-primary-foreground'
                        : 'bg-muted/60 text-muted-foreground'
                    }`}
                  >
                    {r.label}
                  </button>
                ))}
              </div>

              <div className="flex items-center gap-2">
                <div className="relative flex-1 min-w-0">
                  <SearchIcon className="w-4 h-4 text-muted-foreground absolute left-3 top-1/2 -translate-y-1/2" />
                  <input
                    type="text"
                    value={search}
                    onChange={(e) => setSearch(e.target.value)}
                    placeholder="Filtrar archivo o carpeta..."
                    autoComplete="off"
                    spellCheck={false}
                    className="w-full pl-9 pr-3 h-9 rounded-xl border border-border bg-background/70 text-xs text-foreground placeholder:text-muted-foreground/60"
                  />
                </div>
                <button
                  type="button"
                  disabled={loadingList}
                  onClick={() => void loadDirectory(browseRoot, currentPath)}
                  aria-label="Actualizar archivos"
                  className="w-9 h-9 rounded-xl border border-border bg-muted/50 flex items-center justify-center text-muted-foreground active:bg-muted"
                >
                  <RefreshCwIcon className={`w-4 h-4 ${loadingList ? 'animate-spin' : ''}`} />
                </button>
              </div>

              {currentPath && (
                <div className="flex items-center justify-between gap-2 text-xs">
                  <button
                    type="button"
                    onClick={goParentDirectory}
                    className="px-2.5 py-1 rounded-lg bg-muted text-foreground font-semibold"
                  >
                    ← Subir
                  </button>
                  <span className="font-mono text-[11px] text-muted-foreground truncate">
                    /{currentPath}
                  </span>
                </div>
              )}

              {downloadingName && (
                <div className="p-2.5 rounded-xl bg-background/80 border border-primary/40 space-y-1.5">
                  <div className="flex items-center justify-between text-[11px]">
                    <span className="text-foreground font-medium truncate pr-2">
                      Descargando: {downloadingName}
                    </span>
                    <span className="font-mono text-primary font-semibold">
                      {downloadProgress}%
                    </span>
                  </div>
                  <div className="w-full h-1.5 rounded-full bg-muted overflow-hidden">
                    <div
                      className="h-full bg-primary transition-all duration-150"
                      style={{ width: `${downloadProgress}%` }}
                    />
                  </div>
                </div>
              )}
            </div>

            {/* File list */}
            <div className="flex-1 overflow-y-auto p-3 space-y-1.5">
              {loadingList ? (
                <div className="py-14 text-center text-xs text-muted-foreground">
                  Leyendo archivos del PC...
                </div>
              ) : browseError ? (
                <div className="p-4 rounded-xl bg-destructive/10 border border-destructive/30 text-xs text-destructive text-center">
                  {browseError}
                </div>
              ) : filteredEntries.length === 0 ? (
                <div className="py-14 text-center text-xs text-muted-foreground">
                  No hay archivos en esta carpeta.
                </div>
              ) : (
                filteredEntries.map((entry) =>
                  entry.isDirectory ? (
                    <button
                      key={entry.relativePath}
                      type="button"
                      onClick={() => setCurrentPath(entry.relativePath)}
                      className="w-full flex items-center gap-3 px-3 py-2.5 rounded-xl border border-border bg-background/40 active:bg-muted text-left"
                    >
                      <span className="w-9 h-9 rounded-lg bg-primary/15 text-primary flex items-center justify-center text-sm font-bold flex-shrink-0">
                        📁
                      </span>
                      <div className="flex-1 min-w-0">
                        <p className="text-sm font-medium text-foreground truncate">{entry.name}</p>
                        <p className="text-[11px] text-muted-foreground">Carpeta</p>
                      </div>
                      <span className="text-xs text-muted-foreground">›</span>
                    </button>
                  ) : (
                    <div
                      key={entry.relativePath}
                      className="w-full flex items-center gap-3 px-3 py-2.5 rounded-xl border border-border bg-background/40"
                    >
                      <span className="w-9 h-9 rounded-lg bg-muted text-foreground flex items-center justify-center text-xs font-bold flex-shrink-0">
                        📄
                      </span>
                      <div className="flex-1 min-w-0">
                        <p className="text-sm font-medium text-foreground truncate">{entry.name}</p>
                        <p className="text-[11px] text-muted-foreground">{formatBytes(entry.size)}</p>
                      </div>
                      <button
                        type="button"
                        disabled={Boolean(downloadingName)}
                        onClick={() => void handleDownloadFile(entry)}
                        className="px-3 h-8 rounded-lg text-xs font-semibold bg-primary text-primary-foreground active:brightness-90 disabled:opacity-40 flex-shrink-0"
                      >
                        {downloadingName === entry.name ? `${downloadProgress}%` : 'Bajar'}
                      </button>
                    </div>
                  )
                )
              )}
            </div>
          </div>
        ) : (
          <div className="flex-1 flex flex-col overflow-hidden">
            {configuredProfiles.length < 2 ? (
              <div className="flex-1 flex flex-col items-center justify-center p-6 text-center space-y-2.5">
                <div className="w-12 h-12 rounded-2xl bg-primary/15 text-primary flex items-center justify-center text-xl font-bold">
                  ⇄
                </div>
                <p className="text-sm font-semibold text-foreground">
                  Necesitas al menos 2 PCs vinculados
                </p>
                <p className="text-xs text-muted-foreground max-w-xs">
                  Agrega un segundo PC desde el botón <strong>+ Nuevo</strong> en la barra superior
                  para pasar archivos de un PC a otro usando tu teléfono como puente (máx. 1 GB).
                </p>
              </div>
            ) : (
              <>
                {/* Source -> Target selector card */}
                <div className="px-4 py-3 space-y-2.5 border-b border-border bg-background/25">
                  <div className="grid grid-cols-[1fr_auto_1fr] items-end gap-2">
                    <label className="min-w-0">
                      <span className="block text-[10px] font-semibold text-muted-foreground uppercase mb-1">
                        Desde (Origen)
                      </span>
                      <select
                        aria-label="PC Origen"
                        disabled={bridging}
                        value={sourceProfileId}
                        onChange={(e) => {
                          setSourceProfileId(e.target.value);
                          setBridgePath('');
                        }}
                        className="w-full h-9 px-2 rounded-xl border border-border bg-background text-xs font-medium text-foreground truncate"
                      >
                        {configuredProfiles.map((p) => (
                          <option key={p.id} value={p.id}>
                            {statusDot(p.id)} {p.name}
                          </option>
                        ))}
                      </select>
                    </label>

                    <button
                      type="button"
                      disabled={bridging}
                      onClick={handleSwapBridgePcs}
                      aria-label="Intercambiar PC origen y destino"
                      title="Intercambiar PC origen y destino"
                      className="w-9 h-9 rounded-xl border border-border bg-muted/60 text-foreground flex items-center justify-center text-sm font-bold active:bg-muted disabled:opacity-40"
                    >
                      ⇄
                    </button>

                    <label className="min-w-0">
                      <span className="block text-[10px] font-semibold text-muted-foreground uppercase mb-1">
                        Hacia (Destino)
                      </span>
                      <select
                        aria-label="PC Destino"
                        disabled={bridging}
                        value={targetProfileId}
                        onChange={(e) => setTargetProfileId(e.target.value)}
                        className="w-full h-9 px-2 rounded-xl border border-border bg-background text-xs font-medium text-foreground truncate"
                      >
                        {configuredProfiles.map((p) => (
                          <option key={p.id} value={p.id} disabled={p.id === sourceProfileId}>
                            {statusDot(p.id)} {p.name}
                          </option>
                        ))}
                      </select>
                    </label>
                  </div>

                  {/* Target destination folder */}
                  <div className="flex items-center gap-1.5 overflow-x-auto no-scrollbar">
                    <span className="text-[10px] font-medium text-muted-foreground whitespace-nowrap">
                      Guardar en:
                    </span>
                    {UPLOAD_DESTINATIONS.map((dest) => (
                      <button
                        key={dest.key}
                        type="button"
                        disabled={bridging}
                        onClick={() => setBridgeTargetRoot(dest.key)}
                        className={`px-2 py-1 rounded-md text-[11px] font-medium whitespace-nowrap border transition-colors ${
                          bridgeTargetRoot === dest.key
                            ? 'bg-primary/15 border-primary text-primary'
                            : 'bg-background/50 border-border text-muted-foreground'
                        }`}
                      >
                        {dest.label}
                      </button>
                    ))}
                  </div>

                  {bridging && (
                    <div className="p-2.5 rounded-xl bg-background/80 border border-primary/40 space-y-1.5">
                      <div className="flex items-center justify-between text-[11px]">
                        <span className="text-foreground font-medium truncate pr-2">
                          {bridgeStatusLabel}
                        </span>
                        <span className="font-mono text-primary font-semibold">
                          {bridgeProgress}%
                        </span>
                      </div>
                      <div className="w-full h-1.5 rounded-full bg-muted overflow-hidden">
                        <div
                          className="h-full bg-primary transition-all duration-150"
                          style={{ width: `${bridgeProgress}%` }}
                        />
                      </div>
                    </div>
                  )}

                  {/* Source folder chips + search */}
                  <div className="flex gap-1.5 overflow-x-auto no-scrollbar pt-0.5">
                    {BROWSE_ROOTS.map((r) => (
                      <button
                        key={r.key}
                        type="button"
                        disabled={bridging}
                        onClick={() => {
                          setBridgeSourceRoot(r.key);
                          setBridgePath('');
                        }}
                        className={`px-2.5 py-1 rounded-lg text-[11px] font-medium whitespace-nowrap transition-colors ${
                          bridgeSourceRoot === r.key
                            ? 'bg-primary text-primary-foreground'
                            : 'bg-muted/60 text-muted-foreground'
                        }`}
                      >
                        {r.label}
                      </button>
                    ))}
                  </div>

                  <div className="flex items-center gap-2">
                    <div className="relative flex-1 min-w-0">
                      <SearchIcon className="w-4 h-4 text-muted-foreground absolute left-3 top-1/2 -translate-y-1/2" />
                      <input
                        type="text"
                        value={bridgeSearch}
                        onChange={(e) => setBridgeSearch(e.target.value)}
                        placeholder={`Buscar en ${sourceProfile?.name || 'PC origen'}...`}
                        autoComplete="off"
                        spellCheck={false}
                        className="w-full pl-9 pr-3 h-8 rounded-xl border border-border bg-background/70 text-xs text-foreground placeholder:text-muted-foreground/60"
                      />
                    </div>
                    <button
                      type="button"
                      disabled={loadingBridgeList || bridging}
                      onClick={() => {
                        onSyncProfiles?.();
                        void loadBridgeDirectory(sourceProfile, bridgeSourceRoot, bridgePath);
                      }}
                      aria-label="Actualizar archivos del PC origen"
                      className="w-8 h-8 rounded-xl border border-border bg-muted/50 flex items-center justify-center text-muted-foreground active:bg-muted"
                    >
                      <RefreshCwIcon
                        className={`w-3.5 h-3.5 ${loadingBridgeList ? 'animate-spin' : ''}`}
                      />
                    </button>
                  </div>

                  {bridgePath && (
                    <div className="flex items-center justify-between gap-2 text-xs">
                      <button
                        type="button"
                        onClick={goBridgeParentDirectory}
                        className="px-2.5 py-1 rounded-lg bg-muted text-foreground font-semibold"
                      >
                        ← Subir
                      </button>
                      <span className="font-mono text-[11px] text-muted-foreground truncate">
                        /{bridgePath}
                      </span>
                    </div>
                  )}
                </div>

                {/* Source file list */}
                <div className="flex-1 overflow-y-auto p-3 space-y-1.5">
                  {loadingBridgeList ? (
                    <div className="py-12 text-center text-xs text-muted-foreground">
                      Leyendo archivos de {sourceProfile?.name || 'PC origen'}...
                    </div>
                  ) : bridgeError ? (
                    <div className="p-4 rounded-xl bg-destructive/10 border border-destructive/30 text-xs text-destructive text-center">
                      {bridgeError}
                    </div>
                  ) : filteredBridgeEntries.length === 0 ? (
                    <div className="py-12 text-center text-xs text-muted-foreground">
                      No hay archivos en esta carpeta.
                    </div>
                  ) : (
                    filteredBridgeEntries.map((entry) => {
                      const tooLarge = !entry.isDirectory && entry.size > BRIDGE_MAX_BYTES;
                      return entry.isDirectory ? (
                        <button
                          key={entry.relativePath}
                          type="button"
                          disabled={bridging}
                          onClick={() => setBridgePath(entry.relativePath)}
                          className="w-full flex items-center gap-3 px-3 py-2.5 rounded-xl border border-border bg-background/40 active:bg-muted text-left"
                        >
                          <span className="w-9 h-9 rounded-lg bg-primary/15 text-primary flex items-center justify-center text-sm font-bold flex-shrink-0">
                            📁
                          </span>
                          <div className="flex-1 min-w-0">
                            <p className="text-sm font-medium text-foreground truncate">
                              {entry.name}
                            </p>
                            <p className="text-[11px] text-muted-foreground">Carpeta</p>
                          </div>
                          <span className="text-xs text-muted-foreground">›</span>
                        </button>
                      ) : (
                        <div
                          key={entry.relativePath}
                          className={`w-full flex items-center gap-3 px-3 py-2.5 rounded-xl border border-border bg-background/40 ${
                            tooLarge ? 'opacity-60' : ''
                          }`}
                        >
                          <span className="w-9 h-9 rounded-lg bg-muted text-foreground flex items-center justify-center text-xs font-bold flex-shrink-0">
                            📄
                          </span>
                          <div className="flex-1 min-w-0">
                            <p className="text-sm font-medium text-foreground truncate">
                              {entry.name}
                            </p>
                            <p className="text-[11px] text-muted-foreground">
                              {formatBytes(entry.size)}
                              {tooLarge ? ' · supera 1 GB' : ''}
                            </p>
                          </div>
                          <button
                            type="button"
                            disabled={bridging || tooLarge || !targetProfile}
                            onClick={() => void handleBridgeTransfer(entry)}
                            className={`px-3 h-8 rounded-lg text-xs font-semibold flex-shrink-0 ${
                              tooLarge
                                ? 'bg-muted text-muted-foreground cursor-not-allowed'
                                : 'bg-primary text-primary-foreground active:brightness-90 disabled:opacity-40'
                            }`}
                          >
                            {tooLarge ? '> 1 GB' : 'Pasar →'}
                          </button>
                        </div>
                      );
                    })
                  )}
                </div>
              </>
            )}
          </div>
        )}
      </div>
    </div>
  );
}
