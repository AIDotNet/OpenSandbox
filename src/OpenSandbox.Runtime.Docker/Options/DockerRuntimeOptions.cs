namespace OpenSandbox.Runtime.Docker.Options;

public sealed class DockerRuntimeOptions
{
    public const string SectionName = "DockerRuntime";

    /// <summary>
    /// Docker Engine endpoint URI (e.g. unix:///var/run/docker.sock, npipe:////./pipe/docker_engine, http://127.0.0.1:2375).
    /// When empty, falls back to DOCKER_HOST environment variable, then platform default socket/pipe.
    /// </summary>
    public string? Endpoint { get; set; }

    /// <summary>
    /// Docker Engine REST API version prefix (e.g. v1.44).
    /// </summary>
    public string ApiVersion { get; set; } = "v1.44";

    /// <summary>
    /// Name of the shared Docker network used by sandboxes created with networkPolicy.defaultAction = "Internal".
    /// Created on demand with --internal (no outbound access).
    /// </summary>
    public string InternalNetworkName { get; set; } = "opensandbox-internal";

    /// <summary>
    /// Name of the managed egress Docker bridge network used when networkPolicy.defaultAction = "Egress"
    /// (typically governed by host nftables rules such as osb-cloud).
    /// </summary>
    public string EgressNetworkName { get; set; } = "osb-cloud";

    /// <summary>
    /// When true, sandboxes using networkPolicy.defaultAction = "Internal" receive a dedicated per-sandbox
    /// internal Docker network ("opensandbox-net-{id}") to prevent lateral container-to-container traffic.
    /// </summary>
    public bool IsolateInternalNetworkPerSandbox { get; set; }

    /// <summary>
    /// Proxy upstream resolution mode: Auto (published port first, then container IP for dynamic ports),
    /// ContainerIp (always route to container IP), or PublishedPort (only pre-published ports).
    /// </summary>
    public string ProxyResolutionMode { get; set; } = "Auto";

    /// <summary>
    /// Maximum allowed file size in bytes for ReadFile / WriteFile operations. Default 50 MiB.
    /// </summary>
    public long MaxFileSizeBytes { get; set; } = 50 * 1024 * 1024;

    /// <summary>
    /// Optional allowlist of host directory roots permitted for bind mounts.
    /// When empty and AllowUnrestrictedHostVolumes is false, host bind mounts are rejected.
    /// </summary>
    public List<string> AllowedHostVolumeRoots { get; set; } = [];

    /// <summary>
    /// Explicit opt-in to permit host bind mounts without AllowedHostVolumeRoots filtering. Not recommended in production.
    /// </summary>
    public bool AllowUnrestrictedHostVolumes { get; set; }

    /// <summary>
    /// Ports pre-published to random host ports when creating containers on non-isolated networks.
    /// Additional ports remain reachable dynamically via container IP when ProxyResolutionMode is Auto or ContainerIp.
    /// </summary>
    public List<int> PublishedPorts { get; set; } =
    [
        80,
        443,
        3000,
        4173,
        5000,
        5050,
        5173,
        8000,
        8080,
        8081,
        8787
    ];

    public DockerSecurityOptions Security { get; set; } = new();

    public ManagedVolumeOptions Volumes { get; set; } = new();
}

public sealed class ManagedVolumeOptions
{
    /// <summary>
    /// Host root directory where managed persistent sandbox volumes are stored.
    /// Relative paths are resolved against the current working directory.
    /// </summary>
    public string RootPath { get; set; } = "data/volumes";

    /// <summary>
    /// Enables Linux XFS project quota enforcement (<c>xfs_quota</c>) for managed volumes.
    /// </summary>
    public bool EnableXfsQuota { get; set; }

    /// <summary>
    /// When true and <see cref="EnableXfsQuota"/> is enabled, fails volume creation/resize if <c>xfs_quota</c>
    /// cannot be applied (for example on non-XFS filesystems). When false, logs a warning and continues.
    /// </summary>
    public bool RequireXfsQuota { get; set; }

    /// <summary>
    /// Starting numeric project ID allocated to managed volumes when XFS project quotas are enabled.
    /// </summary>
    public int XfsProjectIdStart { get; set; } = 10000;

    /// <summary>
    /// Default managed volume quota in GiB when not specified by the caller.
    /// </summary>
    public int DefaultSizeGb { get; set; } = 20;

    /// <summary>
    /// Maximum permitted managed volume quota in GiB.
    /// </summary>
    public int MaxSizeGb { get; set; } = 1024;

    /// <summary>
    /// HTTP timeout in seconds for S3 snapshot upload/download calls.
    /// </summary>
    public int S3TimeoutSeconds { get; set; } = 300;
}

public sealed class DockerSecurityOptions
{
    /// <summary>
    /// Drops all Linux capabilities (--cap-drop=ALL) by default.
    /// </summary>
    public bool DropAllCapabilities { get; set; } = true;

    /// <summary>
    /// Prevents processes from gaining new privileges (--security-opt=no-new-privileges:true).
    /// </summary>
    public bool NoNewPrivileges { get; set; } = true;

    /// <summary>
    /// Maximum number of PIDs inside the container to mitigate fork bombs. Null or &lt;= 0 disables.
    /// </summary>
    public long? PidsLimit { get; set; } = 256;

    /// <summary>
    /// When true and a memory limit is configured, sets MemorySwap equal to Memory to disable swap overflow.
    /// </summary>
    public bool DisableSwap { get; set; } = true;

    /// <summary>
    /// Mounts the container root filesystem as read-only when true.
    /// </summary>
    public bool ReadonlyRootfs { get; set; }

    /// <summary>
    /// Optional OCI runtime name (e.g. "runsc" for gVisor, "kata-runtime" for Kata Containers).
    /// </summary>
    public string? Runtime { get; set; }

    /// <summary>
    /// Optional default user inside the container (e.g. "1000:1000").
    /// </summary>
    public string? DefaultUser { get; set; }

    /// <summary>
    /// Blocks well-known cloud metadata hostnames via container ExtraHosts by default.
    /// </summary>
    public bool BlockCloudMetadata { get; set; } = true;

    /// <summary>
    /// Optional HTTP/HTTPS egress proxy endpoint injected as HTTP_PROXY/HTTPS_PROXY when egress rules are configured.
    /// </summary>
    public string? EgressProxyEndpoint { get; set; }
}
