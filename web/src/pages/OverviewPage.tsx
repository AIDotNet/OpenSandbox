import { useCallback, useEffect, useMemo, useState } from 'react';
import {
  Activity,
  ArrowRight,
  Box,
  CheckCircle2,
  Flame,
  RefreshCw,
  ScrollText,
  Server,
  Users,
  XCircle,
} from 'lucide-react';
import { api, ApiError } from '@/api/client';
import { useToast } from '@/contexts/ToastContext';
import {
  Badge,
  Button,
  Card,
  getInstanceStateTone,
  getNodeHealthTone,
  PageHeader,
  ResourceBar,
} from '@/components/ui';
import {
  formatCpuMillis,
  formatMemoryMiB,
  formatRelativeTime,
  parseCpuToMillis,
  parseMemoryToMiB,
  percent,
} from '@/lib/format';
import type { NavSection } from '@/components/Layout';
import type { AuditLogEntry, InstanceView, NodeView, TenantView, WarmPoolView } from '@/types/api';

export function OverviewPage({ onNavigate }: { onNavigate: (s: NavSection) => void }) {
  const toast = useToast();
  const [loading, setLoading] = useState(true);
  const [nodes, setNodes] = useState<NodeView[]>([]);
  const [nodesAllowed, setNodesAllowed] = useState(true);
  const [instances, setInstances] = useState<InstanceView[]>([]);
  const [tenants, setTenants] = useState<TenantView[]>([]);
  const [warmPools, setWarmPools] = useState<WarmPoolView[]>([]);
  const [auditLogs, setAuditLogs] = useState<AuditLogEntry[]>([]);

  const loadAll = useCallback(async () => {
    setLoading(true);
    const results = await Promise.allSettled([
      api.listNodes(),
      api.listInstances(),
      api.listTenants(),
      api.listWarmPools(),
      api.listAuditLogs(12),
    ]);

    const [nodesRes, instRes, tenRes, wpRes, auditRes] = results;

    if (nodesRes.status === 'fulfilled') {
      setNodes(nodesRes.value);
      setNodesAllowed(true);
    } else if (nodesRes.reason instanceof ApiError && nodesRes.reason.status === 403) {
      setNodesAllowed(false);
    }

    if (instRes.status === 'fulfilled') {
      setInstances(instRes.value);
    } else {
      toast.error(
        'Failed to load instances',
        instRes.reason instanceof ApiError ? instRes.reason.message : undefined
      );
    }

    if (tenRes.status === 'fulfilled') setTenants(tenRes.value);
    if (wpRes.status === 'fulfilled') setWarmPools(wpRes.value);
    if (auditRes.status === 'fulfilled') setAuditLogs(auditRes.value);

    setLoading(false);
  }, [toast]);

  useEffect(() => {
    void loadAll();
  }, [loadAll]);

  const clusterTotals = useMemo(() => {
    let capCpu = 0;
    let allocCpu = 0;
    let capMem = 0;
    let allocMem = 0;
    let maxSb = 0;
    let activeSb = 0;
    let healthy = 0;
    for (const n of nodes) {
      capCpu += parseCpuToMillis(n.capacityCpu);
      allocCpu += parseCpuToMillis(n.allocatedCpu);
      capMem += parseMemoryToMiB(n.capacityMemory);
      allocMem += parseMemoryToMiB(n.allocatedMemory);
      maxSb += n.maxSandboxes;
      activeSb += n.activeSandboxes;
      if (n.healthStatus.toLowerCase() === 'healthy') healthy++;
    }
    return { capCpu, allocCpu, capMem, allocMem, maxSb, activeSb, healthy };
  }, [nodes]);

  const instancesByState = useMemo(() => {
    const counts: Record<string, number> = {};
    for (const inst of instances) {
      const key = inst.state || 'Unknown';
      counts[key] = (counts[key] ?? 0) + 1;
    }
    return Object.entries(counts).sort((a, b) => b[1] - a[1]);
  }, [instances]);

  const runningCount = instances.filter((i) => i.state.toLowerCase() === 'running').length;
  const pausedCount = instances.filter((i) => i.state.toLowerCase() === 'paused').length;
  const readyWarmSlots = warmPools.reduce((sum, p) => sum + p.readyCount, 0);
  const desiredWarmSlots = warmPools.reduce((sum, p) => sum + p.desiredSize, 0);

  return (
    <div className="space-y-6">
      <PageHeader
        title="Cluster Overview"
        description="Real-time compute capacity, sandbox fleet health, and governance activity."
        actions={
          <>
            <Button variant="secondary" size="sm" onClick={() => void loadAll()} loading={loading}>
              <RefreshCw className="h-3.5 w-3.5" />
              Refresh
            </Button>
            <Button variant="primary" size="sm" onClick={() => onNavigate('instances')}>
              <Box className="h-3.5 w-3.5" />
              Manage Instances
            </Button>
          </>
        }
      />

      {/* Top KPI Cards */}
      <div className="grid grid-cols-1 gap-4 sm:grid-cols-2 xl:grid-cols-4">
        <Card className="p-4">
          <div className="flex items-center justify-between">
            <span className="text-xs font-medium text-zinc-500 dark:text-zinc-400">
              Compute Nodes
            </span>
            <Server className="h-4 w-4 text-sky-500" />
          </div>
          <div className="mt-2 flex items-baseline gap-2">
            <span className="text-2xl font-semibold tracking-tight">
              {nodesAllowed ? `${clusterTotals.healthy}/${nodes.length}` : '—'}
            </span>
            <span className="text-xs text-zinc-500">
              {nodesAllowed ? 'healthy' : 'Admin only'}
            </span>
          </div>
          <div className="mt-2 text-[11px] text-zinc-500 dark:text-zinc-400">
            {nodesAllowed
              ? `${clusterTotals.activeSb} / ${clusterTotals.maxSb} active sandbox slots`
              : 'Requires PlatformAdmin role'}
          </div>
        </Card>

        <Card className="p-4">
          <div className="flex items-center justify-between">
            <span className="text-xs font-medium text-zinc-500 dark:text-zinc-400">
              Sandbox Instances
            </span>
            <Box className="h-4 w-4 text-emerald-500" />
          </div>
          <div className="mt-2 flex items-baseline gap-2">
            <span className="text-2xl font-semibold tracking-tight">{instances.length}</span>
            <span className="text-xs text-emerald-600 dark:text-emerald-400">
              {runningCount} running
            </span>
            {pausedCount > 0 && (
              <span className="text-xs text-amber-600 dark:text-amber-400">
                · {pausedCount} paused
              </span>
            )}
          </div>
          <div className="mt-2 text-[11px] text-zinc-500 dark:text-zinc-400">
            Across {new Set(instances.map((i) => i.nodeId)).size} node(s)
          </div>
        </Card>

        <Card className="p-4">
          <div className="flex items-center justify-between">
            <span className="text-xs font-medium text-zinc-500 dark:text-zinc-400">
              Tenants
            </span>
            <Users className="h-4 w-4 text-violet-500" />
          </div>
          <div className="mt-2 flex items-baseline gap-2">
            <span className="text-2xl font-semibold tracking-tight">{tenants.length}</span>
            <span className="text-xs text-zinc-500">
              {tenants.filter((t) => t.isEnabled).length} enabled
            </span>
          </div>
          <div className="mt-2 text-[11px] text-zinc-500 dark:text-zinc-400">
            Multi-tenant RBAC &amp; resource quotas
          </div>
        </Card>

        <Card className="p-4">
          <div className="flex items-center justify-between">
            <span className="text-xs font-medium text-zinc-500 dark:text-zinc-400">
              Warm Pools
            </span>
            <Flame className="h-4 w-4 text-amber-500" />
          </div>
          <div className="mt-2 flex items-baseline gap-2">
            <span className="text-2xl font-semibold tracking-tight">{warmPools.length}</span>
            <span className="text-xs text-zinc-500">
              {readyWarmSlots}/{desiredWarmSlots} ready slots
            </span>
          </div>
          <div className="mt-2 text-[11px] text-zinc-500 dark:text-zinc-400">
            Pre-warmed sub-second cold start pools
          </div>
        </Card>
      </div>

      {/* Allocation & State Breakdown */}
      <div className="grid grid-cols-1 gap-6 lg:grid-cols-3">
        <Card className="p-5 lg:col-span-2">
          <div className="mb-4 flex items-center justify-between">
            <div>
              <h2 className="text-sm font-semibold text-zinc-900 dark:text-zinc-100">
                Cluster Capacity Allocation
              </h2>
              <p className="text-xs text-zinc-500 dark:text-zinc-400">
                Aggregate scheduled resources across registered data-plane nodes
              </p>
            </div>
            {nodesAllowed && (
              <Button size="xs" variant="ghost" onClick={() => onNavigate('nodes')}>
                View Nodes
                <ArrowRight className="h-3.5 w-3.5" />
              </Button>
            )}
          </div>

          {!nodesAllowed ? (
            <div className="rounded-lg border border-dashed border-zinc-300 p-6 text-center text-xs text-zinc-500 dark:border-zinc-800">
              Cluster node allocation metrics are visible to PlatformAdmin accounts.
            </div>
          ) : nodes.length === 0 ? (
            <div className="rounded-lg border border-dashed border-zinc-300 p-6 text-center text-xs text-zinc-500 dark:border-zinc-800">
              No compute nodes registered yet. Register an OpenSandbox.Server node to begin scheduling.
            </div>
          ) : (
            <div className="space-y-4">
              <ResourceBar
                label="CPU Allocated"
                valueText={`${formatCpuMillis(clusterTotals.allocCpu)} / ${formatCpuMillis(clusterTotals.capCpu)} (${percent(clusterTotals.allocCpu, clusterTotals.capCpu)}%)`}
                percentValue={percent(clusterTotals.allocCpu, clusterTotals.capCpu)}
                tone="sky"
              />
              <ResourceBar
                label="Memory Allocated"
                valueText={`${formatMemoryMiB(clusterTotals.allocMem)} / ${formatMemoryMiB(clusterTotals.capMem)} (${percent(clusterTotals.allocMem, clusterTotals.capMem)}%)`}
                percentValue={percent(clusterTotals.allocMem, clusterTotals.capMem)}
                tone="violet"
              />
              <ResourceBar
                label="Sandbox Slots"
                valueText={`${clusterTotals.activeSb} / ${clusterTotals.maxSb} (${percent(clusterTotals.activeSb, clusterTotals.maxSb)}%)`}
                percentValue={percent(clusterTotals.activeSb, clusterTotals.maxSb)}
                tone="emerald"
              />

              <div className="mt-4 grid grid-cols-1 gap-2.5 pt-2 sm:grid-cols-2">
                {nodes.slice(0, 6).map((node) => (
                  <div
                    key={node.id}
                    className="flex items-center justify-between rounded-lg border border-zinc-200/80 bg-zinc-50/70 px-3 py-2 text-xs dark:border-zinc-800 dark:bg-zinc-950/50"
                  >
                    <div className="min-w-0">
                      <div className="truncate font-medium text-zinc-900 dark:text-zinc-100">
                        {node.name}
                      </div>
                      <div className="font-mono text-[11px] text-zinc-500">
                        {node.region} · {node.allocatedCpu}/{node.capacityCpu} · {node.allocatedMemory}/{node.capacityMemory}
                      </div>
                    </div>
                    <Badge tone={getNodeHealthTone(node.healthStatus)} dot>
                      {node.healthStatus}
                    </Badge>
                  </div>
                ))}
              </div>
            </div>
          )}
        </Card>

        <Card className="p-5">
          <div className="mb-4 flex items-center justify-between">
            <div>
              <h2 className="text-sm font-semibold text-zinc-900 dark:text-zinc-100">
                Instances by State
              </h2>
              <p className="text-xs text-zinc-500 dark:text-zinc-400">Current lifecycle distribution</p>
            </div>
            <Activity className="h-4 w-4 text-zinc-400" />
          </div>

          {instancesByState.length === 0 ? (
            <div className="rounded-lg border border-dashed border-zinc-300 p-6 text-center text-xs text-zinc-500 dark:border-zinc-800">
              No instances created yet.
            </div>
          ) : (
            <div className="space-y-3">
              {instancesByState.map(([state, count]) => {
                const pct = percent(count, instances.length);
                return (
                  <div key={state} className="space-y-1.5">
                    <div className="flex items-center justify-between text-xs">
                      <Badge tone={getInstanceStateTone(state)} dot>
                        {state}
                      </Badge>
                      <span className="font-mono text-zinc-700 dark:text-zinc-300">
                        {count} ({pct}%)
                      </span>
                    </div>
                    <div className="h-1.5 w-full overflow-hidden rounded-full bg-zinc-200/80 dark:bg-zinc-800">
                      <div
                        className="h-full rounded-full bg-sky-500 transition-all"
                        style={{ width: `${pct}%` }}
                      />
                    </div>
                  </div>
                );
              })}
            </div>
          )}
        </Card>
      </div>

      {/* Recent Audit Logs */}
      <Card className="overflow-hidden">
        <div className="flex items-center justify-between border-b border-zinc-200 px-5 py-3.5 dark:border-zinc-800">
          <div className="flex items-center gap-2">
            <ScrollText className="h-4 w-4 text-zinc-400" />
            <h2 className="text-sm font-semibold text-zinc-900 dark:text-zinc-100">
              Recent Audit Activity
            </h2>
          </div>
          <Button size="xs" variant="ghost" onClick={() => onNavigate('audit-logs')}>
            View All
            <ArrowRight className="h-3.5 w-3.5" />
          </Button>
        </div>

        {auditLogs.length === 0 ? (
          <div className="px-5 py-8 text-center text-xs text-zinc-500">
            No recent audit logs available (or current role cannot read audit logs).
          </div>
        ) : (
          <div className="overflow-x-auto">
            <table className="w-full text-left text-xs">
              <thead className="border-b border-zinc-200 bg-zinc-50/70 text-[11px] font-medium uppercase tracking-wider text-zinc-500 dark:border-zinc-800 dark:bg-zinc-900/50">
                <tr>
                  <th className="px-5 py-2.5">Status</th>
                  <th className="px-4 py-2.5">Action</th>
                  <th className="px-4 py-2.5">Actor</th>
                  <th className="px-4 py-2.5">Resource</th>
                  <th className="px-4 py-2.5">Detail</th>
                  <th className="px-5 py-2.5 text-right">Time</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-zinc-100 dark:divide-zinc-800/70">
                {auditLogs.map((log) => (
                  <tr
                    key={log.id}
                    className="transition-colors hover:bg-zinc-50/80 dark:hover:bg-zinc-900/50"
                  >
                    <td className="px-5 py-2.5">
                      {log.success ? (
                        <CheckCircle2 className="h-4 w-4 text-emerald-500" />
                      ) : (
                        <XCircle className="h-4 w-4 text-rose-500" />
                      )}
                    </td>
                    <td className="px-4 py-2.5 font-mono font-medium text-zinc-900 dark:text-zinc-100">
                      {log.action}
                    </td>
                    <td className="px-4 py-2.5 text-zinc-600 dark:text-zinc-300">
                      {log.actor}{' '}
                      <span className="text-[11px] text-zinc-400">({log.role})</span>
                    </td>
                    <td className="px-4 py-2.5 font-mono text-zinc-600 dark:text-zinc-400">
                      {log.resourceType}
                      {log.resourceId ? `:${log.resourceId.slice(0, 8)}` : ''}
                    </td>
                    <td className="max-w-xs truncate px-4 py-2.5 text-zinc-500 dark:text-zinc-400">
                      {log.detail || '—'}
                    </td>
                    <td className="px-5 py-2.5 text-right whitespace-nowrap text-zinc-500">
                      {formatRelativeTime(log.timestamp)}
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </Card>
    </div>
  );
}
