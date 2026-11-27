import React, { useCallback, useEffect, useState } from 'react';
import {
  AlertTriangle,
  Ban,
  KeyRound,
  Plus,
  RefreshCw,
  SlidersHorizontal,
  Users,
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
  getRoleTone,
  Input,
  Modal,
  PageHeader,
  Select,
} from '@/components/ui';
import { cn, formatRelativeTime } from '@/lib/format';
import type {
  CreateApiKeyResponse,
  PlatformRole,
  TenantApiKeyView,
  TenantView,
} from '@/types/api';

export function TenantsPage() {
  const toast = useToast();
  const [tenants, setTenants] = useState<TenantView[]>([]);
  const [loading, setLoading] = useState(true);
  const [selectedTenant, setSelectedTenant] = useState<TenantView | null>(null);
  const [apiKeys, setApiKeys] = useState<TenantApiKeyView[]>([]);
  const [loadingKeys, setLoadingKeys] = useState(false);

  // Create Tenant modal
  const [createOpen, setCreateOpen] = useState(false);
  const [tSlug, setTSlug] = useState('');
  const [tName, setTName] = useState('');
  const [tMaxSb, setTMaxSb] = useState('10');
  const [tTotalCpu, setTTotalCpu] = useState('8');
  const [tTotalMem, setTTotalMem] = useState('16Gi');
  const [tSbCpu, setTSbCpu] = useState('4');
  const [tSbMem, setTSbMem] = useState('8Gi');
  const [tTimeout, setTTimeout] = useState('86400');
  const [tIdlePause, setTIdlePause] = useState('30');
  const [tNeverExp, setTNeverExp] = useState(false);
  const [creatingTenant, setCreatingTenant] = useState(false);

  // Edit Quota modal
  const [editTenant, setEditTenant] = useState<TenantView | null>(null);
  const [eName, setEName] = useState('');
  const [eEnabled, setEEnabled] = useState(true);
  const [eMaxSb, setEMaxSb] = useState('10');
  const [eTotalCpu, setETotalCpu] = useState('8');
  const [eTotalMem, setETotalMem] = useState('16Gi');
  const [eSbCpu, setESbCpu] = useState('4');
  const [eSbMem, setESbMem] = useState('8Gi');
  const [eTimeout, setETimeout] = useState('86400');
  const [eIdlePause, setEIdlePause] = useState('0');
  const [eNeverExp, setENeverExp] = useState(false);
  const [savingEdit, setSavingEdit] = useState(false);

  // Issue API Key modal
  const [keyModalOpen, setKeyModalOpen] = useState(false);
  const [keyName, setKeyName] = useState('');
  const [keyRole, setKeyRole] = useState<PlatformRole>('Developer');
  const [keyExpiresAt, setKeyExpiresAt] = useState('');
  const [issuingKey, setIssuingKey] = useState(false);
  const [issuedKey, setIssuedKey] = useState<CreateApiKeyResponse | null>(null);

  // Revoke confirm
  const [revokeTarget, setRevokeTarget] = useState<TenantApiKeyView | null>(null);
  const [revoking, setRevoking] = useState(false);

  const loadKeys = useCallback(
    async (tenantId: string) => {
      setLoadingKeys(true);
      try {
        const list = await api.listTenantApiKeys(tenantId);
        setApiKeys(list);
      } catch (err) {
        if (err instanceof ApiError && err.status === 403) {
          setApiKeys([]);
        } else {
          toast.error('Failed to load API keys', err instanceof ApiError ? err.message : undefined);
        }
      } finally {
        setLoadingKeys(false);
      }
    },
    [toast]
  );

  const loadTenants = useCallback(async () => {
    setLoading(true);
    try {
      const list = await api.listTenants();
      setTenants(list);
      setSelectedTenant((prev) => {
        const next = prev ? list.find((t) => t.id === prev.id) ?? list[0] ?? null : list[0] ?? null;
        if (next) void loadKeys(next.id);
        return next;
      });
    } catch (err) {
      toast.error('Failed to load tenants', err instanceof ApiError ? err.message : undefined);
    } finally {
      setLoading(false);
    }
  }, [loadKeys, toast]);

  useEffect(() => {
    void loadTenants();
  }, [loadTenants]);

  const handleSelectTenant = (t: TenantView) => {
    setSelectedTenant(t);
    void loadKeys(t.id);
  };

  const handleCreateTenant = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!tSlug.trim() || !tName.trim()) {
      toast.error('Slug and name are required');
      return;
    }
    setCreatingTenant(true);
    try {
      const idle = Number.parseInt(tIdlePause, 10);
      const created = await api.createTenant({
        slug: tSlug.trim(),
        name: tName.trim(),
        maxConcurrentSandboxes: Number.parseInt(tMaxSb, 10) || 10,
        maxTotalCpu: tTotalCpu.trim() || '8',
        maxTotalMemory: tTotalMem.trim() || '16Gi',
        maxSandboxCpu: tSbCpu.trim() || '4',
        maxSandboxMemory: tSbMem.trim() || '8Gi',
        maxTimeoutSeconds: Number.parseInt(tTimeout, 10) || 86400,
        allowNeverExpires: tNeverExp,
        idleAutoPauseMinutes: Number.isFinite(idle) && idle > 0 ? idle : null,
      });
      setTenants((prev) => [...prev, created]);
      handleSelectTenant(created);
      setCreateOpen(false);
      setTSlug('');
      setTName('');
      toast.success('Tenant created', `${created.name} (${created.slug})`);
    } catch (err) {
      toast.error('Failed to create tenant', err instanceof ApiError ? err.message : undefined);
    } finally {
      setCreatingTenant(false);
    }
  };

  const openEditQuota = (t: TenantView) => {
    setEditTenant(t);
    setEName(t.name);
    setEEnabled(t.isEnabled);
    setEMaxSb(String(t.quota.maxConcurrentSandboxes));
    setETotalCpu(t.quota.maxTotalCpu);
    setETotalMem(t.quota.maxTotalMemory);
    setESbCpu(t.quota.maxSandboxCpu);
    setESbMem(t.quota.maxSandboxMemory);
    setETimeout(String(t.quota.maxTimeoutSeconds));
    setEIdlePause(String(t.quota.idleAutoPauseMinutes ?? 0));
    setENeverExp(t.quota.allowNeverExpires);
  };

  const handleSaveQuota = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!editTenant) return;
    setSavingEdit(true);
    try {
      const idleVal = Number.parseInt(eIdlePause, 10);
      const updated = await api.updateTenant(editTenant.id, {
        name: eName.trim() || undefined,
        isEnabled: eEnabled,
        maxConcurrentSandboxes: Number.parseInt(eMaxSb, 10) || undefined,
        maxTotalCpu: eTotalCpu.trim() || undefined,
        maxTotalMemory: eTotalMem.trim() || undefined,
        maxSandboxCpu: eSbCpu.trim() || undefined,
        maxSandboxMemory: eSbMem.trim() || undefined,
        maxTimeoutSeconds: Number.parseInt(eTimeout, 10) || undefined,
        allowNeverExpires: eNeverExp,
        idleAutoPauseMinutes: Number.isFinite(idleVal) ? Math.max(0, idleVal) : 0,
      });
      setTenants((prev) => prev.map((t) => (t.id === updated.id ? updated : t)));
      if (selectedTenant?.id === updated.id) setSelectedTenant(updated);
      setEditTenant(null);
      toast.success('Tenant quotas updated', updated.name);
    } catch (err) {
      toast.error('Update failed', err instanceof ApiError ? err.message : undefined);
    } finally {
      setSavingEdit(false);
    }
  };

  const handleIssueKey = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!selectedTenant || !keyName.trim()) {
      toast.error('Key name is required');
      return;
    }
    setIssuingKey(true);
    try {
      const created = await api.createTenantApiKey(selectedTenant.id, {
        name: keyName.trim(),
        role: keyRole,
        expiresAt: keyExpiresAt ? new Date(keyExpiresAt).toISOString() : null,
      });
      setIssuedKey(created);
      setKeyName('');
      setKeyExpiresAt('');
      toast.success('API key issued', 'Copy the raw secret key now — it will not be shown again.');
      await loadKeys(selectedTenant.id);
    } catch (err) {
      toast.error('Failed to issue API key', err instanceof ApiError ? err.message : undefined);
    } finally {
      setIssuingKey(false);
    }
  };

  const handleRevokeKey = async () => {
    if (!selectedTenant || !revokeTarget) return;
    setRevoking(true);
    try {
      await api.revokeTenantApiKey(selectedTenant.id, revokeTarget.id);
      setApiKeys((prev) =>
        prev.map((k) => (k.id === revokeTarget.id ? { ...k, isRevoked: true } : k))
      );
      toast.success('API key revoked', revokeTarget.name);
      setRevokeTarget(null);
    } catch (err) {
      toast.error('Revoke failed', err instanceof ApiError ? err.message : undefined);
    } finally {
      setRevoking(false);
    }
  };

  return (
    <div className="space-y-5">
      <PageHeader
        title="Tenants & API Keys"
        description="Manage tenant isolation boundaries, resource quotas, idle auto-pause, and scoped RBAC keys."
        actions={
          <>
            <Button variant="secondary" size="sm" onClick={() => void loadTenants()} loading={loading}>
              <RefreshCw className="h-3.5 w-3.5" />
              Refresh
            </Button>
            <Button variant="primary" size="sm" onClick={() => setCreateOpen(true)}>
              <Plus className="h-3.5 w-3.5" />
              New Tenant
            </Button>
          </>
        }
      />

      {!loading && tenants.length === 0 ? (
        <EmptyState
          icon={<Users className="h-5 w-5" />}
          title="No tenants found"
          description="Create a tenant to configure quotas and issue scoped API keys."
        />
      ) : (
        <div className="grid grid-cols-1 gap-5 lg:grid-cols-12">
          {/* Tenant List */}
          <div className="space-y-2.5 lg:col-span-5">
            {tenants.map((t) => {
              const active = selectedTenant?.id === t.id;
              return (
                <Card
                  key={t.id}
                  className={cn(
                    'cursor-pointer p-4 transition-all',
                    active
                      ? 'border-sky-500/60 ring-1 ring-sky-500/30'
                      : 'hover:border-zinc-300 dark:hover:border-zinc-700'
                  )}
                >
                  <div onClick={() => handleSelectTenant(t)}>
                    <div className="flex items-start justify-between gap-2">
                      <div className="min-w-0">
                        <div className="flex items-center gap-2">
                          <h3 className="truncate text-sm font-semibold text-zinc-900 dark:text-zinc-100">
                            {t.name}
                          </h3>
                          <Badge tone={t.isEnabled ? 'emerald' : 'rose'} dot>
                            {t.isEnabled ? 'Enabled' : 'Disabled'}
                          </Badge>
                        </div>
                        <div className="mt-0.5 font-mono text-xs text-zinc-500">{t.slug}</div>
                      </div>
                      <Button
                        size="xs"
                        variant="secondary"
                        onClick={(e) => {
                          e.stopPropagation();
                          openEditQuota(t);
                        }}
                      >
                        <SlidersHorizontal className="h-3 w-3" />
                        Quotas
                      </Button>
                    </div>

                    <div className="mt-3 grid grid-cols-2 gap-2 rounded-lg bg-zinc-50/90 p-2.5 font-mono text-[11px] text-zinc-600 dark:bg-zinc-950/60 dark:text-zinc-400">
                      <div>Max Sandboxes: {t.quota.maxConcurrentSandboxes}</div>
                      <div>Total CPU: {t.quota.maxTotalCpu}</div>
                      <div>Total Mem: {t.quota.maxTotalMemory}</div>
                      <div>Per-SB: {t.quota.maxSandboxCpu} / {t.quota.maxSandboxMemory}</div>
                      <div>Max TTL: {t.quota.maxTimeoutSeconds}s</div>
                      <div>
                        Idle Pause:{' '}
                        {t.quota.idleAutoPauseMinutes ? `${t.quota.idleAutoPauseMinutes}m` : 'Off'}
                      </div>
                    </div>
                  </div>
                </Card>
              );
            })}
          </div>

          {/* API Keys Panel for Selected Tenant */}
          <Card className="flex flex-col overflow-hidden lg:col-span-7">
            <div className="flex flex-wrap items-center justify-between gap-3 border-b border-zinc-200 px-5 py-4 dark:border-zinc-800">
              <div>
                <div className="flex items-center gap-2">
                  <KeyRound className="h-4 w-4 text-sky-500" />
                  <h2 className="text-sm font-semibold text-zinc-900 dark:text-zinc-100">
                    Scoped API Keys{selectedTenant ? ` — ${selectedTenant.name}` : ''}
                  </h2>
                </div>
                <p className="mt-0.5 text-xs text-zinc-500 dark:text-zinc-400">
                  Issue role-scoped keys (Viewer, Developer, TenantAdmin, PlatformAdmin) or revoke immediately.
                </p>
              </div>
              {selectedTenant && (
                <Button
                  size="sm"
                  variant="primary"
                  onClick={() => {
                    setIssuedKey(null);
                    setKeyName('');
                    setKeyRole('Developer');
                    setKeyExpiresAt('');
                    setKeyModalOpen(true);
                  }}
                >
                  <Plus className="h-3.5 w-3.5" />
                  Issue API Key
                </Button>
              )}
            </div>

            <div className="flex-1 overflow-x-auto">
              {loadingKeys ? (
                <div className="p-8 text-center text-xs text-zinc-500">Loading API keys…</div>
              ) : apiKeys.length === 0 ? (
                <div className="p-10 text-center text-xs text-zinc-500">
                  No tenant-scoped API keys issued yet for this tenant.
                </div>
              ) : (
                <table className="w-full text-left text-xs">
                  <thead className="border-b border-zinc-200 bg-zinc-50/80 text-[11px] font-medium uppercase tracking-wider text-zinc-500 dark:border-zinc-800 dark:bg-zinc-900/50">
                    <tr>
                      <th className="px-5 py-2.5">Name &amp; Prefix</th>
                      <th className="px-4 py-2.5">Role</th>
                      <th className="px-4 py-2.5">Status</th>
                      <th className="px-4 py-2.5">Last Used</th>
                      <th className="px-5 py-2.5 text-right">Action</th>
                    </tr>
                  </thead>
                  <tbody className="divide-y divide-zinc-100 dark:divide-zinc-800/70">
                    {apiKeys.map((k) => {
                      const expired = Boolean(k.expiresAt && Date.parse(k.expiresAt) <= Date.now());
                      return (
                        <tr key={k.id} className="hover:bg-zinc-50/70 dark:hover:bg-zinc-900/40">
                          <td className="px-5 py-3">
                            <div className="font-medium text-zinc-900 dark:text-zinc-100">
                              {k.name}
                            </div>
                            <div className="font-mono text-[11px] text-zinc-500">
                              {k.keyPrefix}••••••••
                            </div>
                          </td>
                          <td className="px-4 py-3">
                            <Badge tone={getRoleTone(k.role)}>{k.role}</Badge>
                          </td>
                          <td className="px-4 py-3">
                            {k.isRevoked ? (
                              <Badge tone="rose">Revoked</Badge>
                            ) : expired ? (
                              <Badge tone="amber">Expired</Badge>
                            ) : (
                              <Badge tone="emerald" dot>
                                Active
                              </Badge>
                            )}
                          </td>
                          <td className="px-4 py-3 text-zinc-500">
                            <div>{k.lastUsedAt ? formatRelativeTime(k.lastUsedAt) : 'Never'}</div>
                            {k.expiresAt && (
                              <div className="text-[10px] text-zinc-400">
                                Exp {formatRelativeTime(k.expiresAt)}
                              </div>
                            )}
                          </td>
                          <td className="px-5 py-3 text-right">
                            {!k.isRevoked && (
                              <Button
                                size="xs"
                                variant="danger"
                                onClick={() => setRevokeTarget(k)}
                              >
                                <Ban className="h-3 w-3" />
                                Revoke
                              </Button>
                            )}
                          </td>
                        </tr>
                      );
                    })}
                  </tbody>
                </table>
              )}
            </div>
          </Card>
        </div>
      )}

      {/* Create Tenant Modal */}
      <Modal
        open={createOpen}
        onClose={() => setCreateOpen(false)}
        title="Create Tenant"
        description="Provision a new isolated tenant workspace with quota limits."
        footer={
          <>
            <Button variant="secondary" onClick={() => setCreateOpen(false)} disabled={creatingTenant}>
              Cancel
            </Button>
            <Button variant="primary" loading={creatingTenant} onClick={handleCreateTenant}>
              Create Tenant
            </Button>
          </>
        }
      >
        <form onSubmit={handleCreateTenant} className="space-y-4">
          <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
            <Field label="Slug" required>
              <Input
                value={tSlug}
                onChange={(e) => setTSlug(e.target.value)}
                placeholder="acme-eng"
                className="font-mono text-xs"
              />
            </Field>
            <Field label="Display Name" required>
              <Input
                value={tName}
                onChange={(e) => setTName(e.target.value)}
                placeholder="Acme Engineering"
              />
            </Field>
          </div>
          <div className="grid grid-cols-2 gap-3 sm:grid-cols-3">
            <Field label="Max Concurrent">
              <Input type="number" value={tMaxSb} onChange={(e) => setTMaxSb(e.target.value)} className="font-mono text-xs" />
            </Field>
            <Field label="Max Total CPU">
              <Input value={tTotalCpu} onChange={(e) => setTTotalCpu(e.target.value)} className="font-mono text-xs" />
            </Field>
            <Field label="Max Total Memory">
              <Input value={tTotalMem} onChange={(e) => setTTotalMem(e.target.value)} className="font-mono text-xs" />
            </Field>
            <Field label="Max Sandbox CPU">
              <Input value={tSbCpu} onChange={(e) => setTSbCpu(e.target.value)} className="font-mono text-xs" />
            </Field>
            <Field label="Max Sandbox Memory">
              <Input value={tSbMem} onChange={(e) => setTSbMem(e.target.value)} className="font-mono text-xs" />
            </Field>
            <Field label="Max TTL (sec)">
              <Input type="number" value={tTimeout} onChange={(e) => setTTimeout(e.target.value)} className="font-mono text-xs" />
            </Field>
          </div>
          <Field label="Idle Auto-Pause (minutes)" hint="0 or empty disables idle auto-pause">
            <Input
              type="number"
              min={0}
              value={tIdlePause}
              onChange={(e) => setTIdlePause(e.target.value)}
              className="font-mono text-xs"
            />
          </Field>
          <label className="inline-flex items-center gap-2 text-xs text-zinc-700 dark:text-zinc-300 cursor-pointer">
            <input
              type="checkbox"
              checked={tNeverExp}
              onChange={(e) => setTNeverExp(e.target.checked)}
              className="rounded border-zinc-400 text-sky-500"
            />
            Allow non-expiring sandboxes (NeverExpires)
          </label>
        </form>
      </Modal>

      {/* Edit Quota Modal */}
      <Modal
        open={Boolean(editTenant)}
        onClose={() => setEditTenant(null)}
        title={`Edit Tenant Quotas — ${editTenant?.slug ?? ''}`}
        footer={
          <>
            <Button variant="secondary" onClick={() => setEditTenant(null)} disabled={savingEdit}>
              Cancel
            </Button>
            <Button variant="primary" loading={savingEdit} onClick={handleSaveQuota}>
              Save Quotas
            </Button>
          </>
        }
      >
        <form onSubmit={handleSaveQuota} className="space-y-4">
          <Field label="Display Name">
            <Input value={eName} onChange={(e) => setEName(e.target.value)} />
          </Field>
          <div className="grid grid-cols-2 gap-3 sm:grid-cols-3">
            <Field label="Max Concurrent">
              <Input type="number" value={eMaxSb} onChange={(e) => setEMaxSb(e.target.value)} className="font-mono text-xs" />
            </Field>
            <Field label="Max Total CPU">
              <Input value={eTotalCpu} onChange={(e) => setETotalCpu(e.target.value)} className="font-mono text-xs" />
            </Field>
            <Field label="Max Total Memory">
              <Input value={eTotalMem} onChange={(e) => setETotalMem(e.target.value)} className="font-mono text-xs" />
            </Field>
            <Field label="Max Sandbox CPU">
              <Input value={eSbCpu} onChange={(e) => setESbCpu(e.target.value)} className="font-mono text-xs" />
            </Field>
            <Field label="Max Sandbox Memory">
              <Input value={eSbMem} onChange={(e) => setESbMem(e.target.value)} className="font-mono text-xs" />
            </Field>
            <Field label="Max TTL (sec)">
              <Input type="number" value={eTimeout} onChange={(e) => setETimeout(e.target.value)} className="font-mono text-xs" />
            </Field>
          </div>
          <Field label="Idle Auto-Pause (minutes)" hint="Set to 0 to disable idle auto-pause">
            <Input
              type="number"
              min={0}
              value={eIdlePause}
              onChange={(e) => setEIdlePause(e.target.value)}
              className="font-mono text-xs"
            />
          </Field>
          <div className="flex flex-wrap gap-5">
            <label className="inline-flex items-center gap-2 text-xs text-zinc-700 dark:text-zinc-300 cursor-pointer">
              <input
                type="checkbox"
                checked={eEnabled}
                onChange={(e) => setEEnabled(e.target.checked)}
                className="rounded border-zinc-400 text-sky-500"
              />
              Tenant Enabled
            </label>
            <label className="inline-flex items-center gap-2 text-xs text-zinc-700 dark:text-zinc-300 cursor-pointer">
              <input
                type="checkbox"
                checked={eNeverExp}
                onChange={(e) => setENeverExp(e.target.checked)}
                className="rounded border-zinc-400 text-sky-500"
              />
              Allow NeverExpires
            </label>
          </div>
        </form>
      </Modal>

      {/* Issue API Key Modal + One-time Raw Key Display */}
      <Modal
        open={keyModalOpen}
        onClose={() => {
          setKeyModalOpen(false);
          setIssuedKey(null);
        }}
        title={issuedKey ? 'API Key Created — Save Now' : `Issue API Key — ${selectedTenant?.name ?? ''}`}
        maxWidth="max-w-lg"
        footer={
          issuedKey ? (
            <Button
              variant="primary"
              onClick={() => {
                setKeyModalOpen(false);
                setIssuedKey(null);
              }}
            >
              I have copied this key
            </Button>
          ) : (
            <>
              <Button
                variant="secondary"
                onClick={() => setKeyModalOpen(false)}
                disabled={issuingKey}
              >
                Cancel
              </Button>
              <Button variant="primary" loading={issuingKey} onClick={handleIssueKey}>
                Generate Key
              </Button>
            </>
          )
        }
      >
        {issuedKey ? (
          <div className="space-y-4">
            <div className="flex items-start gap-2.5 rounded-xl border border-amber-500/35 bg-amber-500/10 p-3.5 text-xs text-amber-800 dark:text-amber-200">
              <AlertTriangle className="mt-0.5 h-4 w-4 shrink-0 text-amber-500" />
              <div>
                <strong>Shown only once!</strong> The control plane stores only a cryptographic hash
                of this key. Copy and store it securely now.
              </div>
            </div>

            <div className="space-y-1.5">
              <div className="text-xs font-medium text-zinc-600 dark:text-zinc-400">
                Raw API Key ({issuedKey.role})
              </div>
              <div className="flex items-center justify-between gap-2 rounded-xl border border-zinc-200 bg-zinc-50 px-3.5 py-2.5 font-mono text-xs text-zinc-900 dark:border-zinc-700 dark:bg-zinc-950 dark:text-emerald-300">
                <span className="break-all select-all">{issuedKey.apiKey}</span>
                <CopyButton value={issuedKey.apiKey} label="Copy" className="shrink-0" />
              </div>
            </div>
          </div>
        ) : (
          <form onSubmit={handleIssueKey} className="space-y-4">
            <Field label="Key Name" required>
              <Input
                value={keyName}
                onChange={(e) => setKeyName(e.target.value)}
                placeholder="ci-deploy-bot or alice-laptop"
              />
            </Field>
            <Field label="RBAC Role" required>
              <Select value={keyRole} onChange={(e) => setKeyRole(e.target.value as PlatformRole)}>
                <option value="Developer">Developer (create/manage instances, exec, terminal)</option>
                <option value="TenantAdmin">TenantAdmin (manage tenant keys, templates, audit)</option>
                <option value="Viewer">Viewer (read-only status, logs, previews)</option>
                <option value="PlatformAdmin">PlatformAdmin (global cluster admin)</option>
              </Select>
            </Field>
            <Field label="Expiration Date (optional)" hint="Leave blank for no automatic expiry">
              <Input
                type="datetime-local"
                value={keyExpiresAt}
                onChange={(e) => setKeyExpiresAt(e.target.value)}
              />
            </Field>
          </form>
        )}
      </Modal>

      <ConfirmDialog
        open={Boolean(revokeTarget)}
        onClose={() => setRevokeTarget(null)}
        onConfirm={() => void handleRevokeKey()}
        loading={revoking}
        title="Revoke API Key"
        description={`Immediately revoke "${revokeTarget?.name}" (${revokeTarget?.keyPrefix}…)? Any clients using this key will receive 401 Unauthorized.`}
        confirmLabel="Revoke Key"
      />
    </div>
  );
}
