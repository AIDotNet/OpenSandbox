namespace OpenSandbox.Abstractions.Contracts;

public sealed class SandboxRuntimeState
{
    public string State { get; set; } = SandboxStateNames.Error;
    public string? Reason { get; set; }
    public string? Message { get; set; }
    public string? ContainerId { get; set; }
    public string? IpAddress { get; set; }
}

public sealed class SandboxRuntimeUsage
{
    public decimal? CpuPercent { get; set; }
    public decimal? MemoryPercent { get; set; }
    public string? MemoryUsage { get; set; }
    public string? MemoryLimit { get; set; }
    public DateTimeOffset CollectedAt { get; set; }
}

public sealed class SandboxCommandRequest
{
    public string Command { get; set; } = string.Empty;
    public string? WorkingDirectory { get; set; }
    public Dictionary<string, string>? Env { get; set; }
    public int? TimeoutSeconds { get; set; }
    public string? User { get; set; }
}

public sealed class SandboxCommandResult
{
    public int ExitCode { get; set; }
    public string StdOut { get; set; } = string.Empty;
    public string StdErr { get; set; } = string.Empty;
}

public sealed class SandboxCommandStreamEvent
{
    /// <summary>
    /// "stdout", "stderr", or "exit".
    /// </summary>
    public string Type { get; set; } = "stdout";
    public string? Data { get; set; }
    public int? ExitCode { get; set; }
}

public sealed class SandboxSnapshotRequest
{
    public string Repository { get; set; } = string.Empty;
    public string Tag { get; set; } = "latest";
    public string? Comment { get; set; }
    public bool PauseContainer { get; set; } = true;
}

public sealed class SandboxSnapshotResult
{
    public string ImageId { get; set; } = string.Empty;
    public string ImageUri { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class SandboxProxyTarget
{
    public string BaseUri { get; set; } = string.Empty;
    public int Port { get; set; }
    public bool IsContainerIp { get; set; }
}

public sealed class SandboxManagedContainer
{
    public string SandboxId { get; set; } = string.Empty;
    public string ContainerId { get; set; } = string.Empty;
    public string ContainerName { get; set; } = string.Empty;
    public string State { get; set; } = SandboxStateNames.Error;
    public string? Reason { get; set; }
    public string? Message { get; set; }
}

public sealed class SandboxRuntimeEvent
{
    public string? SandboxId { get; set; }
    public string? ContainerId { get; set; }
    public string? ContainerName { get; set; }
    public string Action { get; set; } = string.Empty;
    public string? State { get; set; }
    public string? Reason { get; set; }
    public string? Message { get; set; }
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
}
