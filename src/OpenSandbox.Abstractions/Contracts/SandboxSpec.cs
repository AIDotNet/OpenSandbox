namespace OpenSandbox.Abstractions.Contracts;

public sealed class SandboxImageReference
{
    public string Uri { get; set; } = string.Empty;
}

public sealed class SandboxResourceLimits
{
    public string? Cpu { get; set; }
    public string? Memory { get; set; }
    public long? PidsLimit { get; set; }
    public string? StorageSize { get; set; }
}

public sealed class SandboxHostVolume
{
    public string Path { get; set; } = string.Empty;
}

public sealed class SandboxManagedVolume
{
    public string Name { get; set; } = string.Empty;
    public int? SizeGb { get; set; }
    public string? S3SyncPolicy { get; set; }
}

public sealed class SandboxVolumeSpec
{
    public string Name { get; set; } = string.Empty;
    public string MountPath { get; set; } = string.Empty;
    public bool? ReadOnly { get; set; }
    public string? SubPath { get; set; }
    public SandboxHostVolume? Host { get; set; }
    public SandboxManagedVolume? Managed { get; set; }
}

public sealed class SandboxNetworkRule
{
    /// <summary>
    /// "Allow" or "Deny" (case-insensitive).
    /// </summary>
    public string Action { get; set; } = "Allow";

    /// <summary>
    /// Domain, wildcard domain (e.g. "*.github.com"), IP, or CIDR (e.g. "169.254.169.254/32").
    /// </summary>
    public string Target { get; set; } = string.Empty;
}

public sealed class SandboxNetworkPolicy
{
    /// <summary>
    /// Allowed values (case-insensitive):
    /// - "Allow":    default Docker bridge network, outbound access allowed (previous behavior)
    /// - "Deny":     run with --network none, no networking at all
    /// - "Internal": attach to an internal Docker network, no outbound access
    /// - "Egress":   attach to the managed egress bridge network (e.g. osb-cloud) without publishing host ports
    /// </summary>
    public string DefaultAction { get; set; } = "Allow";

    /// <summary>
    /// Optional ordered list of egress allow/deny rules evaluated by egress proxy / policy engines.
    /// </summary>
    public List<SandboxNetworkRule>? EgressRules { get; set; }

    /// <summary>
    /// When true, blocks cloud instance metadata endpoints (e.g. 169.254.169.254, metadata.google.internal).
    /// </summary>
    public bool? BlockCloudMetadata { get; set; }
}

public enum SandboxNetworkMode
{
    Bridge,
    None,
    Internal,
    Egress
}
