export type PlatformRole = 'PlatformAdmin' | 'TenantAdmin' | 'Developer' | 'Viewer';
export type NodeStatus = 'Active' | 'Cordoned' | 'Draining';
export type NodeHealthStatus = 'Unknown' | 'Healthy' | 'Unhealthy';

export interface ApiErrorBody {
  error?: {
    code?: string;
    message?: string;
  };
}

export interface TemplatePortSpec {
  name: string;
  port: number;
  protocol: string;
  publicPreview: boolean;
}

export interface TemplateParameterSpec {
  name: string;
  label?: string | null;
  required: boolean;
  defaultValue?: string | null;
  isSecret: boolean;
  allowedValues?: string[] | null;
}

export interface TemplateFileSpec {
  path: string;
  contentTemplate: string;
}

export interface TenantQuotaView {
  maxConcurrentSandboxes: number;
  maxTotalCpu: string;
  maxTotalMemory: string;
  maxSandboxCpu: string;
  maxSandboxMemory: string;
  maxTimeoutSeconds: number;
  allowNeverExpires: boolean;
  idleAutoPauseMinutes?: number | null;
}

export interface TenantView {
  id: string;
  slug: string;
  name: string;
  isEnabled: boolean;
  quota: TenantQuotaView;
  createdAt: string;
  updatedAt: string;
}

export interface CreateTenantRequest {
  slug: string;
  name: string;
  maxConcurrentSandboxes?: number;
  maxTotalCpu?: string;
  maxTotalMemory?: string;
  maxSandboxCpu?: string;
  maxSandboxMemory?: string;
  maxTimeoutSeconds?: number;
  allowNeverExpires?: boolean;
  idleAutoPauseMinutes?: number | null;
}

export interface UpdateTenantQuotaRequest {
  name?: string;
  isEnabled?: boolean;
  maxConcurrentSandboxes?: number;
  maxTotalCpu?: string;
  maxTotalMemory?: string;
  maxSandboxCpu?: string;
  maxSandboxMemory?: string;
  maxTimeoutSeconds?: number;
  allowNeverExpires?: boolean;
  idleAutoPauseMinutes?: number;
}

export interface TenantApiKeyView {
  id: string;
  tenantId?: string | null;
  name: string;
  keyPrefix: string;
  role: PlatformRole | string;
  isRevoked: boolean;
  expiresAt?: string | null;
  lastUsedAt?: string | null;
  createdAt: string;
}

export interface CreateApiKeyRequest {
  name: string;
  role: PlatformRole;
  expiresAt?: string | null;
}

export interface CreateApiKeyResponse {
  id: string;
  tenantId?: string | null;
  name: string;
  keyPrefix: string;
  role: string;
  expiresAt?: string | null;
  createdAt: string;
  apiKey: string;
}

export interface NodeView {
  id: string;
  name: string;
  baseUrl: string;
  hasApiToken: boolean;
  region: string;
  zone: string;
  labels: Record<string, string>;
  capacityCpu: string;
  capacityMemory: string;
  maxSandboxes: number;
  allocatedCpu: string;
  allocatedMemory: string;
  activeSandboxes: number;
  status: NodeStatus | string;
  healthStatus: NodeHealthStatus | string;
  lastHealthMessage?: string | null;
  lastCheckedAt?: string | null;
  createdAt: string;
}

export interface RegisterNodeRequest {
  name: string;
  baseUrl: string;
  apiToken: string;
  region?: string;
  zone?: string;
  labels?: Record<string, string>;
  capacityCpu?: string;
  capacityMemory?: string;
  maxSandboxes?: number;
}

export interface UpdateNodeRequest {
  baseUrl?: string;
  apiToken?: string;
  region?: string;
  zone?: string;
  labels?: Record<string, string>;
  capacityCpu?: string;
  capacityMemory?: string;
  maxSandboxes?: number;
  status?: NodeStatus;
}

export interface TemplateVersionView {
  id: string;
  version: string;
  image: string;
  entrypoint: string[];
  defaultCpu: string;
  defaultMemory: string;
  defaultTimeoutSeconds: number;
  allowNeverExpires: boolean;
  networkPolicyAction: string;
  nodeSelector: Record<string, string>;
  ports: TemplatePortSpec[];
  parameters: TemplateParameterSpec[];
  envTemplates: Record<string, string>;
  fileTemplates: TemplateFileSpec[];
  workspaceMountPath?: string | null;
  createdAt: string;
}

export interface TemplateView {
  id: string;
  tenantId?: string | null;
  isGlobal: boolean;
  slug: string;
  name: string;
  description: string;
  isEnabled: boolean;
  currentVersionId?: string | null;
  createdAt: string;
  updatedAt: string;
  versions: TemplateVersionView[];
}

export interface CreateTemplateRequest {
  tenantId?: string | null;
  slug: string;
  name: string;
  description?: string;
  isEnabled: boolean;
}

export interface CreateTemplateVersionRequest {
  version: string;
  image: string;
  entrypoint?: string[];
  defaultCpu?: string;
  defaultMemory?: string;
  defaultTimeoutSeconds?: number;
  allowNeverExpires: boolean;
  networkPolicyAction?: string;
  nodeSelector?: Record<string, string>;
  ports?: TemplatePortSpec[];
  parameters?: TemplateParameterSpec[];
  envTemplates?: Record<string, string>;
  fileTemplates?: TemplateFileSpec[];
  workspaceMountPath?: string | null;
  setAsCurrent: boolean;
}

export interface InstancePreviewView {
  name: string;
  port: number;
  protocol: string;
  publicPreview: boolean;
  url: string;
  expiresAt: string;
}

export interface InstancePreviewAccessResponse {
  id: string;
  slug: string;
  port: number;
  url: string;
  hostOrPath: string;
  expiresAt: string;
}

export interface InstanceView {
  id: string;
  slug: string;
  name: string;
  tenantId: string;
  tenantSlug?: string | null;
  nodeId: string;
  nodeName?: string | null;
  nodeRegion?: string | null;
  templateId?: string | null;
  templateVersionId?: string | null;
  sandboxId: string;
  containerId?: string | null;
  image: string;
  cpu: string;
  memory: string;
  networkPolicyAction: string;
  state: string;
  statusReason?: string | null;
  statusMessage?: string | null;
  neverExpires: boolean;
  expiresAt?: string | null;
  createdBy: string;
  createdAt: string;
  updatedAt: string;
  previews: InstancePreviewView[];
}

export interface CreateInstanceRequest {
  tenantId?: string;
  name: string;
  slug?: string;
  templateId?: string;
  templateSlug?: string;
  templateVersion?: string;
  image?: string;
  entrypoint?: string[];
  cpu?: string;
  memory?: string;
  timeoutSeconds?: number;
  neverExpires?: boolean;
  networkPolicyAction?: string;
  ports?: TemplatePortSpec[];
  parameters?: Record<string, string>;
  env?: Record<string, string>;
  nodeSelector?: Record<string, string>;
  preferredRegion?: string;
  preferredNodeId?: string;
}

export interface CreateInstanceSnapshotRequest {
  repository: string;
  tag?: string;
  comment?: string;
  pauseContainer: boolean;
  saveAsTemplateVersion: boolean;
  newTemplateVersion?: string;
}

export interface CreateInstanceSnapshotResponse {
  id: string;
  slug: string;
  imageId: string;
  imageUri: string;
  createdAt: string;
  templateVersionId?: string | null;
}

export interface ExecuteCommandRequest {
  command: string;
  workingDirectory?: string;
  env?: Record<string, string>;
  timeoutSeconds?: number;
  user?: string;
}

export interface ExecuteCommandResponse {
  exitCode: number;
  stdOut: string;
  stdErr: string;
}

export interface ExecuteCommandStreamEvent {
  type: 'stdout' | 'stderr' | 'exit' | 'error' | string;
  data?: string | null;
  exitCode?: number | null;
}

export interface FileEntryResponse {
  name: string;
  path: string;
  isDirectory: boolean;
  sizeBytes?: number | null;
  lastModifiedAt?: string | null;
}

export interface ListFilesResponse {
  path: string;
  entries: FileEntryResponse[];
}

export interface ReadFileResponse {
  path: string;
  fileName: string;
  contentBase64: string;
}

export interface WriteFileRequest {
  path: string;
  contentBase64: string;
}

export interface SearchFilesRequest {
  rootPath: string;
  namePattern?: string;
  contentPattern?: string;
  maxResults: number;
}

export interface FileSearchMatchResponse {
  path: string;
  lineNumber?: number | null;
  lineText?: string | null;
}

export interface SearchFilesResponse {
  rootPath: string;
  matches: FileSearchMatchResponse[];
}

export interface SandboxLogsResponse {
  lines: string[];
}

export interface SandboxUsageResponse {
  cpuPercent?: number | null;
  memoryPercent?: number | null;
  cpuLimit?: string | null;
  memoryUsage?: string | null;
  memoryLimit?: string | null;
  collectedAt: string;
}

export interface WarmPoolSlotView {
  id: string;
  nodeId: string;
  nodeName?: string | null;
  sandboxId: string;
  status: string;
  createdAt: string;
}

export interface WarmPoolView {
  id: string;
  name: string;
  templateId: string;
  templateSlug?: string | null;
  templateVersionId: string;
  templateVersion?: string | null;
  image?: string | null;
  desiredSize: number;
  readyCount: number;
  region?: string | null;
  isEnabled: boolean;
  createdAt: string;
  updatedAt: string;
  slots: WarmPoolSlotView[];
}

export interface CreateWarmPoolRequest {
  name: string;
  templateId?: string;
  templateSlug?: string;
  templateVersion?: string;
  desiredSize: number;
  region?: string;
  isEnabled: boolean;
}

export interface UpdateWarmPoolRequest {
  desiredSize?: number;
  isEnabled?: boolean;
}

export interface AuditLogEntry {
  id: string;
  timestamp: string;
  tenantId?: string | null;
  actor: string;
  role: string;
  action: string;
  resourceType: string;
  resourceId?: string | null;
  success: boolean;
  detail?: string | null;
}
