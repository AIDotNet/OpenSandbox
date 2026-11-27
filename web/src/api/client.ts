import { getStoredCredentials, type AuthCredentials } from '@/contexts/AuthContext';
import type {
  ApiErrorBody,
  AuditLogEntry,
  CreateApiKeyRequest,
  CreateApiKeyResponse,
  CreateInstanceRequest,
  CreateInstanceSnapshotRequest,
  CreateInstanceSnapshotResponse,
  CreateTemplateRequest,
  CreateTemplateVersionRequest,
  CreateTenantRequest,
  CreateWarmPoolRequest,
  ExecuteCommandRequest,
  ExecuteCommandResponse,
  ExecuteCommandStreamEvent,
  InstancePreviewAccessResponse,
  InstanceView,
  ListFilesResponse,
  NodeView,
  ReadFileResponse,
  RegisterNodeRequest,
  SandboxLogsResponse,
  SandboxUsageResponse,
  SearchFilesRequest,
  SearchFilesResponse,
  TemplateVersionView,
  TemplateView,
  TenantApiKeyView,
  TenantView,
  UpdateNodeRequest,
  UpdateTenantQuotaRequest,
  UpdateWarmPoolRequest,
  WarmPoolView,
  WriteFileRequest,
} from '@/types/api';

export class ApiError extends Error {
  status: number;
  code: string;

  constructor(status: number, code: string, message: string) {
    super(message);
    this.name = 'ApiError';
    this.status = status;
    this.code = code;
  }
}

type UnauthorizedListener = () => void;
const unauthorizedListeners = new Set<UnauthorizedListener>();

export function onUnauthorized(listener: UnauthorizedListener): () => void {
  unauthorizedListeners.add(listener);
  return () => {
    unauthorizedListeners.delete(listener);
  };
}

function buildAuthHeaders(credsOverride?: AuthCredentials | null): Record<string, string> {
  const creds = credsOverride ?? getStoredCredentials();
  if (!creds?.token) return {};
  if (creds.mode === 'bearer') {
    return { Authorization: `Bearer ${creds.token}` };
  }
  return { 'OPEN-SANDBOX-API-KEY': creds.token };
}

async function parseError(res: Response): Promise<ApiError> {
  const text = await res.text().catch(() => '');
  let code = res.statusText || 'Error';
  let message = text || `HTTP ${res.status}`;
  if (text) {
    try {
      const parsed = JSON.parse(text) as ApiErrorBody;
      if (parsed?.error?.code) code = parsed.error.code;
      if (parsed?.error?.message) message = parsed.error.message;
    } catch {
      // keep raw text
    }
  }
  return new ApiError(res.status, code, message);
}

async function request<T>(
  path: string,
  options: RequestInit & { credsOverride?: AuthCredentials; suppressUnauthorizedEvent?: boolean } = {}
): Promise<T> {
  const { credsOverride, suppressUnauthorizedEvent, headers, ...rest } = options;
  const mergedHeaders: Record<string, string> = {
    ...buildAuthHeaders(credsOverride),
    ...(headers as Record<string, string> | undefined),
  };
  if (rest.body && !mergedHeaders['Content-Type']) {
    mergedHeaders['Content-Type'] = 'application/json';
  }

  const res = await fetch(path, {
    ...rest,
    headers: mergedHeaders,
  });

  if (res.status === 401 && !suppressUnauthorizedEvent) {
    unauthorizedListeners.forEach((fn) => fn());
  }

  if (!res.ok) {
    throw await parseError(res);
  }

  if (res.status === 204) {
    return undefined as T;
  }

  const contentType = res.headers.get('content-type') ?? '';
  if (contentType.includes('application/json')) {
    return (await res.json()) as T;
  }
  return (await res.text()) as T;
}

export function buildTerminalWebSocketUrl(instanceId: string, streamType: 'terminal' | 'logs' = 'terminal'): string {
  const protocol = window.location.protocol === 'https:' ? 'wss:' : 'ws:';
  const base = `${protocol}//${window.location.host}/api/v1/instances/${encodeURIComponent(instanceId)}/${streamType}/ws`;
  const creds = getStoredCredentials();
  if (!creds?.token) return base;
  const param = creds.mode === 'bearer' ? 'access_token' : 'api_key';
  return `${base}?${param}=${encodeURIComponent(creds.token)}`;
}

export async function streamInstanceCommand(
  instanceId: string,
  payload: ExecuteCommandRequest,
  onEvent: (evt: ExecuteCommandStreamEvent) => void,
  signal?: AbortSignal
): Promise<void> {
  const res = await fetch(`/api/v1/instances/${encodeURIComponent(instanceId)}/exec/stream`, {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      Accept: 'text/event-stream',
      ...buildAuthHeaders(),
    },
    body: JSON.stringify(payload),
    signal,
  });

  if (res.status === 401) {
    unauthorizedListeners.forEach((fn) => fn());
  }

  if (!res.ok) {
    throw await parseError(res);
  }

  if (!res.body) {
    throw new ApiError(500, 'StreamUnavailable', 'Response body stream is empty.');
  }

  const reader = res.body.getReader();
  const decoder = new TextDecoder('utf-8');
  let buffer = '';

  const processChunk = (rawBlock: string) => {
    const lines = rawBlock.split(/\r?\n/);
    let eventName = '';
    const dataLines: string[] = [];

    for (const line of lines) {
      if (line.startsWith('event:')) {
        eventName = line.slice(6).trim();
      } else if (line.startsWith('data:')) {
        dataLines.push(line.slice(5).trimStart());
      }
    }

    if (dataLines.length === 0) return;
    const rawData = dataLines.join('\n').trim();
    if (!rawData) return;

    try {
      const parsed = JSON.parse(rawData) as ExecuteCommandStreamEvent;
      onEvent({
        ...parsed,
        type: parsed.type || eventName || 'stdout',
      });
    } catch {
      onEvent({
        type: eventName || 'stdout',
        data: rawData,
      });
    }
  };

  while (true) {
    const { done, value } = await reader.read();
    if (done) break;
    buffer += decoder.decode(value, { stream: true });

    let separatorIdx: number;
    while ((separatorIdx = buffer.search(/\r?\n\r?\n/)) !== -1) {
      const block = buffer.slice(0, separatorIdx);
      const match = buffer.slice(separatorIdx).match(/^\r?\n\r?\n/);
      buffer = buffer.slice(separatorIdx + (match ? match[0].length : 2));
      if (block.trim()) {
        processChunk(block);
      }
    }
  }

  if (buffer.trim()) {
    processChunk(buffer);
  }
}

export const api = {
  // Health & verification
  checkHealth: async (): Promise<{ ok: boolean; text: string }> => {
    try {
      const res = await fetch('/health');
      const text = await res.text();
      return { ok: res.ok, text: text || (res.ok ? 'Healthy' : `HTTP ${res.status}`) };
    } catch {
      return { ok: false, text: 'Unreachable' };
    }
  },

  verifyCredentials: (creds: AuthCredentials) =>
    request<TenantView[]>('/api/v1/tenants', {
      credsOverride: creds,
      suppressUnauthorizedEvent: true,
    }),

  // Nodes
  listNodes: () => request<NodeView[]>('/api/v1/nodes'),
  registerNode: (payload: RegisterNodeRequest) =>
    request<NodeView>('/api/v1/nodes', {
      method: 'POST',
      body: JSON.stringify(payload),
    }),
  updateNode: (id: string, payload: UpdateNodeRequest) =>
    request<NodeView>(`/api/v1/nodes/${encodeURIComponent(id)}`, {
      method: 'PUT',
      body: JSON.stringify(payload),
    }),
  checkNodeHealth: (id: string) =>
    request<NodeView>(`/api/v1/nodes/${encodeURIComponent(id)}/health`, {
      method: 'POST',
    }),
  deleteNode: (id: string) =>
    request<void>(`/api/v1/nodes/${encodeURIComponent(id)}`, {
      method: 'DELETE',
    }),

  // Tenants & API Keys
  listTenants: () => request<TenantView[]>('/api/v1/tenants'),
  createTenant: (payload: CreateTenantRequest) =>
    request<TenantView>('/api/v1/tenants', {
      method: 'POST',
      body: JSON.stringify(payload),
    }),
  updateTenant: (tenantId: string, payload: UpdateTenantQuotaRequest) =>
    request<TenantView>(`/api/v1/tenants/${encodeURIComponent(tenantId)}`, {
      method: 'PUT',
      body: JSON.stringify(payload),
    }),
  listTenantApiKeys: (tenantId: string) =>
    request<TenantApiKeyView[]>(`/api/v1/tenants/${encodeURIComponent(tenantId)}/api-keys`),
  createTenantApiKey: (tenantId: string, payload: CreateApiKeyRequest) =>
    request<CreateApiKeyResponse>(`/api/v1/tenants/${encodeURIComponent(tenantId)}/api-keys`, {
      method: 'POST',
      body: JSON.stringify(payload),
    }),
  revokeTenantApiKey: (tenantId: string, keyId: string) =>
    request<{ id: string; isRevoked: boolean }>(
      `/api/v1/tenants/${encodeURIComponent(tenantId)}/api-keys/${encodeURIComponent(keyId)}/revoke`,
      { method: 'POST' }
    ),

  // Audit Logs
  listAuditLogs: (limit = 100) =>
    request<AuditLogEntry[]>(`/api/v1/audit-logs?limit=${encodeURIComponent(String(limit))}`),

  // Templates
  listTemplates: () => request<TemplateView[]>('/api/v1/templates'),
  createTemplate: (payload: CreateTemplateRequest) =>
    request<TemplateView>('/api/v1/templates', {
      method: 'POST',
      body: JSON.stringify(payload),
    }),
  createTemplateVersion: (templateId: string, payload: CreateTemplateVersionRequest) =>
    request<TemplateVersionView>(`/api/v1/templates/${encodeURIComponent(templateId)}/versions`, {
      method: 'POST',
      body: JSON.stringify(payload),
    }),
  deleteTemplate: (templateId: string) =>
    request<void>(`/api/v1/templates/${encodeURIComponent(templateId)}`, {
      method: 'DELETE',
    }),

  // Warm Pools
  listWarmPools: () => request<WarmPoolView[]>('/api/v1/warm-pools'),
  createWarmPool: (payload: CreateWarmPoolRequest) =>
    request<WarmPoolView>('/api/v1/warm-pools', {
      method: 'POST',
      body: JSON.stringify(payload),
    }),
  updateWarmPool: (id: string, payload: UpdateWarmPoolRequest) =>
    request<WarmPoolView>(`/api/v1/warm-pools/${encodeURIComponent(id)}`, {
      method: 'PUT',
      body: JSON.stringify(payload),
    }),
  reconcileWarmPool: (id: string) =>
    request<WarmPoolView>(`/api/v1/warm-pools/${encodeURIComponent(id)}/reconcile`, {
      method: 'POST',
    }),
  deleteWarmPool: (id: string) =>
    request<void>(`/api/v1/warm-pools/${encodeURIComponent(id)}`, {
      method: 'DELETE',
    }),

  // Instances
  listInstances: (tenantId?: string) =>
    request<InstanceView[]>(
      tenantId ? `/api/v1/instances?tenantId=${encodeURIComponent(tenantId)}` : '/api/v1/instances'
    ),
  getInstance: (id: string) => request<InstanceView>(`/api/v1/instances/${encodeURIComponent(id)}`),
  createInstance: (payload: CreateInstanceRequest) =>
    request<InstanceView>('/api/v1/instances', {
      method: 'POST',
      body: JSON.stringify(payload),
    }),
  deleteInstance: (id: string) =>
    request<void>(`/api/v1/instances/${encodeURIComponent(id)}`, {
      method: 'DELETE',
    }),
  pauseInstance: (id: string) =>
    request<InstanceView>(`/api/v1/instances/${encodeURIComponent(id)}/pause`, { method: 'POST' }),
  resumeInstance: (id: string) =>
    request<InstanceView>(`/api/v1/instances/${encodeURIComponent(id)}/resume`, { method: 'POST' }),
  restartInstance: (id: string) =>
    request<InstanceView>(`/api/v1/instances/${encodeURIComponent(id)}/restart`, {
      method: 'POST',
    }),
  snapshotInstance: (id: string, payload: CreateInstanceSnapshotRequest) =>
    request<CreateInstanceSnapshotResponse>(`/api/v1/instances/${encodeURIComponent(id)}/snapshot`, {
      method: 'POST',
      body: JSON.stringify(payload),
    }),
  execInstance: (id: string, payload: ExecuteCommandRequest) =>
    request<ExecuteCommandResponse>(`/api/v1/instances/${encodeURIComponent(id)}/exec`, {
      method: 'POST',
      body: JSON.stringify(payload),
    }),
  listInstanceFiles: (id: string, path = '/') =>
    request<ListFilesResponse>(
      `/api/v1/instances/${encodeURIComponent(id)}/files?path=${encodeURIComponent(path)}`
    ),
  readInstanceFile: (id: string, path: string) =>
    request<ReadFileResponse>(
      `/api/v1/instances/${encodeURIComponent(id)}/files/content?path=${encodeURIComponent(path)}`
    ),
  writeInstanceFile: (id: string, payload: WriteFileRequest) =>
    request<{ success: boolean }>(`/api/v1/instances/${encodeURIComponent(id)}/files/content`, {
      method: 'POST',
      body: JSON.stringify(payload),
    }),
  searchInstanceFiles: (id: string, payload: SearchFilesRequest) =>
    request<SearchFilesResponse>(`/api/v1/instances/${encodeURIComponent(id)}/files/search`, {
      method: 'POST',
      body: JSON.stringify(payload),
    }),
  getInstanceLogs: (id: string, tail = 200) =>
    request<SandboxLogsResponse>(
      `/api/v1/instances/${encodeURIComponent(id)}/logs?tail=${encodeURIComponent(String(tail))}`
    ),
  getInstanceStats: (id: string) =>
    request<SandboxUsageResponse>(`/api/v1/instances/${encodeURIComponent(id)}/stats`),
  getInstancePreview: (id: string, port: number) =>
    request<InstancePreviewAccessResponse>(
      `/api/v1/instances/${encodeURIComponent(id)}/previews/${encodeURIComponent(String(port))}`
    ),
};
