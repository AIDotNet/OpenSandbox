import { useCallback, useEffect, useMemo, useState } from 'react';
import { CheckCircle2, RefreshCw, ScrollText, Search, XCircle } from 'lucide-react';
import { api, ApiError } from '@/api/client';
import { useToast } from '@/contexts/ToastContext';
import { Badge, Button, Card, EmptyState, getRoleTone, Input, PageHeader, Select } from '@/components/ui';
import { formatDateTime } from '@/lib/format';
import type { AuditLogEntry } from '@/types/api';

export function AuditLogsPage() {
  const toast = useToast();
  const [logs, setLogs] = useState<AuditLogEntry[]>([]);
  const [loading, setLoading] = useState(true);
  const [forbidden, setForbidden] = useState(false);
  const [limit, setLimit] = useState(200);
  const [search, setSearch] = useState('');
  const [statusFilter, setStatusFilter] = useState<'all' | 'success' | 'failed'>('all');

  const loadLogs = useCallback(async () => {
    setLoading(true);
    try {
      const list = await api.listAuditLogs(limit);
      setLogs(list);
      setForbidden(false);
    } catch (err) {
      if (err instanceof ApiError && err.status === 403) {
        setForbidden(true);
      } else {
        toast.error('Failed to load audit logs', err instanceof ApiError ? err.message : undefined);
      }
    } finally {
      setLoading(false);
    }
  }, [limit, toast]);

  useEffect(() => {
    void loadLogs();
  }, [loadLogs]);

  const filtered = useMemo(() => {
    const q = search.trim().toLowerCase();
    return logs.filter((entry) => {
      if (statusFilter === 'success' && !entry.success) return false;
      if (statusFilter === 'failed' && entry.success) return false;
      if (!q) return true;
      return (
        entry.action.toLowerCase().includes(q) ||
        entry.actor.toLowerCase().includes(q) ||
        entry.role.toLowerCase().includes(q) ||
        entry.resourceType.toLowerCase().includes(q) ||
        (entry.resourceId ?? '').toLowerCase().includes(q) ||
        (entry.detail ?? '').toLowerCase().includes(q)
      );
    });
  }, [logs, search, statusFilter]);

  return (
    <div className="space-y-5">
      <PageHeader
        title="Audit Logs"
        description="Immutable record of platform actions, resource mutations, and governance events."
        actions={
          <Button variant="secondary" size="sm" onClick={() => void loadLogs()} loading={loading}>
            <RefreshCw className="h-3.5 w-3.5" />
            Refresh
          </Button>
        }
      />

      {forbidden ? (
        <EmptyState
          icon={<ScrollText className="h-5 w-5" />}
          title="Admin permissions required"
          description="Viewing audit logs requires PlatformAdmin or TenantAdmin role."
        />
      ) : (
        <>
          <div className="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
            <div className="relative max-w-md flex-1">
              <Search className="pointer-events-none absolute top-2.5 left-3 h-3.5 w-3.5 text-zinc-400" />
              <Input
                value={search}
                onChange={(e) => setSearch(e.target.value)}
                placeholder="Search action, actor, resource, detail…"
                className="pl-8 py-1.5 text-xs"
              />
            </div>

            <div className="flex items-center gap-2">
              <Select
                value={statusFilter}
                onChange={(e) => setStatusFilter(e.target.value as 'all' | 'success' | 'failed')}
                className="w-32 py-1.5 text-xs"
              >
                <option value="all">All Results</option>
                <option value="success">Success Only</option>
                <option value="failed">Failed Only</option>
              </Select>
              <Select
                value={String(limit)}
                onChange={(e) => setLimit(Number(e.target.value))}
                className="w-32 py-1.5 text-xs"
              >
                <option value="100">Latest 100</option>
                <option value="200">Latest 200</option>
                <option value="500">Latest 500</option>
              </Select>
            </div>
          </div>

          {!loading && filtered.length === 0 ? (
            <EmptyState
              icon={<ScrollText className="h-5 w-5" />}
              title="No matching audit logs"
              description="Try widening your search query or status filter."
            />
          ) : (
            <Card className="overflow-hidden">
              <div className="overflow-x-auto">
                <table className="w-full text-left text-xs">
                  <thead className="border-b border-zinc-200 bg-zinc-50/80 text-[11px] font-medium uppercase tracking-wider text-zinc-500 dark:border-zinc-800 dark:bg-zinc-900/60">
                    <tr>
                      <th className="px-4 py-3">Result</th>
                      <th className="px-4 py-3">Timestamp</th>
                      <th className="px-4 py-3">Action</th>
                      <th className="px-4 py-3">Actor &amp; Role</th>
                      <th className="px-4 py-3">Resource</th>
                      <th className="px-4 py-3">Detail</th>
                    </tr>
                  </thead>
                  <tbody className="divide-y divide-zinc-100 dark:divide-zinc-800/70">
                    {filtered.map((entry) => (
                      <tr
                        key={entry.id}
                        className="transition-colors hover:bg-zinc-50/80 dark:hover:bg-zinc-900/50"
                      >
                        <td className="px-4 py-2.5">
                          {entry.success ? (
                            <span className="inline-flex items-center gap-1 text-emerald-600 dark:text-emerald-400">
                              <CheckCircle2 className="h-3.5 w-3.5" />
                              OK
                            </span>
                          ) : (
                            <span className="inline-flex items-center gap-1 text-rose-600 dark:text-rose-400">
                              <XCircle className="h-3.5 w-3.5" />
                              Fail
                            </span>
                          )}
                        </td>
                        <td className="px-4 py-2.5 whitespace-nowrap font-mono text-[11px] text-zinc-500">
                          {formatDateTime(entry.timestamp)}
                        </td>
                        <td className="px-4 py-2.5 font-mono font-medium text-zinc-900 dark:text-zinc-100">
                          {entry.action}
                        </td>
                        <td className="px-4 py-2.5">
                          <div className="flex items-center gap-1.5">
                            <span className="text-zinc-800 dark:text-zinc-200">{entry.actor}</span>
                            <Badge tone={getRoleTone(entry.role)} className="text-[10px]">
                              {entry.role}
                            </Badge>
                          </div>
                        </td>
                        <td className="px-4 py-2.5 font-mono text-[11px] text-zinc-600 dark:text-zinc-400">
                          {entry.resourceType}
                          {entry.resourceId ? ` · ${entry.resourceId}` : ''}
                        </td>
                        <td className="max-w-md break-words px-4 py-2.5 text-zinc-500 dark:text-zinc-400">
                          {entry.detail || '—'}
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            </Card>
          )}
        </>
      )}
    </div>
  );
}
