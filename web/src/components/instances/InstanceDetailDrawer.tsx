import { useEffect, useState } from 'react';
import {
  Camera,
  ExternalLink,
  FolderOpen,
  Pause,
  Play,
  RefreshCw,
  RotateCw,
  ScrollText,
  Terminal,
  TerminalSquare,
  X,
} from 'lucide-react';
import { api, ApiError } from '@/api/client';
import { useToast } from '@/contexts/ToastContext';
import { Badge, Button, CopyButton, getInstanceStateTone, Input } from '@/components/ui';
import { cn, formatRelativeTime } from '@/lib/format';
import { InstanceExecPanel } from './InstanceExecPanel';
import { InstanceFilesPanel } from './InstanceFilesPanel';
import { InstanceLogsPanel } from './InstanceLogsPanel';
import { InstanceTerminalPanel } from './InstanceTerminalPanel';
import type { InstanceView, SandboxUsageResponse } from '@/types/api';

type DetailTab = 'exec' | 'files' | 'logs' | 'terminal';

export function InstanceDetailDrawer({
  instance,
  onClose,
  onUpdated,
  onOpenSnapshot,
}: {
  instance: InstanceView | null;
  onClose: () => void;
  onUpdated: (updated: InstanceView) => void;
  onOpenSnapshot: (inst: InstanceView) => void;
}) {
  const toast = useToast();
  const [tab, setTab] = useState<DetailTab>('exec');
  const [stats, setStats] = useState<SandboxUsageResponse | null>(null);
  const [loadingStats, setLoadingStats] = useState(false);
  const [actionBusy, setActionBusy] = useState<string | null>(null);
  const [customPort, setCustomPort] = useState('80');
  const [openingPreview, setOpeningPreview] = useState(false);

  useEffect(() => {
    if (!instance) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') onClose();
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [instance, onClose]);

  useEffect(() => {
    if (!instance) {
      setStats(null);
      return;
    }
    if (instance.previews.length > 0) {
      setCustomPort(String(instance.previews[0].port));
    }
    let active = true;
    const fetchStats = async () => {
      if (instance.state.toLowerCase() !== 'running') {
        setStats(null);
        return;
      }
      setLoadingStats(true);
      try {
        const s = await api.getInstanceStats(instance.id);
        if (active) setStats(s);
      } catch {
        if (active) setStats(null);
      } finally {
        if (active) setLoadingStats(false);
      }
    };
    void fetchStats();
    return () => {
      active = false;
    };
  }, [instance]);

  if (!instance) return null;

  const isRunning = instance.state.toLowerCase() === 'running';
  const isPaused = instance.state.toLowerCase() === 'paused';

  const runAction = async (kind: 'pause' | 'resume' | 'restart') => {
    setActionBusy(kind);
    try {
      const updated =
        kind === 'pause'
          ? await api.pauseInstance(instance.id)
          : kind === 'resume'
            ? await api.resumeInstance(instance.id)
            : await api.restartInstance(instance.id);
      onUpdated(updated);
      toast.success(`Instance ${kind}d`, updated.name);
    } catch (err) {
      toast.error(`Failed to ${kind} instance`, err instanceof ApiError ? err.message : undefined);
    } finally {
      setActionBusy(null);
    }
  };

  const openPortPreview = async (portNum: number) => {
    if (!Number.isInteger(portNum) || portNum < 1 || portNum > 65535) {
      toast.error('Invalid port', 'Enter a port between 1 and 65535.');
      return;
    }
    setOpeningPreview(true);
    try {
      const res = await api.getInstancePreview(instance.id, portNum);
      window.open(res.url, '_blank', 'noopener,noreferrer');
      toast.info(`Opened preview for port ${portNum}`, res.hostOrPath);
    } catch (err) {
      toast.error('Preview failed', err instanceof ApiError ? err.message : undefined);
    } finally {
      setOpeningPreview(false);
    }
  };

  const tabs: Array<{ id: DetailTab; label: string; icon: React.ComponentType<{ className?: string }> }> = [
    { id: 'exec', label: 'Exec Stream (SSE)', icon: TerminalSquare },
    { id: 'files', label: 'Files & Search', icon: FolderOpen },
    { id: 'logs', label: 'Logs', icon: ScrollText },
    { id: 'terminal', label: 'Terminal (WS)', icon: Terminal },
  ];

  return (
    <div className="fixed inset-0 z-50 flex justify-end">
      <div className="fixed inset-0 bg-black/60 backdrop-blur-xs" onClick={onClose} />
      <div className="relative z-10 flex h-full w-full max-w-5xl flex-col border-l border-zinc-200 bg-white shadow-2xl dark:border-zinc-800 dark:bg-zinc-950">
        {/* Top Header */}
        <div className="flex flex-wrap items-start justify-between gap-3 border-b border-zinc-200 px-6 py-4 dark:border-zinc-800">
          <div className="min-w-0 space-y-1">
            <div className="flex flex-wrap items-center gap-2">
              <h2 className="truncate text-base font-semibold text-zinc-900 dark:text-zinc-50">
                {instance.name}
              </h2>
              <Badge tone={getInstanceStateTone(instance.state)} dot pulse={isRunning}>
                {instance.state}
              </Badge>
              {instance.nodeName && (
                <Badge tone="zinc">
                  {instance.nodeName}
                  {instance.nodeRegion ? ` · ${instance.nodeRegion}` : ''}
                </Badge>
              )}
            </div>
            <div className="flex flex-wrap items-center gap-x-3 gap-y-1 text-xs text-zinc-500 dark:text-zinc-400">
              <span className="inline-flex items-center gap-1 font-mono">
                {instance.slug}
                <CopyButton value={instance.id} />
              </span>
              <span>•</span>
              <span className="font-mono">{instance.image}</span>
              <span>•</span>
              <span className="font-mono">
                {instance.cpu} / {instance.memory}
              </span>
              <span>•</span>
              <span>Created {formatRelativeTime(instance.createdAt)}</span>
            </div>
          </div>

          <div className="flex flex-wrap items-center gap-1.5">
            {isPaused ? (
              <Button
                size="xs"
                variant="secondary"
                loading={actionBusy === 'resume'}
                onClick={() => void runAction('resume')}
              >
                <Play className="h-3.5 w-3.5" />
                Resume
              </Button>
            ) : (
              <Button
                size="xs"
                variant="secondary"
                loading={actionBusy === 'pause'}
                onClick={() => void runAction('pause')}
                disabled={!isRunning}
              >
                <Pause className="h-3.5 w-3.5" />
                Pause
              </Button>
            )}
            <Button
              size="xs"
              variant="secondary"
              loading={actionBusy === 'restart'}
              onClick={() => void runAction('restart')}
            >
              <RotateCw className="h-3.5 w-3.5" />
              Restart
            </Button>
            <Button size="xs" variant="secondary" onClick={() => onOpenSnapshot(instance)}>
              <Camera className="h-3.5 w-3.5" />
              Snapshot
            </Button>
            <button
              type="button"
              onClick={onClose}
              className="ml-1 rounded-lg p-1.5 text-zinc-400 hover:bg-zinc-100 hover:text-zinc-700 dark:hover:bg-zinc-800 dark:hover:text-zinc-200 cursor-pointer"
            >
              <X className="h-4 w-4" />
            </button>
          </div>
        </div>

        {/* Live Telemetry & Preview Bar */}
        <div className="flex flex-wrap items-center justify-between gap-3 border-b border-zinc-200 bg-zinc-50/80 px-6 py-2.5 text-xs dark:border-zinc-800 dark:bg-zinc-900/50">
          <div className="flex flex-wrap items-center gap-4">
            <div className="flex items-center gap-1.5">
              <span className="text-zinc-500">CPU:</span>
              <span className="font-mono font-medium text-zinc-800 dark:text-zinc-200">
                {stats?.cpuPercent != null ? `${stats.cpuPercent.toFixed(1)}%` : loadingStats ? '…' : '—'}
              </span>
            </div>
            <div className="flex items-center gap-1.5">
              <span className="text-zinc-500">Memory:</span>
              <span className="font-mono font-medium text-zinc-800 dark:text-zinc-200">
                {stats?.memoryUsage
                  ? `${stats.memoryUsage}${stats.memoryLimit ? ` / ${stats.memoryLimit}` : ''}`
                  : loadingStats
                    ? '…'
                    : '—'}
              </span>
            </div>
            <button
              type="button"
              onClick={async () => {
                setLoadingStats(true);
                try {
                  setStats(await api.getInstanceStats(instance.id));
                } catch {
                  setStats(null);
                } finally {
                  setLoadingStats(false);
                }
              }}
              className="inline-flex items-center gap-1 text-zinc-500 hover:text-zinc-900 dark:hover:text-zinc-200 cursor-pointer"
              title="Refresh stats"
            >
              <RefreshCw className={cn('h-3 w-3', loadingStats && 'animate-spin')} />
            </button>
          </div>

          <div className="flex flex-wrap items-center gap-2">
            {instance.previews.map((p) => (
              <Button
                key={p.port}
                size="xs"
                variant="secondary"
                onClick={() => void openPortPreview(p.port)}
              >
                <ExternalLink className="h-3 w-3 text-sky-500" />
                {p.name} ({p.port})
              </Button>
            ))}
            <div className="flex items-center gap-1">
              <Input
                type="number"
                min={1}
                max={65535}
                value={customPort}
                onChange={(e) => setCustomPort(e.target.value)}
                className="w-20 py-1 font-mono text-xs"
                placeholder="Port"
              />
              <Button
                size="xs"
                variant="primary"
                loading={openingPreview}
                onClick={() => void openPortPreview(Number.parseInt(customPort, 10))}
              >
                <ExternalLink className="h-3 w-3" />
                Preview
              </Button>
            </div>
          </div>
        </div>

        {/* Workspace Tabs */}
        <div className="flex items-center gap-1 border-b border-zinc-200 px-6 pt-2 dark:border-zinc-800">
          {tabs.map((t) => {
            const Icon = t.icon;
            const active = tab === t.id;
            return (
              <button
                key={t.id}
                type="button"
                onClick={() => setTab(t.id)}
                className={cn(
                  'inline-flex items-center gap-1.5 border-b-2 px-3 py-2 text-xs font-medium transition-colors cursor-pointer',
                  active
                    ? 'border-sky-500 text-sky-600 dark:text-sky-400'
                    : 'border-transparent text-zinc-500 hover:text-zinc-800 dark:text-zinc-400 dark:hover:text-zinc-200'
                )}
              >
                <Icon className="h-3.5 w-3.5" />
                {t.label}
              </button>
            );
          })}
        </div>

        {/* Active Panel */}
        <div className="flex-1 overflow-y-auto p-6">
          {tab === 'exec' && <InstanceExecPanel instanceId={instance.id} />}
          {tab === 'files' && <InstanceFilesPanel instanceId={instance.id} />}
          {tab === 'logs' && <InstanceLogsPanel instanceId={instance.id} />}
          {tab === 'terminal' && (
            <InstanceTerminalPanel instanceId={instance.id} isRunning={isRunning} />
          )}
        </div>
      </div>
    </div>
  );
}
