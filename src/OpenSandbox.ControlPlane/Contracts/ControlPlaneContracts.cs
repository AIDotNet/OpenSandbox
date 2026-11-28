namespace OpenSandbox.ControlPlane.Contracts;

public sealed class TemplatePortSpec
{
    public string Name { get; set; } = "web";
    public int Port { get; set; }
    public string Protocol { get; set; } = "http";
    public bool PublicPreview { get; set; } = true;
}

public sealed class TemplateParameterSpec
{
    public string Name { get; set; } = string.Empty;
    public string? Label { get; set; }
    public bool Required { get; set; }
    public string? DefaultValue { get; set; }
    public bool IsSecret { get; set; }
    public List<string>? AllowedValues { get; set; }
}

public sealed class TemplateFileSpec
{
    public string Path { get; set; } = string.Empty;
    public string ContentTemplate { get; set; } = string.Empty;
}

public sealed class CreateTenantRequest
{
    public string Slug { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int? MaxConcurrentSandboxes { get; set; }
    public string? MaxTotalCpu { get; set; }
    public string? MaxTotalMemory { get; set; }
    public string? MaxSandboxCpu { get; set; }
    public string? MaxSandboxMemory { get; set; }
    public int? MaxTimeoutSeconds { get; set; }
    public bool? AllowNeverExpires { get; set; }
    public int? IdleAutoPauseMinutes { get; set; }
}

public sealed class UpdateTenantQuotaRequest
{
    public string? Name { get; set; }
    public bool? IsEnabled { get; set; }
    public int? MaxConcurrentSandboxes { get; set; }
    public string? MaxTotalCpu { get; set; }
    public string? MaxTotalMemory { get; set; }
    public string? MaxSandboxCpu { get; set; }
    public string? MaxSandboxMemory { get; set; }
    public int? MaxTimeoutSeconds { get; set; }
    public bool? AllowNeverExpires { get; set; }
    public int? IdleAutoPauseMinutes { get; set; }
}

public sealed class CreateApiKeyRequest
{
    public string Name { get; set; } = string.Empty;
    public string Role { get; set; } = "Developer";
    public DateTimeOffset? ExpiresAt { get; set; }
}

public sealed class RegisterNodeRequest
{
    public string Name { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    public string ApiToken { get; set; } = string.Empty;
    public string? Region { get; set; }
    public string? Zone { get; set; }
    public Dictionary<string, string>? Labels { get; set; }
    public string? CapacityCpu { get; set; }
    public string? CapacityMemory { get; set; }
    public int? MaxSandboxes { get; set; }
}

public sealed class UpdateNodeRequest
{
    public string? BaseUrl { get; set; }
    public string? ApiToken { get; set; }
    public string? Region { get; set; }
    public string? Zone { get; set; }
    public Dictionary<string, string>? Labels { get; set; }
    public string? CapacityCpu { get; set; }
    public string? CapacityMemory { get; set; }
    public int? MaxSandboxes { get; set; }
    public string? Status { get; set; }
}

public sealed class CreateTemplateRequest
{
    public Guid? TenantId { get; set; }
    public string Slug { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool IsEnabled { get; set; } = true;
}

public sealed class CreateTemplateVersionRequest
{
    public string Version { get; set; } = "v1";
    public string Image { get; set; } = string.Empty;
    public List<string>? Entrypoint { get; set; }
    public string? DefaultCpu { get; set; }
    public string? DefaultMemory { get; set; }
    public int? DefaultTimeoutSeconds { get; set; }
    public bool AllowNeverExpires { get; set; }
    public string? NetworkPolicyAction { get; set; }
    public Dictionary<string, string>? NodeSelector { get; set; }
    public List<TemplatePortSpec>? Ports { get; set; }
    public List<TemplateParameterSpec>? Parameters { get; set; }
    public Dictionary<string, string>? EnvTemplates { get; set; }
    public List<TemplateFileSpec>? FileTemplates { get; set; }
    public string? WorkspaceMountPath { get; set; }
    public bool SetAsCurrent { get; set; } = true;
}

public sealed class CreateInstanceRequest
{
    public Guid? TenantId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Slug { get; set; }

    /// <summary>
    /// Template ID or Slug. Either TemplateId/TemplateSlug OR Image must be supplied.
    /// </summary>
    public Guid? TemplateId { get; set; }
    public string? TemplateSlug { get; set; }
    public string? TemplateVersion { get; set; }

    /// <summary>
    /// Direct image override when not using a template.
    /// </summary>
    public string? Image { get; set; }
    public List<string>? Entrypoint { get; set; }
    public string? Cpu { get; set; }
    public string? Memory { get; set; }
    public long? PidsLimit { get; set; }
    public string? StorageSize { get; set; }
    public string? Runtime { get; set; }
    public string? RestartPolicy { get; set; }
    public string? Pool { get; set; }
    public int? ManagedVolumeSizeGb { get; set; }
    public string? ManagedVolumeMountPath { get; set; }
    public string? ManagedVolumeName { get; set; }
    public int? TimeoutSeconds { get; set; }
    public bool? NeverExpires { get; set; }
    public string? NetworkPolicyAction { get; set; }
    public List<TemplatePortSpec>? Ports { get; set; }
    public Dictionary<string, string>? Parameters { get; set; }
    public Dictionary<string, string>? Env { get; set; }
    public Dictionary<string, string>? NodeSelector { get; set; }
    public string? PreferredRegion { get; set; }
    public Guid? PreferredNodeId { get; set; }
}

public sealed class StartInstanceRequest
{
    /// <summary>
    /// Paid-pool opt-in allowing cold recovery from the last synced S3 snapshot when the original node is unavailable.
    /// </summary>
    public bool AllowFallbackSnapshot { get; set; }

    /// <summary>
    /// Optional environment variable overrides applied when recreating the container on a different node.
    /// </summary>
    public Dictionary<string, string>? EnvOverrides { get; set; }
}

public sealed class UpdateInstanceResourcesRequest
{
    public string? Cpu { get; set; }
    public string? Memory { get; set; }
    public long? PidsLimit { get; set; }
}

public sealed class ThrottleInstanceRequest
{
    /// <summary>
    /// Target egress bandwidth limit in Mbps. Null or &lt;= 0 lifts throttling.
    /// </summary>
    public int? BandwidthMbps { get; set; }
}

public sealed class CreateWarmPoolRequest
{
    public string Name { get; set; } = string.Empty;
    public Guid? TemplateId { get; set; }
    public string? TemplateSlug { get; set; }
    public string? TemplateVersion { get; set; }
    public int DesiredSize { get; set; } = 2;
    public string? Region { get; set; }
    public bool IsEnabled { get; set; } = true;
}

public sealed class UpdateWarmPoolRequest
{
    public int? DesiredSize { get; set; }
    public bool? IsEnabled { get; set; }
}

public sealed class CreateInstanceSnapshotRequest
{
    public string Repository { get; set; } = string.Empty;
    public string? Tag { get; set; }
    public string? Comment { get; set; }
    public bool PauseContainer { get; set; } = true;
    public bool SaveAsTemplateVersion { get; set; }
    public string? NewTemplateVersion { get; set; }
}
