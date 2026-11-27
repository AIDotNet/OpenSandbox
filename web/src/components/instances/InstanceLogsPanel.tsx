import { useCallback, useEffect, useMemo, useState } from 'react';
import { RefreshCw, Search } from 'lucide-react';
import { api, ApiError } from '@/api/client';
import { useToast } from '@/contexts/ToastContext';
import { Button, CopyButton, Input, Select } from '@/components/ui';

export function InstanceLogsPanel({ instanceId }: { instanceId: string }) {
  const toast = useToast();
  const [tail, setTail] = useState(200);
  const [lines, setLines] = useState<string[]>([]);
  const [loading, setLoading] = useState(false);
  const [filter, setFilter] = useState('');
  const [autoRefresh, setAutoRefresh] = useState(false);

  const loadLogs = useCallback(async () => {
    setLoading(true);
    try {
      const res = await api.getInstanceLogs(instanceId, tail);
      setLines(res.lines ?? []);
    } catch (err) {
      toast.error('Failed to load logs', err instanceof ApiError ? err.message : undefined);
    } finally {
      setLoading(false);
    }
  }, [instanceId, tail, toast]);

  useEffect(() => {
    void loadLogs();
  }, [loadLogs]);

  useEffect(() => {
    if (!autoRefresh) return;
    const id = window.setInterval(() => void loadLogs(), 4000);
    return () => window.clearInterval(id);
  }, [autoRefresh, loadLogs]);

  const filteredLines = useMemo(() => {
    const q = filter.trim().toLowerCase();
    if (!q) return lines;
    return lines.filter((line) => line.toLowerCase().includes(q));
  }, [lines, filter]);

  return (
    <div className="flex h-full flex-col gap-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="relative min-w-[200px] flex-1">
          <Search className="pointer-events-none absolute top-2.5 left-3 h-3.5 w-3.5 text-zinc-400" />
          <Input
            value={filter}
            onChange={(e) => setFilter(e.target.value)}
            placeholder="Filter log lines…"
            className="pl-8 text-xs"
          />
        </div>
        <div className="flex items-center gap-2">
          <Select
            value={String(tail)}
            onChange={(e) => setTail(Number(e.target.value))}
            className="w-28 py-1.5 text-xs"
          >
            <option value="100">Tail 100</option>
            <option value="200">Tail 200</option>
            <option value="500">Tail 500</option>
            <option value="1000">Tail 1000</option>
          </Select>
          <label className="inline-flex items-center gap-1.5 text-xs text-zinc-600 dark:text-zinc-400 cursor-pointer">
            <input
              type="checkbox"
              checked={autoRefresh}
              onChange={(e) => setAutoRefresh(e.target.checked)}
              className="rounded border-zinc-400 text-sky-500 focus:ring-sky-500"
            />
            Auto (4s)
          </label>
          <CopyButton value={filteredLines.join('\n')} label="Copy" />
          <Button size="xs" variant="secondary" onClick={() => void loadLogs()} loading={loading}>
            <RefreshCw className="h-3.5 w-3.5" />
            Refresh
          </Button>
        </div>
      </div>

      <div className="min-h-[380px] flex-1 overflow-y-auto rounded-xl border border-zinc-800 bg-zinc-950 p-3.5 font-mono text-xs leading-relaxed text-zinc-300">
        {loading && lines.length === 0 ? (
          <div className="flex h-full items-center justify-center text-zinc-500">
            Fetching container logs…
          </div>
        ) : filteredLines.length === 0 ? (
          <div className="flex h-full items-center justify-center text-zinc-500">
            No log lines available.
          </div>
        ) : (
          <div className="space-y-0.5">
            {filteredLines.map((line, i) => (
              <div key={i} className="flex gap-3 hover:bg-zinc-900/70">
                <span className="w-8 shrink-0 select-none text-right text-zinc-600">{i + 1}</span>
                <span className="whitespace-pre-wrap break-all">{line}</span>
              </div>
            ))}
          </div>
        )}
      </div>
    </div>
  );
}
