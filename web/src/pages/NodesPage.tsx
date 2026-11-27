import React, { useCallback, useEffect, useState } from 'react';
import {
  Activity,
  HeartPulse,
  PauseCircle,
  PlayCircle,
  Plus,
  RefreshCw,
  Server,
  ShieldAlert,
  SlidersHorizontal,
  Trash2,
} from 'lucide-react';
import { api, ApiError } from '@/api/client';
import { useToast } from '@/contexts/ToastContext';
import {
  Badge,
  Button,
  Card,
  ConfirmDialog,
  EmptyState,
  Field,
  getNodeHealthTone,
  getNodeStatusTone,
  Input,
  Modal,
  PageHeader,
  ResourceBar,
} from '@/components/ui';
import {
  formatRelativeTime,
  parseCpuToMillis,
  parseMemoryToMiB,
  percent,
} from '@/lib/format';
import type { NodeStatus, NodeView } from '@/types/api';

interface KVRow {
  key: string;
  value: string;
}

export function NodesPage() {
  const toast = useToast();
  const [nodes, setNodes] = useState<NodeView[]>([]);
  const [loading, setLoading] = useState(true);
  const [forbidden, setForbidden] = useState(false);
  const [busyId, setBusyId] = useState<string | null>(null);

  // Register / Edit modal
  const [modalOpen, setModalOpen] = useState(false);
  const [editingNode, setEditingNode] = useState<NodeView | null>(null);
  const [name, setName] = useState('');
  const [baseUrl, setBaseUrl] = useState('http://localhost:5237');
  const [apiToken, setApiToken] = useState('');
  const [region, setRegion] = useState('default');
  const [zone, setZone] = useState('default');
  const [capacityCpu, setCapacityCpu] = useState('16');
  const [capacityMemory, setCapacityMemory] = useState('32Gi');
  const [maxSandboxes, setMaxSandboxes] = useState('50');
  const [labelRows, setLabelRows] = useState<KVRow[]>([]);
  const [submitting, setSubmitting] = useState(false);

  // Delete confirm
  const [deleteTarget, setDeleteTarget] = useState<NodeView | null>(null);
  const [deleting, setDeleting] = useState(false);

  const loadNodes = useCallback(async () => {
    setLoading(true);
    try {
      const list = await api.listNodes();
      setNodes(list);
      setForbidden(false);
    } catch (err) {
      if (err instanceof ApiError && err.status === 403) {
        setForbidden(true);
      } else {
        toast.error('Failed to load nodes', err instanceof ApiError ? err.message : undefined);
      }
    } finally {
      setLoading(false);
    }
  }, [toast]);

  useEffect(() => {
    void loadNodes();
  }, [loadNodes]);

  const openRegisterModal = () => {
    setEditingNode(null);
    setName('');
    setBaseUrl('http://localhost:5237');
    setApiToken('');
    setRegion('default');
    setZone('default');
    setCapacityCpu('16');
    setCapacityMemory('32Gi');
    setMaxSandboxes('50');
    setLabelRows([]);
    setModalOpen(true);
  };

  const openEditModal = (node: NodeView) => {
    setEditingNode(node);
    setName(node.name);
    setBaseUrl(node.baseUrl);
    setApiToken('');
    setRegion(node.region);
    setZone(node.zone);
    setCapacityCpu(node.capacityCpu);
    setCapacityMemory(node.capacityMemory);
    setMaxSandboxes(String(node.maxSandboxes));
    setLabelRows(Object.entries(node.labels ?? {}).map(([key, value]) => ({ key, value })));
    setModalOpen(true);
  };

  const handleSaveNode = async (e: React.FormEvent) => {
    e.preventDefault();
    const labels: Record<string, string> = {};
    for (const r of labelRows) {
      if (r.key.trim()) labels[r.key.trim()] = r.value.trim();
    }

    setSubmitting(true);
    try {
      if (editingNode) {
        const updated = await api.updateNode(editingNode.id, {
          baseUrl: baseUrl.trim(),
          apiToken: apiToken.trim() ? apiToken.trim() : undefined,
          region: region.trim() || 'default',
          zone: zone.trim() || 'default',
          capacityCpu: capacityCpu.trim() || undefined,
          capacityMemory: capacityMemory.trim() || undefined,
          maxSandboxes: Number.parseInt(maxSandboxes, 10) || undefined,
          labels,
        });
        setNodes((prev) => prev.map((n) => (n.id === updated.id ? updated : n)));
        toast.success('Node updated', updated.name);
      } else {
        if (!name.trim() || !baseUrl.trim()) {
          toast.error('Name and Base URL are required');
          setSubmitting(false);
          return;
        }
        const created = await api.registerNode({
          name: name.trim(),
          baseUrl: baseUrl.trim(),
          apiToken: apiToken.trim(),
          region: region.trim() || 'default',
          zone: zone.trim() || 'default',
          capacityCpu: capacityCpu.trim() || '16',
          capacityMemory: capacityMemory.trim() || '32Gi',
          maxSandboxes: Number.parseInt(maxSandboxes, 10) || 50,
          labels,
        });
        setNodes((prev) => [...prev, created]);
        toast.success('Node registered', created.name);
      }
      setModalOpen(false);
    } catch (err) {
      toast.error('Failed to save node', err instanceof ApiError ? err.message : undefined);
    } finally {
      setSubmitting(false);
    }
  };

  const handleSetStatus = async (node: NodeView, status: NodeStatus) => {
    setBusyId(node.id);
    try {
      const updated = await api.updateNode(node.id, { status });
      setNodes((prev) => prev.map((n) => (n.id === updated.id ? updated : n)));
      toast.success(`Node set to ${status}`, updated.name);
    } catch (err) {
      toast.error('Failed to update status', err instanceof ApiError ? err.message : undefined);
    } finally {
      setBusyId(null);
    }
  };

  const handleHealthCheck = async (node: NodeView) => {
    setBusyId(node.id);
    try {
      const updated = await api.checkNodeHealth(node.id);
      setNodes((prev) => prev.map((n) => (n.id === updated.id ? updated : n)));
      if (updated.healthStatus === 'Healthy') {
        toast.success(`Node "${updated.name}" is Healthy`, updated.lastHealthMessage ?? undefined);
      } else {
        toast.error(`Node "${updated.name}" is Unhealthy`, updated.lastHealthMessage ?? undefined);
      }
    } catch (err) {
      toast.error('Health check failed', err instanceof ApiError ? err.message : undefined);
    } finally {
      setBusyId(null);
    }
  };

  const handleDelete = async () => {
    if (!deleteTarget) return;
    setDeleting(true);
    try {
      await api.deleteNode(deleteTarget.id);
      setNodes((prev) => prev.filter((n) => n.id !== deleteTarget.id));
      toast.success('Node deleted', deleteTarget.name);
      setDeleteTarget(null);
    } catch (err) {
      toast.error('Delete failed', err instanceof ApiError ? err.message : undefined);
    } finally {
      setDeleting(false);
    }
  };

  return (
    <div className="space-y-5">
      <PageHeader
        title="Data-Plane Nodes"
        description="Manage OpenSandbox.Server worker nodes, scheduling states, health checks, and capacity."
        actions={
          <>
            <Button variant="secondary" size="sm" onClick={() => void loadNodes()} loading={loading}>
              <RefreshCw className="h-3.5 w-3.5" />
              Refresh
            </Button>
            {!forbidden && (
              <Button variant="primary" size="sm" onClick={openRegisterModal}>
                <Plus className="h-3.5 w-3.5" />
                Register Node
              </Button>
            )}
          </>
        }
      />

      {forbidden ? (
        <EmptyState
          icon={<Server className="h-5 w-5" />}
          title="PlatformAdmin access required"
          description="Viewing and managing compute nodes requires a PlatformAdmin API key or role."
        />
      ) : !loading && nodes.length === 0 ? (
        <EmptyState
          icon={<Server className="h-5 w-5" />}
          title="No nodes registered"
          description="Register an OpenSandbox.Server node (e.g. http://localhost:5237) to start scheduling sandboxes."
          action={
            <Button variant="primary" size="sm" onClick={openRegisterModal}>
              <Plus className="h-3.5 w-3.5" />
              Register First Node
            </Button>
          }
        />
      ) : (
        <div className="grid grid-cols-1 gap-4 xl:grid-cols-2">
          {nodes.map((node) => {
            const cpuPct = percent(
              parseCpuToMillis(node.allocatedCpu),
              parseCpuToMillis(node.capacityCpu)
            );
            const memPct = percent(
              parseMemoryToMiB(node.allocatedMemory),
              parseMemoryToMiB(node.capacityMemory)
            );
            const sbPct = percent(node.activeSandboxes, node.maxSandboxes);
            const isBusy = busyId === node.id;

            return (
              <Card key={node.id} className="space-y-4 p-5">
                <div className="flex flex-wrap items-start justify-between gap-3">
                  <div className="min-w-0 space-y-1">
                    <div className="flex flex-wrap items-center gap-2">
                      <h3 className="text-sm font-semibold text-zinc-900 dark:text-zinc-100">
                        {node.name}
                      </h3>
                      <Badge tone={getNodeHealthTone(node.healthStatus)} dot>
                        {node.healthStatus}
                      </Badge>
                      <Badge tone={getNodeStatusTone(node.status)}>{node.status}</Badge>
                    </div>
                    <div className="font-mono text-xs text-zinc-500">
                      {node.baseUrl} · {node.region}/{node.zone}
                    </div>
                  </div>

                  <div className="flex flex-wrap items-center gap-1">
                    <Button
                      size="xs"
                      variant="secondary"
                      loading={isBusy}
                      onClick={() => void handleHealthCheck(node)}
                      title="Run health check"
                    >
                      <HeartPulse className="h-3.5 w-3.5 text-emerald-500" />
                      Ping
                    </Button>
                    <Button
                      size="xs"
                      variant="secondary"
                      onClick={() => openEditModal(node)}
                      title="Edit node"
                    >
                      <SlidersHorizontal className="h-3.5 w-3.5" />
                    </Button>
                    <Button
                      size="xs"
                      variant="danger"
                      onClick={() => setDeleteTarget(node)}
                      title="Delete node"
                    >
                      <Trash2 className="h-3.5 w-3.5" />
                    </Button>
                  </div>
                </div>

                {/* Capacity bars */}
                <div className="space-y-2.5">
                  <ResourceBar
                    label="CPU"
                    valueText={`${node.allocatedCpu} / ${node.capacityCpu} (${cpuPct}%)`}
                    percentValue={cpuPct}
                    tone="sky"
                  />
                  <ResourceBar
                    label="Memory"
                    valueText={`${node.allocatedMemory} / ${node.capacityMemory} (${memPct}%)`}
                    percentValue={memPct}
                    tone="violet"
                  />
                  <ResourceBar
                    label="Sandboxes"
                    valueText={`${node.activeSandboxes} / ${node.maxSandboxes} (${sbPct}%)`}
                    percentValue={sbPct}
                    tone="emerald"
                  />
                </div>

                {/* Labels & health message */}
                <div className="flex flex-wrap items-center justify-between gap-2 text-xs">
                  <div className="flex flex-wrap gap-1.5">
                    {Object.entries(node.labels ?? {}).length > 0 ? (
                      Object.entries(node.labels).map(([k, v]) => (
                        <Badge key={k} tone="zinc">
                          {k}={v}
                        </Badge>
                      ))
                    ) : (
                      <span className="text-[11px] text-zinc-400">No scheduling labels</span>
                    )}
                  </div>
                  <div className="flex items-center gap-1.5 text-[11px] text-zinc-500">
                    <Activity className="h-3 w-3" />
                    <span>
                      {node.lastCheckedAt
                        ? `Checked ${formatRelativeTime(node.lastCheckedAt)}`
                        : 'Never checked'}
                      {node.lastHealthMessage ? ` · ${node.lastHealthMessage}` : ''}
                    </span>
                  </div>
                </div>

                {/* Lifecycle state actions */}
                <div className="flex flex-wrap items-center gap-2 border-t border-zinc-200/80 pt-3 dark:border-zinc-800/80">
                  <span className="mr-auto text-[11px] text-zinc-500">Scheduling state:</span>
                  <Button
                    size="xs"
                    variant={node.status === 'Active' ? 'primary' : 'secondary'}
                    disabled={node.status === 'Active' || isBusy}
                    onClick={() => void handleSetStatus(node, 'Active')}
                  >
                    <PlayCircle className="h-3.5 w-3.5" />
                    Activate
                  </Button>
                  <Button
                    size="xs"
                    variant={node.status === 'Cordoned' ? 'primary' : 'secondary'}
                    disabled={node.status === 'Cordoned' || isBusy}
                    onClick={() => void handleSetStatus(node, 'Cordoned')}
                  >
                    <PauseCircle className="h-3.5 w-3.5" />
                    Cordon
                  </Button>
                  <Button
                    size="xs"
                    variant={node.status === 'Draining' ? 'danger' : 'secondary'}
                    disabled={node.status === 'Draining' || isBusy}
                    onClick={() => void handleSetStatus(node, 'Draining')}
                  >
                    <ShieldAlert className="h-3.5 w-3.5" />
                    Drain
                  </Button>
                </div>
              </Card>
            );
          })}
        </div>
      )}

      {/* Register / Edit Node Modal */}
      <Modal
        open={modalOpen}
        onClose={() => setModalOpen(false)}
        title={editingNode ? `Edit Node — ${editingNode.name}` : 'Register Compute Node'}
        description="Connect an OpenSandbox.Server data-plane node to this control plane."
        footer={
          <>
            <Button variant="secondary" onClick={() => setModalOpen(false)} disabled={submitting}>
              Cancel
            </Button>
            <Button variant="primary" loading={submitting} onClick={handleSaveNode}>
              {editingNode ? 'Save Changes' : 'Register Node'}
            </Button>
          </>
        }
      >
        <form onSubmit={handleSaveNode} className="space-y-4">
          <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
            <Field label="Node Name" required>
              <Input
                value={name}
                onChange={(e) => setName(e.target.value)}
                disabled={Boolean(editingNode)}
                placeholder="worker-us-east-01"
                className="font-mono text-xs"
              />
            </Field>
            <Field label="Data-Plane Base URL" required>
              <Input
                value={baseUrl}
                onChange={(e) => setBaseUrl(e.target.value)}
                placeholder="http://localhost:5237"
                className="font-mono text-xs"
              />
            </Field>
          </div>

          <Field
            label="Node API Token"
            hint={
              editingNode
                ? 'Leave empty to keep existing encrypted token.'
                : 'Encrypted at rest using DataProtection.'
            }
          >
            <Input
              type="password"
              value={apiToken}
              onChange={(e) => setApiToken(e.target.value)}
              placeholder={editingNode ? '•••••••• (unchanged)' : 'Optional OpenSandbox.Server token'}
              className="font-mono text-xs"
            />
          </Field>

          <div className="grid grid-cols-2 gap-3">
            <Field label="Region">
              <Input value={region} onChange={(e) => setRegion(e.target.value)} placeholder="us-east" />
            </Field>
            <Field label="Zone">
              <Input value={zone} onChange={(e) => setZone(e.target.value)} placeholder="az-1" />
            </Field>
          </div>

          <div className="grid grid-cols-3 gap-3">
            <Field label="CPU Capacity">
              <Input
                value={capacityCpu}
                onChange={(e) => setCapacityCpu(e.target.value)}
                placeholder="16"
                className="font-mono text-xs"
              />
            </Field>
            <Field label="Memory Capacity">
              <Input
                value={capacityMemory}
                onChange={(e) => setCapacityMemory(e.target.value)}
                placeholder="32Gi"
                className="font-mono text-xs"
              />
            </Field>
            <Field label="Max Sandboxes">
              <Input
                type="number"
                min={1}
                value={maxSandboxes}
                onChange={(e) => setMaxSandboxes(e.target.value)}
                className="font-mono text-xs"
              />
            </Field>
          </div>

          <div className="space-y-2 border-t border-zinc-200 pt-3 dark:border-zinc-800">
            <div className="flex items-center justify-between">
              <span className="text-xs font-semibold text-zinc-700 dark:text-zinc-300">
                Node Labels (for template NodeSelector)
              </span>
              <Button
                size="xs"
                variant="secondary"
                onClick={() => setLabelRows((prev) => [...prev, { key: '', value: '' }])}
              >
                <Plus className="h-3 w-3" /> Add Label
              </Button>
            </div>
            {labelRows.map((row, idx) => (
              <div key={idx} className="flex items-center gap-2">
                <Input
                  value={row.key}
                  onChange={(e) =>
                    setLabelRows((prev) =>
                      prev.map((x, i) => (i === idx ? { ...x, key: e.target.value } : x))
                    )
                  }
                  placeholder="runtime"
                  className="font-mono text-xs"
                />
                <Input
                  value={row.value}
                  onChange={(e) =>
                    setLabelRows((prev) =>
                      prev.map((x, i) => (i === idx ? { ...x, value: e.target.value } : x))
                    )
                  }
                  placeholder="gvisor"
                  className="font-mono text-xs"
                />
                <Button
                  size="xs"
                  variant="ghost"
                  onClick={() => setLabelRows((prev) => prev.filter((_, i) => i !== idx))}
                >
                  <Trash2 className="h-3.5 w-3.5 text-rose-500" />
                </Button>
              </div>
            ))}
          </div>
        </form>
      </Modal>

      <ConfirmDialog
        open={Boolean(deleteTarget)}
        onClose={() => setDeleteTarget(null)}
        onConfirm={() => void handleDelete()}
        loading={deleting}
        title="Delete Compute Node"
        description={`Remove node "${deleteTarget?.name}" from the control plane? Nodes still hosting instances must be drained first.`}
        confirmLabel="Delete Node"
      />
    </div>
  );
}
