import React, { useCallback, useEffect, useMemo, useState } from 'react';
import {
  Flame,
  Plus,
  RefreshCw,
  SlidersHorizontal,
  Sparkles,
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
  Input,
  Modal,
  PageHeader,
  ResourceBar,
  Select,
} from '@/components/ui';
import { formatRelativeTime, percent } from '@/lib/format';
import type { TemplateView, WarmPoolView } from '@/types/api';

export function WarmPoolsPage() {
  const toast = useToast();
  const [pools, setPools] = useState<WarmPoolView[]>([]);
  const [templates, setTemplates] = useState<TemplateView[]>([]);
  const [loading, setLoading] = useState(true);
  const [forbidden, setForbidden] = useState(false);
  const [reconcilingId, setReconcilingId] = useState<string | null>(null);

  // Create modal
  const [createOpen, setCreateOpen] = useState(false);
  const [poolName, setPoolName] = useState('');
  const [templateId, setTemplateId] = useState('');
  const [templateVersion, setTemplateVersion] = useState('');
  const [desiredSize, setDesiredSize] = useState('2');
  const [region, setRegion] = useState('');
  const [isEnabled, setIsEnabled] = useState(true);
  const [creating, setCreating] = useState(false);

  // Edit modal
  const [editTarget, setEditTarget] = useState<WarmPoolView | null>(null);
  const [editDesired, setEditDesired] = useState('2');
  const [editEnabled, setEditEnabled] = useState(true);
  const [savingEdit, setSavingEdit] = useState(false);

  // Delete confirm
  const [deleteTarget, setDeleteTarget] = useState<WarmPoolView | null>(null);
  const [deleting, setDeleting] = useState(false);

  const loadData = useCallback(async () => {
    setLoading(true);
    const [poolRes, tplRes] = await Promise.allSettled([api.listWarmPools(), api.listTemplates()]);
    if (poolRes.status === 'fulfilled') {
      setPools(poolRes.value);
      setForbidden(false);
    } else if (poolRes.reason instanceof ApiError && poolRes.reason.status === 403) {
      setForbidden(true);
    } else {
      toast.error(
        'Failed to load warm pools',
        poolRes.reason instanceof ApiError ? poolRes.reason.message : undefined
      );
    }
    if (tplRes.status === 'fulfilled') setTemplates(tplRes.value);
    setLoading(false);
  }, [toast]);

  useEffect(() => {
    void loadData();
  }, [loadData]);

  const selectedTemplate = useMemo(
    () => templates.find((t) => t.id === templateId) ?? null,
    [templates, templateId]
  );

  const openCreateModal = () => {
    setPoolName('');
    setDesiredSize('2');
    setRegion('');
    setIsEnabled(true);
    if (templates.length > 0 && !templateId) {
      const first = templates[0];
      setTemplateId(first.id);
      const cur = first.versions.find((v) => v.id === first.currentVersionId) ?? first.versions[0];
      setTemplateVersion(cur?.version ?? '');
    }
    setCreateOpen(true);
  };

  const handleCreate = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!poolName.trim() || !templateId) {
      toast.error('Pool name and template are required');
      return;
    }
    setCreating(true);
    try {
      const created = await api.createWarmPool({
        name: poolName.trim(),
        templateId,
        templateVersion: templateVersion || undefined,
        desiredSize: Math.max(0, Number.parseInt(desiredSize, 10) || 0),
        region: region.trim() || undefined,
        isEnabled,
      });
      setPools((prev) => [...prev, created]);
      setCreateOpen(false);
      toast.success('Warm pool created', `${created.name} (${created.readyCount}/${created.desiredSize} ready)`);
    } catch (err) {
      toast.error('Failed to create warm pool', err instanceof ApiError ? err.message : undefined);
    } finally {
      setCreating(false);
    }
  };

  const handleReconcile = async (pool: WarmPoolView) => {
    setReconcilingId(pool.id);
    try {
      const updated = await api.reconcileWarmPool(pool.id);
      setPools((prev) => prev.map((p) => (p.id === updated.id ? updated : p)));
      toast.success('Warm pool reconciled', `${updated.readyCount}/${updated.desiredSize} ready slots`);
    } catch (err) {
      toast.error('Reconcile failed', err instanceof ApiError ? err.message : undefined);
    } finally {
      setReconcilingId(null);
    }
  };

  const handleUpdate = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!editTarget) return;
    setSavingEdit(true);
    try {
      const updated = await api.updateWarmPool(editTarget.id, {
        desiredSize: Math.max(0, Number.parseInt(editDesired, 10) || 0),
        isEnabled: editEnabled,
      });
      setPools((prev) => prev.map((p) => (p.id === updated.id ? updated : p)));
      setEditTarget(null);
      toast.success('Warm pool updated', `${updated.name} scaled to ${updated.desiredSize}`);
    } catch (err) {
      toast.error('Update failed', err instanceof ApiError ? err.message : undefined);
    } finally {
      setSavingEdit(false);
    }
  };

  const handleDelete = async () => {
    if (!deleteTarget) return;
    setDeleting(true);
    try {
      await api.deleteWarmPool(deleteTarget.id);
      setPools((prev) => prev.filter((p) => p.id !== deleteTarget.id));
      toast.success('Warm pool deleted', deleteTarget.name);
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
        title="Template Warm Pools"
        description="Maintain pre-warmed standby sandboxes for instant cold-start claims."
        actions={
          <>
            <Button variant="secondary" size="sm" onClick={() => void loadData()} loading={loading}>
              <RefreshCw className="h-3.5 w-3.5" />
              Refresh
            </Button>
            {!forbidden && (
              <Button variant="primary" size="sm" onClick={openCreateModal}>
                <Plus className="h-3.5 w-3.5" />
                New Warm Pool
              </Button>
            )}
          </>
        }
      />

      {forbidden ? (
        <EmptyState
          icon={<Flame className="h-5 w-5" />}
          title="PlatformAdmin access required"
          description="Managing template warm pools requires a PlatformAdmin API key or role."
        />
      ) : !loading && pools.length === 0 ? (
        <EmptyState
          icon={<Flame className="h-5 w-5" />}
          title="No warm pools configured"
          description="Create a warm pool for frequently used templates so new instances start instantaneously."
          action={
            <Button variant="primary" size="sm" onClick={openCreateModal}>
              <Plus className="h-3.5 w-3.5" />
              Create Warm Pool
            </Button>
          }
        />
      ) : (
        <div className="grid grid-cols-1 gap-4 lg:grid-cols-2">
          {pools.map((pool) => {
            const fillPct = percent(pool.readyCount, Math.max(pool.desiredSize, 1));
            return (
              <Card key={pool.id} className="space-y-4 p-5">
                <div className="flex items-start justify-between gap-3">
                  <div className="min-w-0">
                    <div className="flex flex-wrap items-center gap-2">
                      <h3 className="truncate text-sm font-semibold text-zinc-900 dark:text-zinc-100">
                        {pool.name}
                      </h3>
                      <Badge tone={pool.isEnabled ? 'emerald' : 'zinc'} dot>
                        {pool.isEnabled ? 'Enabled' : 'Disabled'}
                      </Badge>
                      {pool.region && <Badge tone="sky">{pool.region}</Badge>}
                    </div>
                    <div className="mt-1 font-mono text-xs text-zinc-500">
                      {pool.templateSlug ?? pool.templateId.slice(0, 8)}@
                      {pool.templateVersion ?? 'latest'}
                      {pool.image ? ` · ${pool.image}` : ''}
                    </div>
                  </div>

                  <div className="flex items-center gap-1">
                    <Button
                      size="xs"
                      variant="secondary"
                      loading={reconcilingId === pool.id}
                      onClick={() => void handleReconcile(pool)}
                      title="Reconcile pool now"
                    >
                      <Sparkles className="h-3 w-3 text-amber-500" />
                      Reconcile
                    </Button>
                    <Button
                      size="xs"
                      variant="secondary"
                      onClick={() => {
                        setEditTarget(pool);
                        setEditDesired(String(pool.desiredSize));
                        setEditEnabled(pool.isEnabled);
                      }}
                      title="Scale / Edit"
                    >
                      <SlidersHorizontal className="h-3 w-3" />
                    </Button>
                    <Button
                      size="xs"
                      variant="danger"
                      onClick={() => setDeleteTarget(pool)}
                      title="Delete pool"
                    >
                      <Trash2 className="h-3 w-3" />
                    </Button>
                  </div>
                </div>

                <ResourceBar
                  label="Ready Standby Slots"
                  valueText={`${pool.readyCount} / ${pool.desiredSize} ready`}
                  percentValue={pool.desiredSize === 0 ? 0 : fillPct}
                  tone="amber"
                />

                {pool.slots.length > 0 && (
                  <div className="space-y-1.5">
                    <div className="text-[11px] font-medium uppercase tracking-wider text-zinc-500">
                      Active Slots ({pool.slots.length})
                    </div>
                    <div className="grid grid-cols-1 gap-1.5 sm:grid-cols-2">
                      {pool.slots.map((slot) => (
                        <div
                          key={slot.id}
                          className="flex items-center justify-between rounded-lg border border-zinc-200/80 bg-zinc-50/80 px-2.5 py-1.5 text-[11px] dark:border-zinc-800 dark:bg-zinc-950/60"
                        >
                          <div className="min-w-0">
                            <div className="truncate font-mono text-zinc-800 dark:text-zinc-200">
                              {slot.sandboxId.slice(0, 14)}
                            </div>
                            <div className="text-[10px] text-zinc-500">
                              {slot.nodeName ?? slot.nodeId.slice(0, 8)} ·{' '}
                              {formatRelativeTime(slot.createdAt)}
                            </div>
                          </div>
                          <Badge
                            tone={slot.status === 'Ready' ? 'emerald' : 'sky'}
                            className="text-[10px]"
                          >
                            {slot.status}
                          </Badge>
                        </div>
                      ))}
                    </div>
                  </div>
                )}
              </Card>
            );
          })}
        </div>
      )}

      {/* Create Modal */}
      <Modal
        open={createOpen}
        onClose={() => setCreateOpen(false)}
        title="Create Template Warm Pool"
        description="Pre-create standby containers on healthy nodes for instant claiming."
        footer={
          <>
            <Button variant="secondary" onClick={() => setCreateOpen(false)} disabled={creating}>
              Cancel
            </Button>
            <Button variant="primary" loading={creating} onClick={handleCreate}>
              Create &amp; Reconcile
            </Button>
          </>
        }
      >
        <form onSubmit={handleCreate} className="space-y-4">
          <Field label="Pool Name" required>
            <Input
              value={poolName}
              onChange={(e) => setPoolName(e.target.value)}
              placeholder="nginx-fast-pool"
            />
          </Field>
          <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
            <Field label="Template" required>
              <Select
                value={templateId}
                onChange={(e) => {
                  const id = e.target.value;
                  setTemplateId(id);
                  const tpl = templates.find((t) => t.id === id);
                  const cur = tpl
                    ? tpl.versions.find((v) => v.id === tpl.currentVersionId) ?? tpl.versions[0]
                    : null;
                  setTemplateVersion(cur?.version ?? '');
                }}
              >
                <option value="">Select template…</option>
                {templates.map((t) => (
                  <option key={t.id} value={t.id}>
                    {t.name} ({t.slug})
                  </option>
                ))}
              </Select>
            </Field>
            <Field label="Template Version">
              <Select
                value={templateVersion}
                onChange={(e) => setTemplateVersion(e.target.value)}
                disabled={!selectedTemplate}
              >
                {selectedTemplate?.versions.map((v) => (
                  <option key={v.id} value={v.version}>
                    {v.version} ({v.image})
                  </option>
                ))}
              </Select>
            </Field>
          </div>
          <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
            <Field label="Desired Standby Size" required>
              <Input
                type="number"
                min={0}
                max={100}
                value={desiredSize}
                onChange={(e) => setDesiredSize(e.target.value)}
                className="font-mono text-xs"
              />
            </Field>
            <Field label="Region (optional)">
              <Input
                value={region}
                onChange={(e) => setRegion(e.target.value)}
                placeholder="Any region"
              />
            </Field>
          </div>
          <label className="inline-flex items-center gap-2 text-xs text-zinc-700 dark:text-zinc-300 cursor-pointer">
            <input
              type="checkbox"
              checked={isEnabled}
              onChange={(e) => setIsEnabled(e.target.checked)}
              className="rounded border-zinc-400 text-sky-500"
            />
            Enabled (automatically keep standby slots warm)
          </label>
        </form>
      </Modal>

      {/* Edit Modal */}
      <Modal
        open={Boolean(editTarget)}
        onClose={() => setEditTarget(null)}
        title={`Scale Warm Pool — ${editTarget?.name ?? ''}`}
        maxWidth="max-w-md"
        footer={
          <>
            <Button variant="secondary" onClick={() => setEditTarget(null)} disabled={savingEdit}>
              Cancel
            </Button>
            <Button variant="primary" loading={savingEdit} onClick={handleUpdate}>
              Save &amp; Reconcile
            </Button>
          </>
        }
      >
        <form onSubmit={handleUpdate} className="space-y-4">
          <Field label="Desired Size">
            <Input
              type="number"
              min={0}
              max={100}
              value={editDesired}
              onChange={(e) => setEditDesired(e.target.value)}
              className="font-mono text-xs"
            />
          </Field>
          <label className="inline-flex items-center gap-2 text-xs text-zinc-700 dark:text-zinc-300 cursor-pointer">
            <input
              type="checkbox"
              checked={editEnabled}
              onChange={(e) => setEditEnabled(e.target.checked)}
              className="rounded border-zinc-400 text-sky-500"
            />
            Enabled
          </label>
        </form>
      </Modal>

      <ConfirmDialog
        open={Boolean(deleteTarget)}
        onClose={() => setDeleteTarget(null)}
        onConfirm={() => void handleDelete()}
        loading={deleting}
        title="Delete Warm Pool"
        description={`Drain all standby containers and permanently delete warm pool "${deleteTarget?.name}"?`}
        confirmLabel="Delete Pool"
      />
    </div>
  );
}
