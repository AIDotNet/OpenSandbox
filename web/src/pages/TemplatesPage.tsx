import React, { useCallback, useEffect, useState } from 'react';
import {
  FileCode2,
  Globe,
  Layers,
  Lock,
  Plus,
  RefreshCw,
  Rocket,
  Tag,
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
  Select,
  Textarea,
} from '@/components/ui';
import { formatRelativeTime } from '@/lib/format';
import type {
  TemplateFileSpec,
  TemplateParameterSpec,
  TemplatePortSpec,
  TemplateView,
  TenantView,
} from '@/types/api';

interface KVRow {
  key: string;
  value: string;
}

export function TemplatesPage({
  onDeployTemplate,
}: {
  onDeployTemplate: (templateId: string) => void;
}) {
  const toast = useToast();
  const [templates, setTemplates] = useState<TemplateView[]>([]);
  const [tenants, setTenants] = useState<TenantView[]>([]);
  const [loading, setLoading] = useState(true);

  // Create template modal
  const [createOpen, setCreateOpen] = useState(false);
  const [tplSlug, setTplSlug] = useState('');
  const [tplName, setTplName] = useState('');
  const [tplDesc, setTplDesc] = useState('');
  const [tplTenantId, setTplTenantId] = useState('');
  const [tplEnabled, setTplEnabled] = useState(true);
  const [creatingTpl, setCreatingTpl] = useState(false);

  // Publish version modal
  const [versionTarget, setVersionTarget] = useState<TemplateView | null>(null);
  const [verName, setVerName] = useState('v1');
  const [verImage, setVerImage] = useState('nginx:alpine');
  const [verEntrypoint, setVerEntrypoint] = useState('');
  const [verCpu, setVerCpu] = useState('500m');
  const [verMemory, setVerMemory] = useState('512Mi');
  const [verTimeout, setVerTimeout] = useState('3600');
  const [verNetPolicy, setVerNetPolicy] = useState('Allow');
  const [verWorkspacePath, setVerWorkspacePath] = useState('');
  const [verAllowNeverExpires, setVerAllowNeverExpires] = useState(false);
  const [verSetAsCurrent, setVerSetAsCurrent] = useState(true);
  const [verPorts, setVerPorts] = useState<TemplatePortSpec[]>([
    { name: 'web', port: 80, protocol: 'http', publicPreview: true },
  ]);
  const [verParams, setVerParams] = useState<
    Array<TemplateParameterSpec & { allowedValuesText: string }>
  >([]);
  const [verEnvRows, setVerEnvRows] = useState<KVRow[]>([]);
  const [verFiles, setVerFiles] = useState<TemplateFileSpec[]>([]);
  const [verNodeSelector, setVerNodeSelector] = useState<KVRow[]>([]);
  const [publishingVer, setPublishingVer] = useState(false);

  // Delete confirm
  const [deleteTarget, setDeleteTarget] = useState<TemplateView | null>(null);
  const [deleting, setDeleting] = useState(false);

  const loadData = useCallback(async () => {
    setLoading(true);
    const [tplRes, tenRes] = await Promise.allSettled([api.listTemplates(), api.listTenants()]);
    if (tplRes.status === 'fulfilled') {
      setTemplates(tplRes.value);
    } else {
      toast.error(
        'Failed to load templates',
        tplRes.reason instanceof ApiError ? tplRes.reason.message : undefined
      );
    }
    if (tenRes.status === 'fulfilled') setTenants(tenRes.value);
    setLoading(false);
  }, [toast]);

  useEffect(() => {
    void loadData();
  }, [loadData]);

  const handleCreateTemplate = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!tplSlug.trim() || !tplName.trim()) {
      toast.error('Slug and name are required');
      return;
    }
    setCreatingTpl(true);
    try {
      const created = await api.createTemplate({
        slug: tplSlug.trim(),
        name: tplName.trim(),
        description: tplDesc.trim() || undefined,
        tenantId: tplTenantId || null,
        isEnabled: tplEnabled,
      });
      setTemplates((prev) => [...prev, created]);
      setCreateOpen(false);
      setTplSlug('');
      setTplName('');
      setTplDesc('');
      toast.success('Template created', `${created.name} (${created.slug})`);
      openPublishVersionModal(created);
    } catch (err) {
      toast.error('Failed to create template', err instanceof ApiError ? err.message : undefined);
    } finally {
      setCreatingTpl(false);
    }
  };

  const openPublishVersionModal = (tpl: TemplateView) => {
    setVersionTarget(tpl);
    const latest = tpl.versions.find((v) => v.id === tpl.currentVersionId) ?? tpl.versions[0];
    setVerName(`v${tpl.versions.length + 1}`);
    setVerImage(latest?.image ?? 'nginx:alpine');
    setVerEntrypoint(latest?.entrypoint?.join(' ') ?? '');
    setVerCpu(latest?.defaultCpu ?? '500m');
    setVerMemory(latest?.defaultMemory ?? '512Mi');
    setVerTimeout(String(latest?.defaultTimeoutSeconds ?? 3600));
    setVerNetPolicy(latest?.networkPolicyAction ?? 'Allow');
    setVerWorkspacePath(latest?.workspaceMountPath ?? '');
    setVerAllowNeverExpires(latest?.allowNeverExpires ?? false);
    setVerSetAsCurrent(true);
    setVerPorts(
      latest?.ports?.length
        ? latest.ports.map((p) => ({ ...p }))
        : [{ name: 'web', port: 80, protocol: 'http', publicPreview: true }]
    );
    setVerParams(
      (latest?.parameters ?? []).map((p) => ({
        ...p,
        allowedValuesText: (p.allowedValues ?? []).join(', '),
      }))
    );
    setVerEnvRows(
      Object.entries(latest?.envTemplates ?? {}).map(([key, value]) => ({ key, value }))
    );
    setVerFiles((latest?.fileTemplates ?? []).map((f) => ({ ...f })));
    setVerNodeSelector(
      Object.entries(latest?.nodeSelector ?? {}).map(([key, value]) => ({ key, value }))
    );
  };

  const handlePublishVersion = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!versionTarget) return;
    if (!verName.trim() || !verImage.trim()) {
      toast.error('Version name and container image are required');
      return;
    }

    const envTemplates: Record<string, string> = {};
    for (const r of verEnvRows) {
      if (r.key.trim()) envTemplates[r.key.trim()] = r.value;
    }
    const nodeSelector: Record<string, string> = {};
    for (const r of verNodeSelector) {
      if (r.key.trim()) nodeSelector[r.key.trim()] = r.value;
    }

    setPublishingVer(true);
    try {
      await api.createTemplateVersion(versionTarget.id, {
        version: verName.trim(),
        image: verImage.trim(),
        entrypoint: verEntrypoint.trim()
          ? verEntrypoint
              .split(/\s+/)
              .map((s) => s.trim())
              .filter(Boolean)
          : undefined,
        defaultCpu: verCpu.trim() || '500m',
        defaultMemory: verMemory.trim() || '512Mi',
        defaultTimeoutSeconds: Number.parseInt(verTimeout, 10) || 3600,
        allowNeverExpires: verAllowNeverExpires,
        networkPolicyAction: verNetPolicy,
        workspaceMountPath: verWorkspacePath.trim() || null,
        setAsCurrent: verSetAsCurrent,
        ports: verPorts.filter((p) => p.port > 0 && p.port <= 65535),
        parameters: verParams
          .filter((p) => p.name.trim())
          .map(({ allowedValuesText, ...rest }) => ({
            ...rest,
            name: rest.name.trim(),
            allowedValues: allowedValuesText.trim()
              ? allowedValuesText
                  .split(',')
                  .map((x) => x.trim())
                  .filter(Boolean)
              : undefined,
          })),
        envTemplates,
        fileTemplates: verFiles.filter((f) => f.path.trim()),
        nodeSelector,
      });
      toast.success('Version published', `${versionTarget.slug}@${verName.trim()}`);
      setVersionTarget(null);
      await loadData();
    } catch (err) {
      toast.error('Publish failed', err instanceof ApiError ? err.message : undefined);
    } finally {
      setPublishingVer(false);
    }
  };

  const handleDeleteTemplate = async () => {
    if (!deleteTarget) return;
    setDeleting(true);
    try {
      await api.deleteTemplate(deleteTarget.id);
      setTemplates((prev) => prev.filter((x) => x.id !== deleteTarget.id));
      toast.success('Template deleted', deleteTarget.slug);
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
        title="App Templates"
        description="Declarative, versioned sandbox blueprints with parameters, file injection, and preview ports."
        actions={
          <>
            <Button variant="secondary" size="sm" onClick={() => void loadData()} loading={loading}>
              <RefreshCw className="h-3.5 w-3.5" />
              Refresh
            </Button>
            <Button variant="primary" size="sm" onClick={() => setCreateOpen(true)}>
              <Plus className="h-3.5 w-3.5" />
              New Template
            </Button>
          </>
        }
      />

      {!loading && templates.length === 0 ? (
        <EmptyState
          icon={<FileCode2 className="h-5 w-5" />}
          title="No templates found"
          description="Create a reusable template to standardize images, ports, secrets, and config files."
          action={
            <Button variant="primary" size="sm" onClick={() => setCreateOpen(true)}>
              <Plus className="h-3.5 w-3.5" />
              Create Template
            </Button>
          }
        />
      ) : (
        <div className="grid grid-cols-1 gap-4 xl:grid-cols-2">
          {templates.map((tpl) => {
            const current =
              tpl.versions.find((v) => v.id === tpl.currentVersionId) ?? tpl.versions[0];
            return (
              <Card key={tpl.id} className="flex flex-col justify-between p-5">
                <div className="space-y-3">
                  <div className="flex items-start justify-between gap-3">
                    <div className="min-w-0">
                      <div className="flex flex-wrap items-center gap-2">
                        <h3 className="truncate text-sm font-semibold text-zinc-900 dark:text-zinc-100">
                          {tpl.name}
                        </h3>
                        <Badge tone={tpl.isGlobal ? 'sky' : 'violet'}>
                          {tpl.isGlobal ? (
                            <>
                              <Globe className="h-3 w-3" /> Global
                            </>
                          ) : (
                            <>
                              <Lock className="h-3 w-3" /> Tenant
                            </>
                          )}
                        </Badge>
                        {!tpl.isEnabled && <Badge tone="zinc">Disabled</Badge>}
                      </div>
                      <div className="mt-0.5 font-mono text-xs text-zinc-500">{tpl.slug}</div>
                    </div>

                    <div className="flex items-center gap-1">
                      <Button
                        size="xs"
                        variant="primary"
                        disabled={tpl.versions.length === 0}
                        onClick={() => onDeployTemplate(tpl.id)}
                      >
                        <Rocket className="h-3 w-3" />
                        Deploy
                      </Button>
                      <Button
                        size="xs"
                        variant="secondary"
                        onClick={() => openPublishVersionModal(tpl)}
                      >
                        <Tag className="h-3 w-3" />
                        New Version
                      </Button>
                      <Button
                        size="xs"
                        variant="ghost"
                        onClick={() => setDeleteTarget(tpl)}
                        title="Delete template"
                      >
                        <Trash2 className="h-3.5 w-3.5 text-rose-500" />
                      </Button>
                    </div>
                  </div>

                  {tpl.description && (
                    <p className="text-xs leading-relaxed text-zinc-600 dark:text-zinc-400">
                      {tpl.description}
                    </p>
                  )}

                  {current ? (
                    <div className="space-y-2.5 rounded-xl border border-zinc-200/80 bg-zinc-50/70 p-3.5 text-xs dark:border-zinc-800 dark:bg-zinc-950/60">
                      <div className="flex flex-wrap items-center justify-between gap-2">
                        <div className="flex items-center gap-2">
                          <Badge tone="emerald">{current.version} (current)</Badge>
                          <span className="font-mono text-zinc-800 dark:text-zinc-200">
                            {current.image}
                          </span>
                        </div>
                        <span className="font-mono text-[11px] text-zinc-500">
                          {current.defaultCpu} · {current.defaultMemory} · {current.networkPolicyAction}
                        </span>
                      </div>

                      <div className="flex flex-wrap gap-1.5 text-[11px]">
                        {current.ports.map((p) => (
                          <Badge key={p.port} tone="zinc">
                            port:{p.port} ({p.name})
                          </Badge>
                        ))}
                        {current.parameters.map((param) => (
                          <Badge key={param.name} tone={param.isSecret ? 'amber' : 'zinc'}>
                            {param.name}
                            {param.required ? '*' : ''}
                          </Badge>
                        ))}
                        {current.fileTemplates.length > 0 && (
                          <Badge tone="zinc">{current.fileTemplates.length} file template(s)</Badge>
                        )}
                        {Object.entries(current.nodeSelector).map(([k, v]) => (
                          <Badge key={k} tone="violet">
                            {k}={v}
                          </Badge>
                        ))}
                      </div>
                    </div>
                  ) : (
                    <div className="rounded-lg border border-dashed border-zinc-300 p-3 text-center text-xs text-zinc-500 dark:border-zinc-800">
                      No versions published yet. Click <strong>New Version</strong> to publish v1.
                    </div>
                  )}
                </div>

                {/* Version History Strip */}
                <div className="mt-4 flex flex-wrap items-center justify-between gap-2 border-t border-zinc-200/80 pt-3 text-[11px] text-zinc-500 dark:border-zinc-800/80">
                  <div className="flex flex-wrap items-center gap-1.5">
                    <Layers className="h-3.5 w-3.5 text-zinc-400" />
                    <span>{tpl.versions.length} version(s):</span>
                    {tpl.versions.slice(0, 5).map((v) => (
                      <span
                        key={v.id}
                        className="rounded bg-zinc-100 px-1.5 py-0.5 font-mono text-[10px] text-zinc-700 dark:bg-zinc-800 dark:text-zinc-300"
                      >
                        {v.version}
                      </span>
                    ))}
                  </div>
                  <span>Updated {formatRelativeTime(tpl.updatedAt)}</span>
                </div>
              </Card>
            );
          })}
        </div>
      )}

      {/* Create Template Modal */}
      <Modal
        open={createOpen}
        onClose={() => setCreateOpen(false)}
        title="Create App Template"
        description="Register a new template container; you can publish v1 right after."
        footer={
          <>
            <Button variant="secondary" onClick={() => setCreateOpen(false)} disabled={creatingTpl}>
              Cancel
            </Button>
            <Button variant="primary" loading={creatingTpl} onClick={handleCreateTemplate}>
              Create Template
            </Button>
          </>
        }
      >
        <form onSubmit={handleCreateTemplate} className="space-y-4">
          <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
            <Field label="Slug" required hint="Lowercase unique identifier">
              <Input
                value={tplSlug}
                onChange={(e) => setTplSlug(e.target.value)}
                placeholder="nodejs-devbox"
                className="font-mono text-xs"
              />
            </Field>
            <Field label="Display Name" required>
              <Input
                value={tplName}
                onChange={(e) => setTplName(e.target.value)}
                placeholder="Node.js 22 Dev Workspace"
              />
            </Field>
          </div>
          <Field label="Description">
            <Textarea
              rows={2}
              value={tplDesc}
              onChange={(e) => setTplDesc(e.target.value)}
              placeholder="Preconfigured Node.js workspace with Vite preview routing..."
            />
          </Field>
          <Field label="Scope (Global or Tenant-private)">
            <Select value={tplTenantId} onChange={(e) => setTplTenantId(e.target.value)}>
              <option value="">Platform-wide (Global)</option>
              {tenants.map((t) => (
                <option key={t.id} value={t.id}>
                  Tenant: {t.name} ({t.slug})
                </option>
              ))}
            </Select>
          </Field>
          <label className="inline-flex items-center gap-2 text-xs text-zinc-700 dark:text-zinc-300 cursor-pointer">
            <input
              type="checkbox"
              checked={tplEnabled}
              onChange={(e) => setTplEnabled(e.target.checked)}
              className="rounded border-zinc-400 text-sky-500"
            />
            Enabled for deployment
          </label>
        </form>
      </Modal>

      {/* Publish Template Version Modal */}
      <Modal
        open={Boolean(versionTarget)}
        onClose={() => setVersionTarget(null)}
        title={`Publish Version — ${versionTarget?.name ?? ''}`}
        description="Configure runtime image, ports, parameters, env templates, file injection, and node selector."
        maxWidth="max-w-3xl"
        footer={
          <>
            <Button
              variant="secondary"
              onClick={() => setVersionTarget(null)}
              disabled={publishingVer}
            >
              Cancel
            </Button>
            <Button variant="primary" loading={publishingVer} onClick={handlePublishVersion}>
              Publish Version
            </Button>
          </>
        }
      >
        <form onSubmit={handlePublishVersion} className="space-y-5">
          <div className="grid grid-cols-1 gap-3 sm:grid-cols-3">
            <Field label="Version Tag" required>
              <Input
                value={verName}
                onChange={(e) => setVerName(e.target.value)}
                placeholder="v1"
                className="font-mono text-xs"
              />
            </Field>
            <Field label="Container Image" required className="sm:col-span-2">
              <Input
                value={verImage}
                onChange={(e) => setVerImage(e.target.value)}
                placeholder="nginx:alpine"
                className="font-mono text-xs"
              />
            </Field>
          </div>

          <div className="grid grid-cols-2 gap-3 sm:grid-cols-4">
            <Field label="Default CPU">
              <Input
                value={verCpu}
                onChange={(e) => setVerCpu(e.target.value)}
                className="font-mono text-xs"
              />
            </Field>
            <Field label="Default Memory">
              <Input
                value={verMemory}
                onChange={(e) => setVerMemory(e.target.value)}
                className="font-mono text-xs"
              />
            </Field>
            <Field label="Default TTL (s)">
              <Input
                type="number"
                value={verTimeout}
                onChange={(e) => setVerTimeout(e.target.value)}
                className="font-mono text-xs"
              />
            </Field>
            <Field label="Network Policy">
              <Select value={verNetPolicy} onChange={(e) => setVerNetPolicy(e.target.value)}>
                <option value="Allow">Allow</option>
                <option value="Internal">Internal</option>
                <option value="Deny">Deny</option>
              </Select>
            </Field>
          </div>

          <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
            <Field label="Entrypoint (optional)" hint="Space-separated tokens">
              <Input
                value={verEntrypoint}
                onChange={(e) => setVerEntrypoint(e.target.value)}
                placeholder="/bin/sh -c ..."
                className="font-mono text-xs"
              />
            </Field>
            <Field label="Workspace Mount Path (optional)">
              <Input
                value={verWorkspacePath}
                onChange={(e) => setVerWorkspacePath(e.target.value)}
                placeholder="/workspace"
                className="font-mono text-xs"
              />
            </Field>
          </div>

          <div className="flex flex-wrap gap-5">
            <label className="inline-flex items-center gap-2 text-xs text-zinc-700 dark:text-zinc-300 cursor-pointer">
              <input
                type="checkbox"
                checked={verSetAsCurrent}
                onChange={(e) => setVerSetAsCurrent(e.target.checked)}
                className="rounded border-zinc-400 text-sky-500"
              />
              Set as current default version
            </label>
            <label className="inline-flex items-center gap-2 text-xs text-zinc-700 dark:text-zinc-300 cursor-pointer">
              <input
                type="checkbox"
                checked={verAllowNeverExpires}
                onChange={(e) => setVerAllowNeverExpires(e.target.checked)}
                className="rounded border-zinc-400 text-sky-500"
              />
              Allow NeverExpires
            </label>
          </div>

          {/* Ports */}
          <div className="space-y-2 border-t border-zinc-200 pt-3 dark:border-zinc-800">
            <div className="flex items-center justify-between">
              <span className="text-xs font-semibold text-zinc-700 dark:text-zinc-300">Ports</span>
              <Button
                size="xs"
                variant="secondary"
                onClick={() =>
                  setVerPorts((prev) => [
                    ...prev,
                    { name: 'http', port: 3000, protocol: 'http', publicPreview: true },
                  ])
                }
              >
                <Plus className="h-3 w-3" /> Add Port
              </Button>
            </div>
            {verPorts.map((p, idx) => (
              <div key={idx} className="grid grid-cols-12 items-center gap-2">
                <Input
                  className="col-span-4 text-xs"
                  value={p.name}
                  onChange={(e) =>
                    setVerPorts((prev) =>
                      prev.map((x, i) => (i === idx ? { ...x, name: e.target.value } : x))
                    )
                  }
                  placeholder="web"
                />
                <Input
                  type="number"
                  className="col-span-3 font-mono text-xs"
                  value={p.port}
                  onChange={(e) =>
                    setVerPorts((prev) =>
                      prev.map((x, i) =>
                        i === idx ? { ...x, port: Number.parseInt(e.target.value, 10) || 0 } : x
                      )
                    )
                  }
                />
                <Select
                  className="col-span-3 text-xs"
                  value={p.protocol}
                  onChange={(e) =>
                    setVerPorts((prev) =>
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
                  onClick={() => setVerPorts((prev) => prev.filter((_, i) => i !== idx))}
                >
                  <Trash2 className="h-3.5 w-3.5 text-rose-500" />
                </Button>
              </div>
            ))}
          </div>

          {/* Parameters */}
          <div className="space-y-2 border-t border-zinc-200 pt-3 dark:border-zinc-800">
            <div className="flex items-center justify-between">
              <span className="text-xs font-semibold text-zinc-700 dark:text-zinc-300">
                Parameters (use {'{{PARAM_NAME}}'} in env &amp; files)
              </span>
              <Button
                size="xs"
                variant="secondary"
                onClick={() =>
                  setVerParams((prev) => [
                    ...prev,
                    {
                      name: '',
                      label: '',
                      required: false,
                      defaultValue: '',
                      isSecret: false,
                      allowedValuesText: '',
                    },
                  ])
                }
              >
                <Plus className="h-3 w-3" /> Add Parameter
              </Button>
            </div>
            {verParams.map((param, idx) => (
              <div
                key={idx}
                className="space-y-2 rounded-lg border border-zinc-200 bg-zinc-50/70 p-3 dark:border-zinc-800 dark:bg-zinc-950/50"
              >
                <div className="grid grid-cols-1 gap-2 sm:grid-cols-3">
                  <Input
                    value={param.name}
                    onChange={(e) =>
                      setVerParams((prev) =>
                        prev.map((x, i) => (i === idx ? { ...x, name: e.target.value } : x))
                      )
                    }
                    placeholder="PARAM_NAME"
                    className="font-mono text-xs"
                  />
                  <Input
                    value={param.label ?? ''}
                    onChange={(e) =>
                      setVerParams((prev) =>
                        prev.map((x, i) => (i === idx ? { ...x, label: e.target.value } : x))
                      )
                    }
                    placeholder="Display Label"
                    className="text-xs"
                  />
                  <Input
                    value={param.defaultValue ?? ''}
                    onChange={(e) =>
                      setVerParams((prev) =>
                        prev.map((x, i) => (i === idx ? { ...x, defaultValue: e.target.value } : x))
                      )
                    }
                    placeholder="Default value"
                    className="text-xs"
                  />
                </div>
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <div className="flex flex-wrap items-center gap-4">
                    <label className="inline-flex items-center gap-1.5 text-xs">
                      <input
                        type="checkbox"
                        checked={param.required}
                        onChange={(e) =>
                          setVerParams((prev) =>
                            prev.map((x, i) =>
                              i === idx ? { ...x, required: e.target.checked } : x
                            )
                          )
                        }
                      />
                      Required
                    </label>
                    <label className="inline-flex items-center gap-1.5 text-xs">
                      <input
                        type="checkbox"
                        checked={param.isSecret}
                        onChange={(e) =>
                          setVerParams((prev) =>
                            prev.map((x, i) =>
                              i === idx ? { ...x, isSecret: e.target.checked } : x
                            )
                          )
                        }
                      />
                      Secret
                    </label>
                    <Input
                      value={param.allowedValuesText}
                      onChange={(e) =>
                        setVerParams((prev) =>
                          prev.map((x, i) =>
                            i === idx ? { ...x, allowedValuesText: e.target.value } : x
                          )
                        )
                      }
                      placeholder="Allowed values (comma-separated)"
                      className="w-56 py-1 text-xs"
                    />
                  </div>
                  <Button
                    size="xs"
                    variant="ghost"
                    onClick={() => setVerParams((prev) => prev.filter((_, i) => i !== idx))}
                  >
                    <Trash2 className="h-3.5 w-3.5 text-rose-500" />
                  </Button>
                </div>
              </div>
            ))}
          </div>

          {/* Env Templates */}
          <div className="space-y-2 border-t border-zinc-200 pt-3 dark:border-zinc-800">
            <div className="flex items-center justify-between">
              <span className="text-xs font-semibold text-zinc-700 dark:text-zinc-300">
                Env Templates
              </span>
              <Button
                size="xs"
                variant="secondary"
                onClick={() => setVerEnvRows((prev) => [...prev, { key: '', value: '' }])}
              >
                <Plus className="h-3 w-3" /> Add Env
              </Button>
            </div>
            {verEnvRows.map((row, idx) => (
              <div key={idx} className="flex items-center gap-2">
                <Input
                  value={row.key}
                  onChange={(e) =>
                    setVerEnvRows((prev) =>
                      prev.map((x, i) => (i === idx ? { ...x, key: e.target.value } : x))
                    )
                  }
                  placeholder="ENV_KEY"
                  className="font-mono text-xs"
                />
                <Input
                  value={row.value}
                  onChange={(e) =>
                    setVerEnvRows((prev) =>
                      prev.map((x, i) => (i === idx ? { ...x, value: e.target.value } : x))
                    )
                  }
                  placeholder="{{PARAM_NAME}}"
                  className="font-mono text-xs"
                />
                <Button
                  size="xs"
                  variant="ghost"
                  onClick={() => setVerEnvRows((prev) => prev.filter((_, i) => i !== idx))}
                >
                  <Trash2 className="h-3.5 w-3.5 text-rose-500" />
                </Button>
              </div>
            ))}
          </div>

          {/* File Templates */}
          <div className="space-y-2 border-t border-zinc-200 pt-3 dark:border-zinc-800">
            <div className="flex items-center justify-between">
              <span className="text-xs font-semibold text-zinc-700 dark:text-zinc-300">
                File Templates (injected into container)
              </span>
              <Button
                size="xs"
                variant="secondary"
                onClick={() =>
                  setVerFiles((prev) => [...prev, { path: '', contentTemplate: '' }])
                }
              >
                <Plus className="h-3 w-3" /> Add File
              </Button>
            </div>
            {verFiles.map((f, idx) => (
              <div
                key={idx}
                className="space-y-2 rounded-lg border border-zinc-200 bg-zinc-50/70 p-3 dark:border-zinc-800 dark:bg-zinc-950/50"
              >
                <div className="flex items-center gap-2">
                  <Input
                    value={f.path}
                    onChange={(e) =>
                      setVerFiles((prev) =>
                        prev.map((x, i) => (i === idx ? { ...x, path: e.target.value } : x))
                      )
                    }
                    placeholder="/usr/share/nginx/html/index.html"
                    className="font-mono text-xs"
                  />
                  <Button
                    size="xs"
                    variant="ghost"
                    onClick={() => setVerFiles((prev) => prev.filter((_, i) => i !== idx))}
                  >
                    <Trash2 className="h-3.5 w-3.5 text-rose-500" />
                  </Button>
                </div>
                <Textarea
                  rows={3}
                  value={f.contentTemplate}
                  onChange={(e) =>
                    setVerFiles((prev) =>
                      prev.map((x, i) =>
                        i === idx ? { ...x, contentTemplate: e.target.value } : x
                      )
                    )
                  }
                  placeholder="File contents with {{PARAM_NAME}} placeholders..."
                  className="font-mono text-xs"
                />
              </div>
            ))}
          </div>

          {/* Node Selector */}
          <div className="space-y-2 border-t border-zinc-200 pt-3 dark:border-zinc-800">
            <div className="flex items-center justify-between">
              <span className="text-xs font-semibold text-zinc-700 dark:text-zinc-300">
                Node Selector Labels
              </span>
              <Button
                size="xs"
                variant="secondary"
                onClick={() => setVerNodeSelector((prev) => [...prev, { key: '', value: '' }])}
              >
                <Plus className="h-3 w-3" /> Add Label
              </Button>
            </div>
            {verNodeSelector.map((row, idx) => (
              <div key={idx} className="flex items-center gap-2">
                <Input
                  value={row.key}
                  onChange={(e) =>
                    setVerNodeSelector((prev) =>
                      prev.map((x, i) => (i === idx ? { ...x, key: e.target.value } : x))
                    )
                  }
                  placeholder="runtime"
                  className="font-mono text-xs"
                />
                <Input
                  value={row.value}
                  onChange={(e) =>
                    setVerNodeSelector((prev) =>
                      prev.map((x, i) => (i === idx ? { ...x, value: e.target.value } : x))
                    )
                  }
                  placeholder="gvisor"
                  className="font-mono text-xs"
                />
                <Button
                  size="xs"
                  variant="ghost"
                  onClick={() => setVerNodeSelector((prev) => prev.filter((_, i) => i !== idx))}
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
        onConfirm={() => void handleDeleteTemplate()}
        loading={deleting}
        title="Delete Template"
        description={`Delete template "${deleteTarget?.name}" (${deleteTarget?.slug}) and all its versions?`}
        confirmLabel="Delete Template"
      />
    </div>
  );
}
