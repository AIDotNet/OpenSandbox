namespace OpenSandbox.Contracts;

public sealed class PingResponse
{
    public NodeHostTelemetry? Host { get; set; }
}

public sealed class NodeHostTelemetry
{
    public int CpuCores { get; set; }
    public double? CpuUsagePercent { get; set; }
    public long TotalMemoryMiB { get; set; }
    public long AvailableMemoryMiB { get; set; }
    public long TotalSwapMiB { get; set; }
    public long AvailableSwapMiB { get; set; }
    public double LoadAverage1m { get; set; }
    public double? LoadAverage5m { get; set; }
    public double? LoadAverage15m { get; set; }
    public long DiskTotalGiB { get; set; }
    public long DiskAvailableGiB { get; set; }
    public long? UptimeSeconds { get; set; }
}

public sealed class ImageSpec
{
    public string Uri { get; set; } = string.Empty;
}

public sealed class ResourceLimits
{
    public string? Cpu { get; set; }
    public string? Memory { get; set; }
    public long? PidsLimit { get; set; }
    public string? StorageSize { get; set; }
}

public sealed class HostVolume
{
    public string Path { get; set; } = string.Empty;
}

public sealed class ManagedVolume
{
    public string Name { get; set; } = string.Empty;
    public int? SizeGb { get; set; }
    public string? S3SyncPolicy { get; set; }
}

public sealed class VolumeSpec
{
    public string Name { get; set; } = string.Empty;
    public string MountPath { get; set; } = string.Empty;
    public bool? ReadOnly { get; set; }
    public string? SubPath { get; set; }
    public HostVolume? Host { get; set; }
    public ManagedVolume? Managed { get; set; }
}

public sealed class NetworkRule
{
    public string Action { get; set; } = "Allow";
    public string Target { get; set; } = string.Empty;
}

public sealed class NetworkPolicy
{
    public string? DefaultAction { get; set; }
    public List<NetworkRule>? EgressRules { get; set; }
    public bool? BlockCloudMetadata { get; set; }
}

public sealed class CreateSandboxRequest
{
    public ImageSpec? Image { get; set; }
    public List<string>? Entrypoint { get; set; }
    public int Timeout { get; set; }
    public bool NeverExpires { get; set; }
    public ResourceLimits? ResourceLimits { get; set; }
    public Dictionary<string, string>? Env { get; set; }
    public Dictionary<string, string>? Metadata { get; set; }
    public NetworkPolicy? NetworkPolicy { get; set; }
    public List<VolumeSpec>? Volumes { get; set; }
    public string? Runtime { get; set; }
    public string? RestartPolicy { get; set; }

    /// <summary>
    /// Optional container hostname. Must be a valid DNS label (1-63 chars, letters/digits/hyphens,
    /// not starting or ending with a hyphen). Defaults to the Docker container short id when omitted.
    /// </summary>
    public string? Hostname { get; set; }
    public Dictionary<string, object?>? Extensions { get; set; }
}

public sealed class StopSandboxRequest
{
    public int? TimeoutSeconds { get; set; }
}

public sealed class UpdateSandboxResourcesRequest
{
    public string? Cpu { get; set; }
    public string? Memory { get; set; }
    public long? PidsLimit { get; set; }
}

public sealed class ThrottleSandboxRequest
{
    /// <summary>
    /// Target egress bandwidth limit in Mbps. Null or &lt;= 0 removes throttling.
    /// </summary>
    public int? BandwidthMbps { get; set; }
}

public sealed class ThrottleSandboxResponse
{
    public string SandboxId { get; set; } = string.Empty;
    public int? BandwidthMbps { get; set; }
    public bool AppliedOnHost { get; set; }
    public string? InterfaceName { get; set; }
    public string? Message { get; set; }
}

public sealed class SandboxStatus
{
    public string State { get; set; } = string.Empty;
    public string? Reason { get; set; }
    public string? Message { get; set; }
}

public sealed class SandboxInfoResponse
{
    public string Id { get; set; } = string.Empty;
    public string? ContainerId { get; set; }
    public ImageSpec? Image { get; set; }
    public List<string> Entrypoint { get; set; } = new();
    public Dictionary<string, string>? Metadata { get; set; }
    public SandboxStatus? Status { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public bool NeverExpires { get; set; }
    public NetworkPolicy? NetworkPolicy { get; set; }
}

public sealed class CreateSandboxResponse
{
    public string Id { get; set; } = string.Empty;
    public string? ContainerId { get; set; }
    public SandboxStatus? Status { get; set; }
    public Dictionary<string, string>? Metadata { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public bool NeverExpires { get; set; }
    public List<string> Entrypoint { get; set; } = new();
    public NetworkPolicy? NetworkPolicy { get; set; }
}

public sealed class PaginationInfo
{
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalItems { get; set; }
    public int TotalPages { get; set; }
    public bool HasNextPage { get; set; }
}

public sealed class ListSandboxesResponse
{
    public List<SandboxInfoResponse> Items { get; set; } = new();
    public PaginationInfo Pagination { get; set; } = new();
}

public sealed class RenewSandboxExpirationRequest
{
    public string? ExpiresAt { get; set; }
}

public sealed class RenewSandboxExpirationResponse
{
    public DateTimeOffset? ExpiresAt { get; set; }
    public bool NeverExpires { get; set; }
}

public sealed class CreateSandboxSnapshotRequest
{
    public string Repository { get; set; } = string.Empty;
    public string? Tag { get; set; }
    public string? Comment { get; set; }
    public bool PauseContainer { get; set; } = true;
}

public sealed class CreateSandboxSnapshotResponse
{
    public string ImageId { get; set; } = string.Empty;
    public string ImageUri { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}


/// <summary>Request to redirect a sandbox's outbound TCP traffic through an upstream SOCKS5 proxy (null clears).</summary>
public sealed class SetEgressProxyRequest
{
    public string? ProxyUrl { get; set; }
}

/// <summary>Result of an egress-proxy change.</summary>
public sealed class SandboxEgressProxyResponse
{
    public string SandboxId { get; set; } = string.Empty;

    public string? ProxyUrl { get; set; }

    public bool AppliedOnHost { get; set; }

    public string? Message { get; set; }
}
