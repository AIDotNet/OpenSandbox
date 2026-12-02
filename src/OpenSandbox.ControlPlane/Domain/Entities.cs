namespace OpenSandbox.ControlPlane.Domain;

public enum PlatformRole
{
    PlatformAdmin = 1,
    TenantAdmin = 2,
    Developer = 3,
    Viewer = 4
}

public enum NodeStatus
{
    Active = 1,
    Cordoned = 2,
    Draining = 3
}

public enum NodeHealthStatus
{
    Unknown = 0,
    Healthy = 1,
    Unhealthy = 2
}

public enum WarmPoolSlotStatus
{
    Ready = 1,
    Claimed = 2,
    Deleting = 3
}

public sealed class Tenant
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Slug { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;

    // Resource quotas
    public int MaxConcurrentSandboxes { get; set; } = 10;
    public int MaxTotalCpuMillis { get; set; } = 8000;
    public long MaxTotalMemoryMiB { get; set; } = 16384;
    public int MaxSandboxCpuMillis { get; set; } = 4000;
    public long MaxSandboxMemoryMiB { get; set; } = 8192;
    public int MaxTimeoutSeconds { get; set; } = 86400;
    public bool AllowNeverExpires { get; set; }
    public int? IdleAutoPauseMinutes { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class TenantApiKey
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// Null for global PlatformAdmin keys; non-null for tenant-scoped keys.
    /// </summary>
    public Guid? TenantId { get; set; }
    public Tenant? Tenant { get; set; }

    public string Name { get; set; } = string.Empty;
    public string KeyPrefix { get; set; } = string.Empty;
    public string KeyHash { get; set; } = string.Empty;
    public PlatformRole Role { get; set; } = PlatformRole.Developer;
    public bool IsRevoked { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class SandboxNode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    public string ApiTokenCipherText { get; set; } = string.Empty;
    public string Region { get; set; } = "default";
    public string Zone { get; set; } = "default";
    public string LabelsJson { get; set; } = "{}";

    public int CapacityCpuMillis { get; set; } = 16000;
    public long CapacityMemoryMiB { get; set; } = 32768;
    public int MaxSandboxes { get; set; } = 50;

    public int AllocatedCpuMillis { get; set; }
    public long AllocatedMemoryMiB { get; set; }
    public int ActiveSandboxes { get; set; }

    public NodeStatus Status { get; set; } = NodeStatus.Active;
    public NodeHealthStatus HealthStatus { get; set; } = NodeHealthStatus.Unknown;
    public string? LastHealthMessage { get; set; }
    public DateTimeOffset? LastCheckedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class AppTemplate
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// Null for platform-wide shared templates; non-null for tenant-private templates.
    /// </summary>
    public Guid? TenantId { get; set; }
    public Tenant? Tenant { get; set; }

    public string Slug { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public Guid? CurrentVersionId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<AppTemplateVersion> Versions { get; set; } = [];
}

public sealed class AppTemplateVersion
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TemplateId { get; set; }
    public AppTemplate? Template { get; set; }

    public string Version { get; set; } = "v1";
    public string Image { get; set; } = string.Empty;
    public string EntrypointJson { get; set; } = "[]";
    public string DefaultCpu { get; set; } = "500m";
    public string DefaultMemory { get; set; } = "512Mi";
    public int DefaultTimeoutSeconds { get; set; } = 3600;
    public bool AllowNeverExpires { get; set; }
    public string NetworkPolicyAction { get; set; } = "Allow";
    public string NodeSelectorJson { get; set; } = "{}";
    public string PortsJson { get; set; } = "[]";
    public string ParametersJson { get; set; } = "[]";
    public string EnvTemplatesJson { get; set; } = "{}";
    public string FileTemplatesJson { get; set; } = "[]";
    public string? WorkspaceMountPath { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class SandboxInstance
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Slug { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    public Guid TenantId { get; set; }
    public Tenant? Tenant { get; set; }

    public Guid NodeId { get; set; }
    public SandboxNode? Node { get; set; }

    public Guid? TemplateId { get; set; }
    public Guid? TemplateVersionId { get; set; }

    public string SandboxId { get; set; } = string.Empty;
    public string? ContainerId { get; set; }
    public string Image { get; set; } = string.Empty;
    public string? Pool { get; set; }
    public string? Runtime { get; set; }
    public string? RestartPolicy { get; set; }
    public long? PidsLimit { get; set; }
    public string? StorageSize { get; set; }
    public int? ThrottledMbps { get; set; }
    public int CpuMillis { get; set; }
    public long MemoryMiB { get; set; }
    public string NetworkPolicyAction { get; set; } = "Allow";
    public string? EntrypointJson { get; set; }
    public string? NodeSelectorJson { get; set; }
    public string PortsJson { get; set; } = "[]";
    public string? EncryptedEnvJson { get; set; }
    public string? EncryptedSecretsJson { get; set; }

    public Guid? VolumeId { get; set; }
    public SandboxVolume? Volume { get; set; }
    public string? VolumeMountPath { get; set; }
    public bool VolumeReadOnly { get; set; }

    public string State { get; set; } = "Creating";
    public string? StatusReason { get; set; }
    public string? StatusMessage { get; set; }

    public bool NeverExpires { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset LastActivityAt { get; set; } = DateTimeOffset.UtcNow;
    public string CreatedBy { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class SandboxVolume
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Tenant? Tenant { get; set; }

    public string VolumeName { get; set; } = string.Empty;

    /// <summary>
    /// Optional business-plane correlation identifier (for example Octopus Cloud storage ID <c>sto_...</c>).
    /// </summary>
    public string? ExternalRef { get; set; }

    public string Pool { get; set; } = "free";
    public string MountPath { get; set; } = "/home/octo";
    public int SizeGb { get; set; } = 20;
    public long UsedBytes { get; set; }

    /// <summary>
    /// Node currently holding the local directory/cache for this volume; null when Detached or ArchivedOnly.
    /// </summary>
    public Guid? CurrentNodeId { get; set; }
    public SandboxNode? CurrentNode { get; set; }

    /// <summary>
    /// Monotonically increasing write generation incremented on every S3 hibernation/archive sync.
    /// </summary>
    public long Generation { get; set; }

    /// <summary>
    /// Latest generation durably persisted in S3.
    /// </summary>
    public long SyncedGeneration { get; set; }

    /// <summary>
    /// Exclusive lease holder node ID preventing split-brain mounts across nodes.
    /// </summary>
    public Guid? LeaseNodeId { get; set; }

    public string? S3SnapshotKey { get; set; }
    public string? S3SnapshotSha256 { get; set; }
    public DateTimeOffset? LastSyncedAt { get; set; }
    public DateTimeOffset? EvictedAt { get; set; }
    public string State { get; set; } = "Detached";

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class AuditLogEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
    public Guid? TenantId { get; set; }
    public string Actor { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string ResourceType { get; set; } = string.Empty;
    public string? ResourceId { get; set; }
    public bool Success { get; set; }
    public string? Detail { get; set; }
}

public sealed class TemplateWarmPool
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public Guid TemplateId { get; set; }
    public AppTemplate? Template { get; set; }
    public Guid TemplateVersionId { get; set; }
    public AppTemplateVersion? TemplateVersion { get; set; }
    public int DesiredSize { get; set; } = 2;
    public string? Region { get; set; }
    public bool IsEnabled { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<WarmPoolSlot> Slots { get; set; } = [];
}

public sealed class WarmPoolSlot
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WarmPoolId { get; set; }
    public TemplateWarmPool? WarmPool { get; set; }
    public Guid NodeId { get; set; }
    public SandboxNode? Node { get; set; }
    public string SandboxId { get; set; } = string.Empty;
    public string? ContainerId { get; set; }
    public int CpuMillis { get; set; }
    public long MemoryMiB { get; set; }
    public WarmPoolSlotStatus Status { get; set; } = WarmPoolSlotStatus.Ready;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
