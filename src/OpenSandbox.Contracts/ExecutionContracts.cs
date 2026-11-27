namespace OpenSandbox.Contracts;

public sealed class SandboxUsageResponse
{
    public decimal? CpuPercent { get; set; }
    public decimal? MemoryPercent { get; set; }
    public string? CpuLimit { get; set; }
    public string? MemoryUsage { get; set; }
    public string? MemoryLimit { get; set; }
    public DateTimeOffset CollectedAt { get; set; }
}

public sealed class ExecuteCommandRequest
{
    public string Command { get; set; } = string.Empty;
    public string? WorkingDirectory { get; set; }
    public Dictionary<string, string>? Env { get; set; }
    public int? TimeoutSeconds { get; set; }
    public string? User { get; set; }
}

public sealed class ExecuteCommandResponse
{
    public int ExitCode { get; set; }
    public string StdOut { get; set; } = string.Empty;
    public string StdErr { get; set; } = string.Empty;
}

public sealed class ExecuteCommandStreamEvent
{
    public string Type { get; set; } = "stdout";
    public string? Data { get; set; }
    public int? ExitCode { get; set; }
}

public sealed class SandboxLogsResponse
{
    public List<string> Lines { get; set; } = new();
}
