namespace OpenSandbox.ControlPlane.Options;

public sealed class ControlPlaneOptions
{
    public const string SectionName = "ControlPlane";

    /// <summary>
    /// Database provider: "Sqlite" (default) or "PostgreSQL".
    /// </summary>
    public string DatabaseProvider { get; set; } = "Sqlite";

    /// <summary>
    /// Connection string used when DatabaseProvider is PostgreSQL (or optional override for Sqlite).
    /// </summary>
    public string? ConnectionString { get; set; }

    /// <summary>
    /// SQLite database file path (relative to ContentRoot or absolute) when DatabaseProvider is Sqlite.
    /// </summary>
    public string DatabasePath { get; set; } = "data/controlplane.db";

    /// <summary>
    /// Bootstrap platform admin API key seeded on first startup if no PlatformAdmin key exists.
    /// When empty, a random key is generated and logged once on startup.
    /// </summary>
    public string? BootstrapAdminApiKey { get; set; }

    /// <summary>
    /// Interval in seconds for background node health checks and telemetry sync.
    /// </summary>
    public int NodeHealthCheckIntervalSeconds { get; set; } = 15;

    /// <summary>
    /// Enable background node health polling service.
    /// </summary>
    public bool EnableNodeHealthPolling { get; set; } = true;

    /// <summary>
    /// Interval in seconds for checking expired instances and idle auto-pause candidates.
    /// </summary>
    public int LifecycleSweepIntervalSeconds { get; set; } = 30;
    public bool EnableLifecycleSweep { get; set; } = true;

    /// <summary>
    /// When true, idle instances are hibernated via container stop (releasing node CPU/memory reservations)
    /// rather than docker pause (which keeps memory resident).
    /// </summary>
    public bool IdleAutoStopInsteadOfPause { get; set; }
    public int WarmPoolReconcileIntervalSeconds { get; set; } = 20;
    public bool EnableWarmPoolReconcile { get; set; } = true;

    /// <summary>
    /// Scheduling strategy: "LeastAllocated" (default) or "BinPacking".
    /// </summary>
    public string SchedulingStrategy { get; set; } = "LeastAllocated";

    /// <summary>
    /// CPU overcommit multiplier applied to each node's CapacityCpuMillis during scheduling, wake, and resize.
    /// Defaults to 8.0 (8x CPU overcommit). Values &lt;= 0 disable hard CPU capacity rejection; 1.0 enforces strict 1:1 capacity.
    /// </summary>
    public double CpuOvercommitRatio { get; set; } = 8.0;

    /// <summary>
    /// Memory overcommit multiplier applied to each node's CapacityMemoryMiB during scheduling, wake, and resize.
    /// Defaults to 8.0 (8x memory overcommit). Values &lt;= 0 disable hard memory capacity rejection; 1.0 enforces strict 1:1 capacity.
    /// </summary>
    public double MemoryOvercommitRatio { get; set; } = 8.0;

    /// <summary>
    /// Optional per-pool scheduling overrides (e.g. "free" with higher overcommit + BinPacking, "paid" with lower overcommit + LeastAllocated).
    /// </summary>
    public Dictionary<string, PoolSchedulingPolicy> PoolPolicies { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Minimum live host available physical memory (MiB) required to schedule a new or waking sandbox when telemetry is available.
    /// Set &lt;= 0 to disable.
    /// </summary>
    public long MinNodeAvailableMemoryMiB { get; set; } = 1024;

    /// <summary>
    /// Minimum live host available volume disk space (GiB) required to schedule a new or waking sandbox when telemetry is available.
    /// Set &lt;= 0 to disable.
    /// </summary>
    public long MinNodeAvailableDiskGiB { get; set; } = 15;

    public (double CpuOvercommitRatio, double MemoryOvercommitRatio, string Strategy) ResolveSchedulingPolicy(string? pool)
    {
        if (!string.IsNullOrWhiteSpace(pool))
        {
            var trimmed = pool.Trim();
            foreach (var (key, policy) in PoolPolicies)
            {
                if (string.Equals(key, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return (
                        policy.CpuOvercommitRatio ?? CpuOvercommitRatio,
                        policy.MemoryOvercommitRatio ?? MemoryOvercommitRatio,
                        string.IsNullOrWhiteSpace(policy.Strategy) ? SchedulingStrategy : policy.Strategy.Trim());
                }
            }
        }

        return (CpuOvercommitRatio, MemoryOvercommitRatio, SchedulingStrategy);
    }

    public PreviewGatewayOptions Preview { get; set; } = new();
    public OidcAuthOptions Oidc { get; set; } = new();
    public S3StorageOptions S3 { get; set; } = new();
    public VolumeCacheEvictionOptions VolumeEviction { get; set; } = new();
}

public sealed class PoolSchedulingPolicy
{
    public double? CpuOvercommitRatio { get; set; }
    public double? MemoryOvercommitRatio { get; set; }
    public string? Strategy { get; set; }
}

public sealed class VolumeCacheEvictionOptions
{
    /// <summary>
    /// Enables LRU eviction of local cached free-pool volumes &amp; stopped containers that are durably synced to S3.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Maximum number of local cached (hibernated + S3-synced) free-pool volumes retained per node before oldest are evicted.
    /// Set &lt;= 0 to disable count-based eviction.
    /// </summary>
    public int MaxCachedVolumesPerNode { get; set; } = 100;

    /// <summary>
    /// Evict local cached free-pool volumes whose last sync is older than this age in minutes.
    /// Set &lt;= 0 to disable age-based eviction.
    /// </summary>
    public int MaxCachedVolumeAgeMinutes { get; set; } = 7 * 24 * 60;
}

public sealed class S3StorageOptions
{
    public bool Enabled { get; set; }
    public string Endpoint { get; set; } = string.Empty;
    public string Bucket { get; set; } = string.Empty;
    public string Region { get; set; } = "us-east-1";
    public string AccessKeyId { get; set; } = string.Empty;
    public string SecretAccessKey { get; set; } = string.Empty;
    public string? SessionToken { get; set; }
    public bool UsePathStyle { get; set; } = true;
    public string Prefix { get; set; } = "volumes";

    /// <summary>
    /// Optional 32-byte Base64 master key used to derive per-volume AES-256-GCM encryption keys via HKDF-SHA256.
    /// </summary>
    public string? MasterEncryptionKeyBase64 { get; set; }

    /// <summary>
    /// Pools that automatically push managed volumes to S3 on stop and allow cross-node cold wake on start.
    /// </summary>
    public List<string> HibernateToS3Pools { get; set; } = ["free"];
}

public sealed class PreviewGatewayOptions
{
    public string? BaseDomain { get; set; }
    public string? Scheme { get; set; }
    public int SignedUrlLifetimeMinutes { get; set; } = 30;
    public string? SigningSecret { get; set; }
    public int ActivityTimeoutMinutes { get; set; } = 10;

    /// <summary>
    /// When true, incoming preview requests to an idle-paused instance automatically resume it before forwarding.
    /// </summary>
    public bool AutoWakePausedInstances { get; set; } = true;
}

public sealed class OidcAuthOptions
{
    public bool Enabled { get; set; }
    public string? Authority { get; set; }
    public string? Audience { get; set; }
    public bool RequireHttpsMetadata { get; set; } = true;

    /// <summary>
    /// Optional HS256 symmetric signing key for internal JWT issuers (when Authority discovery is not used).
    /// </summary>
    public string? SymmetricSigningKey { get; set; }

    public string? ValidIssuer { get; set; }
    public string TenantClaimType { get; set; } = "tenant";
    public string RoleClaimType { get; set; } = "role";
    public string ActorClaimType { get; set; } = "preferred_username";
    public string DefaultTenantSlug { get; set; } = "default";
    public string DefaultRole { get; set; } = "Developer";
}
