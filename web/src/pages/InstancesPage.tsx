import React, { useCallback, useEffect, useMemo, useState } from 'react';
import {
  Box,
  Camera,
  ExternalLink,
  Layers,
  Pause,
  Play,
  Plus,
  RefreshCw,
  RotateCw,
  Search,
  Terminal,
  Trash2,
} from 'lucide-react';
import { api, ApiError } from '@/api/client';
import { useToast } from '@/contexts/ToastContext';
import {
  Badge,
  Button,
  Card,
  ConfirmDialog,
  CopyButton,
  EmptyState,
  Field,
  getInstanceStateTone,
  Input,
  Modal,
  PageHeader,
  Select,
} from '@/components/ui';
import { InstanceDetailDrawer } from '@/components/instances/InstanceDetailDrawer';
import { cn, formatRelativeTime } from '@/lib/format';
import type {
  CreateInstanceRequest,
  CreateInstanceSnapshotResponse,
  InstanceView,
  NodeView,
  TemplatePortSpec,
  TemplateView,
  TenantView,
} from '@/types/api';

interface KVRow {
  key: string;
  value: string;
}

export function InstancesPage({
  preselectedTemplateId,
  onClearPreselectedTemplate,
}: {
  preselectedTemplateId?: string | null;
  onClearPreselectedTemplate?: () => void;
}) {
  const toast = useToast();
  const [instances, setInstances] = useState<InstanceView[]>([]);
  const [templates, setTemplates] = useState<TemplateView[]>([]);
  const [tenants, setTenants] = useState<TenantView[]>([]);
  const [nodes, setNodes] = useState<NodeView[]>([]);
  const [loading, setLoading] = useState(true);

  // Filters
  const [search, setSearch] = useState('');
  const [stateFilter, setStateFilter] = useState('All');
  const [tenantFilter, setTenantFilter] = useState('');

  // Active workspace drawer
  const [selectedInstance, setSelectedInstance] = useState<InstanceView | null>(null);
  const [busyId, setBusyId] = useState<string | null>(null);

  // Modals
  const [createOpen, setCreateOpen] = useState(false);
  const [deleteTarget, setDeleteTarget] = useState<InstanceView | null>(null);
  const [deleting, setDeleting] = useState(false);

  // Snapshot modal
  const [snapshotTarget, setSnapshotTarget] = useState<InstanceView | null>(null);
  const [snapRepo, setSnapRepo] = useState('');
  const [snapTag, setSnapTag] = useState('');
  const [snapComment, setSnapComment] = useState('');
  const [snapPause, setSnapPause] = useState(true);
  const [snapSaveTpl, setSnapSaveTpl] = useState(false);
  const [snapNewTplVer, setSnapNewTplVer] = useState('');
  const [snapSubmitting, setSnapSubmitting] = useState(false);
  const [snapResult, setSnapResult] = useState<CreateInstanceSnapshotResponse | null>(null);

  // Create instance form state
  const [createMode, setCreateMode] = useState<'template' | 'image'>('template');
  const [formTenantId, setFormTenantId] = useState('');
  const [formName, setFormName] = useState('');
  const [formSlug, setFormSlug] = useState('');
  const [formTemplateId, setFormTemplateId] = useState('');
  const [formTemplateVersion, setFormTemplateVersion] = useState('');
  const [formParamValues, setFormParamValues] = useState<Record<string, string>>({});
  const [formImage, setFormImage] = useState('nginx:alpine');
  const [formEntrypoint, setFormEntrypoint] = useState('');
  const [formCpu, setFormCpu] = useState('500m');
  const [formMemory, setFormMemory] = useState('512Mi');
  const [formTimeout, setFormTimeout] = useState('3600');
  const [formNeverExpires, setFormNeverExpires] = useState(false);
  const [formNetPolicy, setFormNetPolicy] = useState('Allow');
  const [formRegion, setFormRegion] = useState('');
  const [formNodeId, setFormNodeId] = useState('');
  const [formPorts, setFormPorts] = useState<TemplatePortSpec[]>([
    { name: 'web', port: 80, protocol: 'http', publicPreview: true },
  ]);
  const [formEnvRows, setFormEnvRows] = useState<KVRow[]>([]);
  const [creating, setCreating] = useState(false);

  const loadData = useCallback(async () => {
    setLoading(true);
    const [instRes, tplRes, tenRes, nodeRes] = await Promise.allSettled([
      api.listInstances(tenantFilter || undefined),
      api.listTemplates(),
      api.listTenants(),
      api.listNodes(),
    ]);

    if (instRes.status === 'fulfilled') {
      setInstances(instRes.value);
      setSelectedInstance((prev) =>
        prev ? instRes.value.find((i) => i.id === prev.id) ?? prev : null
      );
    } else {
      toast.error(
        'Failed to load instances',
        instRes.reason instanceof ApiError ? instRes.reason.message : undefined
      );
    }
    if (tplRes.status === 'fulfilled') setTemplates(tplRes.value);
    if (tenRes.status === 'fulfilled') setTenants(tenRes.value);
    if (nodeRes.status === 'fulfilled') setNodes(nodeRes.value);
    setLoading(false);
  }, [tenantFilter, toast]);

  useEffect(() => {
    void loadData();
  }, [loadData]);

  // Handle preselected template navigation from Templates page
  useEffect(() => {
    if (preselectedTemplateId && templates.length > 0) {
      const tpl = templates.find((t) => t.id === preselectedTemplateId);
      if (tpl) {
        setCreateMode('template');
        setFormTemplateId(tpl.id);
        const curVer =
          tpl.versions.find((v) => v.id === tpl.currentVersionId) ?? tpl.versions[0];
        setFormTemplateVersion(curVer?.version ?? '');
        const defaults: Record<string, string> = {};
        for (const p of curVer?.parameters ?? []) {
          defaults[p.name] = p.defaultValue ?? '';
        }
        setFormParamValues(defaults);
        setFormName(`${tpl.slug}-${Math.random().toString(36).slice(2, 6)}`);
        setCreateOpen(true);
      }
      onClearPreselectedTemplate?.();
    }
  }, [preselectedTemplateId, templates, onClearPreselectedTemplate]);

  const selectedTemplate = useMemo(
    () => templates.find((t) => t.id === formTemplateId) ?? null,
    [templates, formTemplateId]
  );

  const selectedVersion = useMemo(() => {
    if (!selectedTemplate) return null;
    if (formTemplateVersion) {
      return selectedTemplate.versions.find((v) => v.version === formTemplateVersion) ?? null;
    }
    return (
      selectedTemplate.versions.find((v) => v.id === selectedTemplate.currentVersionId) ??
      selectedTemplate.versions[0] ??
      null
    );
  }, [selectedTemplate, formTemplateVersion]);

  const handleSelectTemplate = (tplId: string) => {
    setFormTemplateId(tplId);
    const tpl = templates.find((t) => t.id === tplId);
    const ver = tpl
      ? tpl.versions.find((v) => v.id === tpl.currentVersionId) ?? tpl.versions[0]
      : null;
    setFormTemplateVersion(ver?.version ?? '');
    const defaults: Record<string, string> = {};
    for (const p of ver?.parameters ?? []) {
      defaults[p.name] = p.defaultValue ?? '';
    }
    setFormParamValues(defaults);
  };

  const handleSelectTemplateVersion = (verStr: string) => {
    setFormTemplateVersion(verStr);
    const ver = selectedTemplate?.versions.find((v) => v.version === verStr);
    const defaults: Record<string, string> = {};
    for (const p of ver?.parameters ?? []) {
      defaults[p.name] = formParamValues[p.name] ?? p.defaultValue ?? '';
    }
    setFormParamValues(defaults);
  };

  const openCreateModal = () => {
    setFormName('');
    setFormSlug('');
    setFormRegion('');
    setFormNodeId('');
    setFormEnvRows([]);
    if (tenants.length > 0 && !formTenantId) {
      setFormTenantId(tenants[0].id);
    }
    if (templates.length > 0 && !formTemplateId) {
      handleSelectTemplate(templates[0].id);
    }
    setCreateOpen(true);
  };

  const handleCreate = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!formName.trim()) {
      toast.error('Name is required');
      return;
    }

    const envMap: Record<string, string> = {};
    for (const row of formEnvRows) {
      if (row.key.trim()) envMap[row.key.trim()] = row.value;
    }

    const req: CreateInstanceRequest = {
      name: formName.trim(),
      slug: formSlug.trim() || undefined,
      tenantId: formTenantId || undefined,
      preferredRegion: formRegion.trim() || undefined,
      preferredNodeId: formNodeId || undefined,
      env: Object.keys(envMap).length > 0 ? envMap : undefined,
      neverExpires: formNeverExpires || undefined,
    };

    const parsedTimeout = Number.parseInt(formTimeout, 10);
    if (Number.isFinite(parsedTimeout) && parsedTimeout > 0) {
      req.timeoutSeconds = parsedTimeout;
    }

    if (createMode === 'template') {
      if (!formTemplateId) {
        toast.error('Please select a template');
        return;
      }
      req.templateId = formTemplateId;
      if (formTemplateVersion) req.templateVersion = formTemplateVersion;
      if (Object.keys(formParamValues).length > 0) {
        req.parameters = { ...formParamValues };
      }
      if (formCpu.trim()) req.cpu = formCpu.trim();
      if (formMemory.trim()) req.memory = formMemory.trim();
    } else {
      if (!formImage.trim()) {
        toast.error('Container image is required');
        return;
      }
      req.image = formImage.trim();
      if (formEntrypoint.trim()) {
        req.entrypoint = formEntrypoint
          .split(/\s+/)
          .map((s) => s.trim())
          .filter(Boolean);
      }
      req.cpu = formCpu.trim() || '500m';
      req.memory = formMemory.trim() || '512Mi';
      req.networkPolicyAction = formNetPolicy;
      req.ports = formPorts.filter((p) => p.port > 0 && p.port <= 65535);
    }

    setCreating(true);
    try {
      const created = await api.createInstance(req);
      setInstances((prev) => [created, ...prev]);
      setCreateOpen(false);
      toast.success('Instance created', `${created.name} scheduled on ${created.nodeName ?? 'node'}`);
    } catch (err) {
      toast.error('Failed to create instance', err instanceof ApiError ? err.message : undefined);
    } finally {
      setCreating(false);
    }
  };

  const handleLifecycle = async (inst: InstanceView, action: 'pause' | 'resume' | 'restart') => {
    setBusyId(inst.id);
    try {
      const updated =
        action === 'pause'
          ? await api.pauseInstance(inst.id)
          : action === 'resume'
            ? await api.resumeInstance(inst.id)
            : await api.restartInstance(inst.id);
      setInstances((prev) => prev.map((x) => (x.id === updated.id ? updated : x)));
      setSelectedInstance((prev) => (prev?.id === updated.id ? updated : prev));
      toast.success(`Instance ${action}d`, updated.name);
    } catch (err) {
      toast.error(`Failed to ${action}`, err instanceof ApiError ? err.message : undefined);
    } finally {
      setBusyId(null);
    }
  };

  const handleDelete = async () => {
    if (!deleteTarget) return;
    setDeleting(true);
    try {
      await api.deleteInstance(deleteTarget.id);
      setInstances((prev) => prev.filter((x) => x.id !== deleteTarget.id));
      if (selectedInstance?.id === deleteTarget.id) setSelectedInstance(null);
      toast.success('Instance deleted', deleteTarget.name);
      setDeleteTarget(null);
    } catch (err) {
      toast.error('Delete failed', err instanceof ApiError ? err.message : undefined);
    } finally {
      setDeleting(false);
    }
  };

  const openSnapshotModal = (inst: InstanceView) => {
    setSnapshotTarget(inst);
    setSnapRepo(`opensandbox-snapshots/${inst.slug}`);
    setSnapTag('');
    setSnapComment('');
    setSnapPause(true);
    setSnapSaveTpl(false);
    setSnapNewTplVer('');
    setSnapResult(null);
  };

  const handleCreateSnapshot = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!snapshotTarget) return;
    setSnapSubmitting(true);
    try {
      const res = await api.snapshotInstance(snapshotTarget.id, {
        repository: snapRepo.trim(),
        tag: snapTag.trim() || undefined,
        comment: snapComment.trim() || undefined,
        pauseContainer: snapPause,
        saveAsTemplateVersion: snapSaveTpl,
        newTemplateVersion: snapNewTplVer.trim() || undefined,
      });
      setSnapResult(res);
      toast.success('Snapshot created', res.imageUri);
    } catch (err) {
      toast.error('Snapshot failed', err instanceof ApiError ? err.message : undefined);
    } finally {
      setSnapSubmitting(false);
    }
  };

  const openOneClickPreview = async (inst: InstanceView, port: number) => {
    try {
      const res = await api.getInstancePreview(inst.id, port);
      window.open(res.url, '_blank', 'noopener,noreferrer');
    } catch (err) {
      toast.error('Preview failed', err instanceof ApiError ? err.message : undefined);
    }
  };

  const stateCounts = useMemo(() => {
    const map: Record<string, number> = { All: instances.length };
    for (const i of instances) {
      map[i.state] = (map[i.state] ?? 0) + 1;
    }
    return map;
  }, [instances]);

  const filtered = useMemo(() => {
    const q = search.trim().toLowerCase();
    return instances.filter((i) => {
      if (stateFilter !== 'All' && i.state !== stateFilter) return false;
      if (!q) return true;
      return (
        i.name.toLowerCase().includes(q) ||
        i.slug.toLowerCase().includes(q) ||
        i.image.toLowerCase().includes(q) ||
        (i.nodeName ?? '').toLowerCase().includes(q) ||
        (i.tenantSlug ?? '').toLowerCase().includes(q)
      );
    });
  }, [instances, search, stateFilter]);

  const regions = useMemo(
    () => Array.from(new Set(nodes.map((n) => n.region).filter(Boolean))),
    [nodes]
  );

  return (
    <div className="space-y-5">
      <PageHeader
        title="Sandbox Instances"
        description="Deploy, inspect, preview, snapshot, and connect interactively to hosted sandboxes."
        actions={
          <>
            <Button variant="secondary" size="sm" onClick={() => void loadData()} loading={loading}>
              <RefreshCw className="h-3.5 w-3.5" />
              Refresh
            </Button>
            <Button variant="primary" size="sm" onClick={openCreateModal}>
              <Plus className="h-3.5 w-3.5" />
              New Instance
            </Button>
          </>
        }
      />

      {/* Filter Bar */}
      <div className="flex flex-col gap-3 md:flex-row md:items-center md:justify-between">
        <div className="flex flex-wrap items-center gap-1.5">
          {Object.entries(stateCounts).map(([state, count]) => (
            <button
              key={state}
              type="button"
              onClick={() => setStateFilter(state)}
              className={cn(
                'rounded-lg border px-2.5 py-1 text-xs font-medium transition-colors cursor-pointer',
                stateFilter === state
                  ? 'border-sky-500/40 bg-sky-500/10 text-sky-700 dark:text-sky-300'
                  : 'border-zinc-200 bg-white text-zinc-600 hover:bg-zinc-50 dark:border-zinc-800 dark:bg-zinc-900 dark:text-zinc-400 dark:hover:bg-zinc-800'
              )}
            >
              {state} <span className="ml-1 opacity-70">{count}</span>
            </button>
          ))}
        </div>

        <div className="flex flex-wrap items-center gap-2">
          {tenants.length > 1 && (
            <Select
              value={tenantFilter}
              onChange={(e) => setTenantFilter(e.target.value)}
              className="w-44 py-1.5 text-xs"
            >
              <option value="">All Tenants</option>
              {tenants.map((t) => (
                <option key={t.id} value={t.id}>
                  {t.name} ({t.slug})
                </option>
              ))}
            </Select>
          )}
          <div className="relative w-64">
            <Search className="pointer-events-none absolute top-2.5 left-3 h-3.5 w-3.5 text-zinc-400" />
            <Input
              value={search}
              onChange={(e) => setSearch(e.target.value)}
              placeholder="Search name, slug, image, node…"
              className="pl-8 py-1.5 text-xs"
            />
          </div>
        </div>
      </div>

      {/* Instances Table */}
      {!loading && filtered.length === 0 ? (
        <EmptyState
          icon={<Box className="h-5 w-5" />}
          title="No sandbox instances found"
          description={
            instances.length === 0
              ? 'Launch your first sandbox from a template or custom Docker image.'
              : 'No instances match the active filters.'
          }
          action={
            instances.length === 0 && (
              <Button variant="primary" size="sm" onClick={openCreateModal}>
                <Plus className="h-3.5 w-3.5" />
                Create Instance
              </Button>
            )
          }
        />
      ) : (
        <Card className="overflow-hidden">
          <div className="overflow-x-auto">
            <table className="w-full text-left text-xs">
              <thead className="border-b border-zinc-200 bg-zinc-50/80 text-[11px] font-medium uppercase tracking-wider text-zinc-500 dark:border-zinc-800 dark:bg-zinc-900/60">
                <tr>
                  <th className="px-4 py-3">Instance</th>
                  <th className="px-4 py-3">State</th>
                  <th className="px-4 py-3">Image &amp; Specs</th>
                  <th className="px-4 py-3">Node</th>
                  <th className="px-4 py-3">Preview</th>
                  <th className="px-4 py-3">Created</th>
                  <th className="px-4 py-3 text-right">Actions</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-zinc-100 dark:divide-zinc-800/70">
                {filtered.map((inst) => {
                  const isRunning = inst.state.toLowerCase() === 'running';
                  const isPaused = inst.state.toLowerCase() === 'paused';
                  const isBusy = busyId === inst.id;

                  return (
                    <tr
                      key={inst.id}
                      className="group transition-colors hover:bg-zinc-50/90 dark:hover:bg-zinc-900/50"
                    >
                      <td className="px-4 py-3">
                        <button
                          type="button"
                          onClick={() => setSelectedInstance(inst)}
                          className="text-left font-medium text-zinc-900 hover:text-sky-600 dark:text-zinc-100 dark:hover:text-sky-400 cursor-pointer"
                        >
                          {inst.name}
                        </button>
                        <div className="mt-0.5 flex items-center gap-1.5 font-mono text-[11px] text-zinc-500">
                          <span>{inst.slug}</span>
                          {inst.tenantSlug && (
                            <span className="rounded bg-zinc-100 px-1 py-0.2 text-[10px] dark:bg-zinc-800">
                              {inst.tenantSlug}
                            </span>
                          )}
                        </div>
                      </td>

                      <td className="px-4 py-3">
                        <Badge tone={getInstanceStateTone(inst.state)} dot pulse={isRunning}>
                          {inst.state}
                        </Badge>
                        {inst.statusMessage && (
                          <div className="mt-1 max-w-[160px] truncate text-[10px] text-zinc-500">
                            {inst.statusMessage}
                          </div>
                        )}
                      </td>

                      <td className="px-4 py-3">
                        <div className="max-w-[220px] truncate font-mono text-zinc-800 dark:text-zinc-200">
                          {inst.image}
                        </div>
                        <div className="mt-0.5 font-mono text-[11px] text-zinc-500">
                          {inst.cpu} · {inst.memory} · {inst.networkPolicyAction}
                        </div>
                      </td>

                      <td className="px-4 py-3">
                        <div className="font-medium text-zinc-800 dark:text-zinc-200">
                          {inst.nodeName || inst.nodeId.slice(0, 8)}
                        </div>
                        <div className="text-[11px] text-zinc-500">{inst.nodeRegion || 'default'}</div>
                      </td>

                      <td className="px-4 py-3">
                        {inst.previews.length > 0 ? (
                          <div className="flex flex-wrap gap-1">
                            {inst.previews.map((p) => (
                              <button
                                key={p.port}
                                type="button"
                                onClick={() => void openOneClickPreview(inst, p.port)}
                                className="inline-flex items-center gap-1 rounded-md border border-sky-500/30 bg-sky-500/10 px-2 py-0.5 font-mono text-[11px] font-medium text-sky-700 transition-colors hover:bg-sky-500/20 dark:text-sky-300 cursor-pointer"
                                title={`Open signed preview on port ${p.port}`}
                              >
                                <ExternalLink className="h-3 w-3" />
                                :{p.port}
                              </button>
                            ))}
                          </div>
                        ) : (
                          <span className="text-zinc-400">—</span>
                        )}
                      </td>

                      <td className="px-4 py-3 whitespace-nowrap text-zinc-500">
                        <div>{formatRelativeTime(inst.createdAt)}</div>
                        <div className="text-[10px] text-zinc-400">
                          {inst.neverExpires
                            ? 'Never expires'
                            : inst.expiresAt
                              ? `Exp ${formatRelativeTime(inst.expiresAt)}`
                              : '—'}
                        </div>
                      </td>

                      <td className="px-4 py-3">
                        <div className="flex items-center justify-end gap-1">
                          <Button
                            size="xs"
                            variant="primary"
                            onClick={() => setSelectedInstance(inst)}
                            title="Open interactive workspace"
                          >
                            <Terminal className="h-3 w-3" />
                            Inspect
                          </Button>
                          {isPaused ? (
                            <Button
                              size="xs"
                              variant="secondary"
                              loading={isBusy}
                              onClick={() => void handleLifecycle(inst, 'resume')}
                              title="Resume"
                            >
                              <Play className="h-3 w-3" />
                            </Button>
                          ) : (
                            <Button
                              size="xs"
                              variant="secondary"
                              loading={isBusy}
                              disabled={!isRunning}
                              onClick={() => void handleLifecycle(inst, 'pause')}
                              title="Pause"
                            >
                              <Pause className="h-3 w-3" />
                            </Button>
                          )}
                          <Button
                            size="xs"
                            variant="secondary"
                            loading={isBusy}
                            onClick={() => void handleLifecycle(inst, 'restart')}
                            title="Restart"
                          >
                            <RotateCw className="h-3 w-3" />
                          </Button>
                          <Button
                            size="xs"
                            variant="secondary"
                            onClick={() => openSnapshotModal(inst)}
                            title="Create Snapshot"
                          >
                            <Camera className="h-3 w-3" />
                          </Button>
                          <Button
                            size="xs"
                            variant="danger"
                            onClick={() => setDeleteTarget(inst)}
                            title="Delete"
                          >
                            <Trash2 className="h-3 w-3" />
                          </Button>
                        </div>
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
        </Card>
      )}

      {/* Interactive Workspace Drawer */}
      <InstanceDetailDrawer
        instance={selectedInstance}
        onClose={() => setSelectedInstance(null)}
        onUpdated={(updated) => {
          setInstances((prev) => prev.map((x) => (x.id === updated.id ? updated : x)));
          setSelectedInstance(updated);
        }}
        onOpenSnapshot={openSnapshotModal}
      />

      {/* Create Instance Modal */}
      <Modal
        open={createOpen}
        onClose={() => setCreateOpen(false)}
        title="Launch Sandbox Instance"
        description="Provision a sandbox from a versioned template or custom container image."
        maxWidth="max-w-2xl"
        footer={
          <>
            <Button variant="secondary" onClick={() => setCreateOpen(false)} disabled={creating}>
              Cancel
            </Button>
            <Button variant="primary" loading={creating} onClick={handleCreate}>
              <Plus className="h-4 w-4" />
              Create Instance
            </Button>
          </>
        }
      >
        <form onSubmit={handleCreate} className="space-y-4">
          {/* Source Toggle */}
          <div className="grid grid-cols-2 gap-1 rounded-xl bg-zinc-100 p-1 dark:bg-zinc-950">
            <button
              type="button"
              onClick={() => setCreateMode('template')}
              className={cn(
                'flex items-center justify-center gap-1.5 rounded-lg py-2 text-xs font-medium transition-colors cursor-pointer',
                createMode === 'template'
                  ? 'bg-white text-zinc-900 shadow-xs dark:bg-zinc-800 dark:text-zinc-100'
                  : 'text-zinc-500 hover:text-zinc-800 dark:text-zinc-400'
              )}
            >
              <Layers className="h-3.5 w-3.5" />
              From Template
            </button>
            <button
              type="button"
              onClick={() => setCreateMode('image')}
              className={cn(
                'flex items-center justify-center gap-1.5 rounded-lg py-2 text-xs font-medium transition-colors cursor-pointer',
                createMode === 'image'
                  ? 'bg-white text-zinc-900 shadow-xs dark:bg-zinc-800 dark:text-zinc-100'
                  : 'text-zinc-500 hover:text-zinc-800 dark:text-zinc-400'
              )}
            >
              <Box className="h-3.5 w-3.5" />
              Custom Image
            </button>
          </div>

          <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
            <Field label="Instance Name" required>
              <Input
                value={formName}
                onChange={(e) => setFormName(e.target.value)}
                placeholder="e.g. dev-workspace-01"
              />
            </Field>
            <Field label="Slug (optional)" hint="Lowercase URL-safe subdomain identifier">
              <Input
                value={formSlug}
                onChange={(e) => setFormSlug(e.target.value)}
                placeholder="auto-generated if empty"
                className="font-mono text-xs"
              />
            </Field>
          </div>

          {tenants.length > 1 && (
            <Field label="Tenant">
              <Select value={formTenantId} onChange={(e) => setFormTenantId(e.target.value)}>
                {tenants.map((t) => (
                  <option key={t.id} value={t.id}>
                    {t.name} ({t.slug})
                  </option>
                ))}
              </Select>
            </Field>
          )}

          {createMode === 'template' ? (
            <div className="space-y-4 rounded-xl border border-zinc-200 bg-zinc-50/70 p-4 dark:border-zinc-800 dark:bg-zinc-950/50">
              <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                <Field label="Template" required>
                  <Select
                    value={formTemplateId}
                    onChange={(e) => handleSelectTemplate(e.target.value)}
                  >
                    <option value="">Select a template…</option>
                    {templates.map((t) => (
                      <option key={t.id} value={t.id}>
                        {t.name} ({t.slug})
                      </option>
                    ))}
                  </Select>
                </Field>
                <Field label="Version">
                  <Select
                    value={formTemplateVersion}
                    onChange={(e) => handleSelectTemplateVersion(e.target.value)}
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

              {selectedVersion && selectedVersion.parameters.length > 0 && (
                <div className="space-y-3 border-t border-zinc-200 pt-3 dark:border-zinc-800">
                  <div className="text-xs font-semibold text-zinc-700 dark:text-zinc-300">
                    Template Parameters
                  </div>
                  <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                    {selectedVersion.parameters.map((param) => (
                      <Field
                        key={param.name}
                        label={param.label || param.name}
                        required={param.required}
                        hint={param.isSecret ? 'Encrypted at rest' : param.name}
                      >
                        {param.allowedValues && param.allowedValues.length > 0 ? (
                          <Select
                            value={formParamValues[param.name] ?? ''}
                            onChange={(e) =>
                              setFormParamValues((prev) => ({
                                ...prev,
                                [param.name]: e.target.value,
                              }))
                            }
                          >
                            <option value="">Select…</option>
                            {param.allowedValues.map((val) => (
                              <option key={val} value={val}>
                                {val}
                              </option>
                            ))}
                          </Select>
                        ) : (
                          <Input
                            type={param.isSecret ? 'password' : 'text'}
                            value={formParamValues[param.name] ?? ''}
                            onChange={(e) =>
                              setFormParamValues((prev) => ({
                                ...prev,
                                [param.name]: e.target.value,
                              }))
                            }
                            placeholder={param.defaultValue ?? ''}
                          />
                        )}
                      </Field>
                    ))}
                  </div>
                </div>
              )}
            </div>
          ) : (
            <div className="space-y-4 rounded-xl border border-zinc-200 bg-zinc-50/70 p-4 dark:border-zinc-800 dark:bg-zinc-950/50">
              <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                <Field label="Container Image" required>
                  <Input
                    value={formImage}
                    onChange={(e) => setFormImage(e.target.value)}
                    placeholder="nginx:alpine or node:22-alpine"
                    className="font-mono text-xs"
                  />
                </Field>
                <Field label="Entrypoint (optional)" hint="Space-separated command tokens">
                  <Input
                    value={formEntrypoint}
                    onChange={(e) => setFormEntrypoint(e.target.value)}
                    placeholder="/bin/sh -c ..."
                    className="font-mono text-xs"
                  />
                </Field>
              </div>

              <div className="space-y-2">
                <div className="flex items-center justify-between">
                  <span className="text-xs font-medium text-zinc-700 dark:text-zinc-300">
                    Exposed Preview Ports
                  </span>
                  <Button
                    size="xs"
                    variant="secondary"
                    onClick={() =>
                      setFormPorts((prev) => [
                        ...prev,
                        { name: 'app', port: 3000, protocol: 'http', publicPreview: true },
                      ])
                    }
                  >
                    <Plus className="h-3 w-3" />
                    Add Port
                  </Button>
                </div>
                {formPorts.map((p, idx) => (
                  <div key={idx} className="grid grid-cols-12 gap-2">
                    <Input
                      className="col-span-4 text-xs"
                      value={p.name}
                      onChange={(e) =>
                        setFormPorts((prev) =>
                          prev.map((x, i) => (i === idx ? { ...x, name: e.target.value } : x))
                        )
                      }
                      placeholder="name"
                    />
                    <Input
                      type="number"
                      className="col-span-3 font-mono text-xs"
                      value={p.port}
                      onChange={(e) =>
                        setFormPorts((prev) =>
                          prev.map((x, i) =>
                            i === idx ? { ...x, port: Number.parseInt(e.target.value, 10) || 0 } : x
                          )
                        )
                      }
                      placeholder="80"
                    />
                    <Select
                      className="col-span-3 text-xs"
                      value={p.protocol}
                      onChange={(e) =>
                        setFormPorts((prev) =>
                          prev.map((x, i) => (i === idx ? { ...x, protocol: e.target.value } : x))
                        )
                      }
                    >
                      <option value="http">http</option>
                      <option value="https">https</option>
                      <option value="tcp">tcp</option>
                    </Select>
                    <Button
                      size="xs"
                      variant="ghost"
                      className="col-span-2"
                      onClick={() => setFormPorts((prev) => prev.filter((_, i) => i !== idx))}
                    >
                      <Trash2 className="h-3.5 w-3.5 text-rose-500" />
                    </Button>
                  </div>
                ))}
              </div>
            </div>
          )}

          {/* Resource & Scheduling Overrides */}
          <div className="grid grid-cols-2 gap-3 sm:grid-cols-4">
            <Field label="CPU" hint="e.g. 500m, 2">
              <Input
                value={formCpu}
                onChange={(e) => setFormCpu(e.target.value)}
                className="font-mono text-xs"
              />
            </Field>
            <Field label="Memory" hint="e.g. 512Mi, 2Gi">
              <Input
                value={formMemory}
                onChange={(e) => setFormMemory(e.target.value)}
                className="font-mono text-xs"
              />
            </Field>
            <Field label="TTL (seconds)">
              <Input
                type="number"
                value={formTimeout}
                onChange={(e) => setFormTimeout(e.target.value)}
                disabled={formNeverExpires}
                className="font-mono text-xs"
              />
            </Field>
            <Field label="Network Policy">
              <Select value={formNetPolicy} onChange={(e) => setFormNetPolicy(e.target.value)}>
                <option value="Allow">Allow</option>
                <option value="Internal">Internal</option>
                <option value="Deny">Deny</option>
              </Select>
            </Field>
          </div>

          <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
            <Field label="Preferred Region">
              <Input
                list="regions-datalist"
                value={formRegion}
                onChange={(e) => setFormRegion(e.target.value)}
                placeholder="Any region"
              />
              <datalist id="regions-datalist">
                {regions.map((r) => (
                  <option key={r} value={r} />
                ))}
              </datalist>
            </Field>
            <Field label="Preferred Node (optional)">
              <Select value={formNodeId} onChange={(e) => setFormNodeId(e.target.value)}>
                <option value="">Auto-schedule (best fit)</option>
                {nodes.map((n) => (
                  <option key={n.id} value={n.id}>
                    {n.name} ({n.region} · {n.healthStatus})
                  </option>
                ))}
              </Select>
            </Field>
          </div>

          <label className="inline-flex items-center gap-2 text-xs text-zinc-700 dark:text-zinc-300 cursor-pointer">
            <input
              type="checkbox"
              checked={formNeverExpires}
              onChange={(e) => setFormNeverExpires(e.target.checked)}
              className="rounded border-zinc-400 text-sky-500"
            />
            Never expires (requires tenant permission)
          </label>

          {/* Extra Env */}
          <div className="space-y-2">
            <div className="flex items-center justify-between">
              <span className="text-xs font-medium text-zinc-700 dark:text-zinc-300">
                Environment Overrides
              </span>
              <Button
                size="xs"
                variant="secondary"
                onClick={() => setFormEnvRows((prev) => [...prev, { key: '', value: '' }])}
              >
                <Plus className="h-3 w-3" />
                Add Env
              </Button>
            </div>
            {formEnvRows.map((row, idx) => (
              <div key={idx} className="flex items-center gap-2">
                <Input
                  value={row.key}
                  onChange={(e) =>
                    setFormEnvRows((prev) =>
                      prev.map((x, i) => (i === idx ? { ...x, key: e.target.value } : x))
                    )
                  }
                  placeholder="KEY"
                  className="font-mono text-xs"
                />
                <Input
                  value={row.value}
                  onChange={(e) =>
                    setFormEnvRows((prev) =>
                      prev.map((x, i) => (i === idx ? { ...x, value: e.target.value } : x))
                    )
                  }
                  placeholder="value"
                  className="font-mono text-xs"
                />
                <Button
                  size="xs"
                  variant="ghost"
                  onClick={() => setFormEnvRows((prev) => prev.filter((_, i) => i !== idx))}
                >
                  <Trash2 className="h-3.5 w-3.5 text-rose-500" />
                </Button>
              </div>
            ))}
          </div>
        </form>
      </Modal>

      {/* Snapshot Modal */}
      <Modal
        open={Boolean(snapshotTarget)}
        onClose={() => setSnapshotTarget(null)}
        title={`Create Snapshot${snapshotTarget ? ` — ${snapshotTarget.name}` : ''}`}
        description="Commit the running container filesystem as a reusable Docker image."
        maxWidth="max-w-lg"
        footer={
          snapResult ? (
            <Button variant="primary" onClick={() => setSnapshotTarget(null)}>
              Done
            </Button>
          ) : (
            <>
              <Button
                variant="secondary"
                onClick={() => setSnapshotTarget(null)}
                disabled={snapSubmitting}
              >
                Cancel
              </Button>
              <Button variant="primary" loading={snapSubmitting} onClick={handleCreateSnapshot}>
                <Camera className="h-4 w-4" />
                Commit Snapshot
              </Button>
            </>
          )
        }
      >
        {snapResult ? (
          <div className="space-y-3 rounded-xl border border-emerald-500/30 bg-emerald-500/10 p-4 text-xs">
            <div className="font-semibold text-emerald-700 dark:text-emerald-300">
              Snapshot image created successfully
            </div>
            <div className="space-y-1.5 font-mono">
              <div className="flex items-center justify-between gap-2 rounded-lg bg-white/80 px-3 py-2 dark:bg-zinc-950/80">
                <span className="truncate">{snapResult.imageUri}</span>
                <CopyButton value={snapResult.imageUri} label="Copy URI" />
              </div>
              <div className="text-[11px] text-zinc-600 dark:text-zinc-400">
                Image ID: {snapResult.imageId}
              </div>
              {snapResult.templateVersionId && (
                <div className="text-[11px] text-emerald-700 dark:text-emerald-300">
                  Saved as new template version ({snapResult.templateVersionId})
                </div>
              )}
            </div>
          </div>
        ) : (
          <form onSubmit={handleCreateSnapshot} className="space-y-4">
            <div className="grid grid-cols-1 gap-3 sm:grid-cols-3">
              <Field label="Repository" className="sm:col-span-2">
                <Input
                  value={snapRepo}
                  onChange={(e) => setSnapRepo(e.target.value)}
                  className="font-mono text-xs"
                  placeholder="opensandbox-snapshots/my-app"
                />
              </Field>
              <Field label="Tag (optional)">
                <Input
                  value={snapTag}
                  onChange={(e) => setSnapTag(e.target.value)}
                  className="font-mono text-xs"
                  placeholder="auto timestamp"
                />
              </Field>
            </div>
            <Field label="Commit Comment">
              <Input
                value={snapComment}
                onChange={(e) => setSnapComment(e.target.value)}
                placeholder="Installed dependencies and verified config"
              />
            </Field>
            <label className="flex items-center gap-2 text-xs text-zinc-700 dark:text-zinc-300 cursor-pointer">
              <input
                type="checkbox"
                checked={snapPause}
                onChange={(e) => setSnapPause(e.target.checked)}
                className="rounded border-zinc-400 text-sky-500"
              />
              Pause container during commit (recommended for filesystem consistency)
            </label>
            {snapshotTarget?.templateId && (
              <div className="space-y-2 rounded-lg border border-zinc-200 p-3 dark:border-zinc-800">
                <label className="flex items-center gap-2 text-xs font-medium text-zinc-700 dark:text-zinc-300 cursor-pointer">
                  <input
                    type="checkbox"
                    checked={snapSaveTpl}
                    onChange={(e) => setSnapSaveTpl(e.target.checked)}
                    className="rounded border-zinc-400 text-sky-500"
                  />
                  Publish snapshot as a new version on source template
                </label>
                {snapSaveTpl && (
                  <Input
                    value={snapNewTplVer}
                    onChange={(e) => setSnapNewTplVer(e.target.value)}
                    placeholder="New version name (e.g. v2-warm)"
                    className="font-mono text-xs"
                  />
                )}
              </div>
            )}
          </form>
        )}
      </Modal>

      <ConfirmDialog
        open={Boolean(deleteTarget)}
        onClose={() => setDeleteTarget(null)}
        onConfirm={() => void handleDelete()}
        loading={deleting}
        title="Delete Sandbox Instance"
        description={`Permanently delete "${deleteTarget?.name}" (${deleteTarget?.slug}) and reclaim its container and node quota?`}
        confirmLabel="Delete Instance"
      />
    </div>
  );
}
