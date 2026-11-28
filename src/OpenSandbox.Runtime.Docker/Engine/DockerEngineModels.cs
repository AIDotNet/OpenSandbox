using System.Text.Json.Serialization;

namespace OpenSandbox.Runtime.Docker.Engine;

internal sealed class DockerContainerCreateResponse
{
    [JsonPropertyName("Id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("Warnings")]
    public List<string>? Warnings { get; set; }
}

internal sealed class DockerContainerInspectResponse
{
    [JsonPropertyName("Id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("Name")]
    public string? Name { get; set; }

    [JsonPropertyName("Config")]
    public DockerContainerConfig? Config { get; set; }

    [JsonPropertyName("State")]
    public DockerContainerState? State { get; set; }

    [JsonPropertyName("NetworkSettings")]
    public DockerNetworkSettings? NetworkSettings { get; set; }
}

internal sealed class DockerContainerConfig
{
    [JsonPropertyName("Tty")]
    public bool Tty { get; set; }

    [JsonPropertyName("Labels")]
    public Dictionary<string, string>? Labels { get; set; }
}

internal sealed class DockerContainerState
{
    [JsonPropertyName("Status")]
    public string? Status { get; set; }

    [JsonPropertyName("Running")]
    public bool Running { get; set; }

    [JsonPropertyName("Pid")]
    public int Pid { get; set; }

    [JsonPropertyName("Paused")]
    public bool Paused { get; set; }

    [JsonPropertyName("Restarting")]
    public bool Restarting { get; set; }

    [JsonPropertyName("OOMKilled")]
    public bool OomKilled { get; set; }

    [JsonPropertyName("Dead")]
    public bool Dead { get; set; }

    [JsonPropertyName("ExitCode")]
    public int ExitCode { get; set; }

    [JsonPropertyName("Error")]
    public string? Error { get; set; }
}

internal sealed class DockerNetworkSettings
{
    [JsonPropertyName("IPAddress")]
    public string? IpAddress { get; set; }

    [JsonPropertyName("Ports")]
    public Dictionary<string, List<DockerPortBinding>?>? Ports { get; set; }

    [JsonPropertyName("Networks")]
    public Dictionary<string, DockerEndpointSettings>? Networks { get; set; }
}

internal sealed class DockerPortBinding
{
    [JsonPropertyName("HostIp")]
    public string? HostIp { get; set; }

    [JsonPropertyName("HostPort")]
    public string? HostPort { get; set; }
}

internal sealed class DockerEndpointSettings
{
    [JsonPropertyName("IPAddress")]
    public string? IpAddress { get; set; }
}

internal sealed class DockerContainerListItem
{
    [JsonPropertyName("Id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("Names")]
    public List<string>? Names { get; set; }

    [JsonPropertyName("State")]
    public string? State { get; set; }

    [JsonPropertyName("Status")]
    public string? Status { get; set; }

    [JsonPropertyName("Labels")]
    public Dictionary<string, string>? Labels { get; set; }
}

internal sealed class DockerStatsApiResponse
{
    [JsonPropertyName("cpu_stats")]
    public DockerCpuStats? CpuStats { get; set; }

    [JsonPropertyName("precpu_stats")]
    public DockerCpuStats? PreCpuStats { get; set; }

    [JsonPropertyName("memory_stats")]
    public DockerMemoryStats? MemoryStats { get; set; }
}

internal sealed class DockerCpuStats
{
    [JsonPropertyName("cpu_usage")]
    public DockerCpuUsage? CpuUsage { get; set; }

    [JsonPropertyName("system_cpu_usage")]
    public ulong? SystemCpuUsage { get; set; }

    [JsonPropertyName("online_cpus")]
    public uint? OnlineCpus { get; set; }
}

internal sealed class DockerCpuUsage
{
    [JsonPropertyName("total_usage")]
    public ulong TotalUsage { get; set; }

    [JsonPropertyName("percpu_usage")]
    public List<ulong>? PerCpuUsage { get; set; }
}

internal sealed class DockerMemoryStats
{
    [JsonPropertyName("usage")]
    public ulong? Usage { get; set; }

    [JsonPropertyName("limit")]
    public ulong? Limit { get; set; }

    [JsonPropertyName("stats")]
    public Dictionary<string, ulong>? Stats { get; set; }
}

internal sealed class DockerExecCreateResponse
{
    [JsonPropertyName("Id")]
    public string Id { get; set; } = string.Empty;
}

internal sealed class DockerExecInspectResponse
{
    [JsonPropertyName("ID")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("Running")]
    public bool Running { get; set; }

    [JsonPropertyName("Pid")]
    public int Pid { get; set; }

    [JsonPropertyName("ExitCode")]
    public int? ExitCode { get; set; }
}

internal sealed class DockerEventMessage
{
    [JsonPropertyName("Type")]
    public string? Type { get; set; }

    [JsonPropertyName("Action")]
    public string? Action { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("time")]
    public long? Time { get; set; }

    [JsonPropertyName("timeNano")]
    public long? TimeNano { get; set; }

    [JsonPropertyName("Actor")]
    public DockerEventActor? Actor { get; set; }
}

internal sealed class DockerEventActor
{
    [JsonPropertyName("ID")]
    public string? Id { get; set; }

    [JsonPropertyName("Attributes")]
    public Dictionary<string, string>? Attributes { get; set; }
}

internal sealed class DockerErrorResponse
{
    [JsonPropertyName("message")]
    public string? Message { get; set; }
}
