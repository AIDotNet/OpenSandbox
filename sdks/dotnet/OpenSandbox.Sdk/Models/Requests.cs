namespace OpenSandbox.Sdk.Models;

public sealed class ListSandboxesRequest
{
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 20;
    public IReadOnlyCollection<string>? States { get; set; }
    public IReadOnlyDictionary<string, string>? Metadata { get; set; }
}

public sealed class CreateSandboxRequest
{
    public SandboxImageReference Image { get; set; } = new();
    public List<string>? Entrypoint { get; set; }
    public int Timeout { get; set; }
    public bool NeverExpires { get; set; }
    public SandboxResourceLimits? ResourceLimits { get; set; }
    public Dictionary<string, string>? Env { get; set; }
    public Dictionary<string, string>? Metadata { get; set; }
    public SandboxNetworkPolicy? NetworkPolicy { get; set; }
    public List<SandboxVolume>? Volumes { get; set; }
    public string? Runtime { get; set; }
    public string? RestartPolicy { get; set; }
    public string? Hostname { get; set; }
    public Dictionary<string, object?>? Extensions { get; set; }
}

public sealed class UpdateSandboxResourcesRequest
{
    public string? Cpu { get; set; }
    public string? Memory { get; set; }
    public long? PidsLimit { get; set; }
}

public sealed class WriteSandboxFileRequest
{
    public string Path { get; set; } = string.Empty;
    public string ContentBase64 { get; set; } = string.Empty;
}

public sealed class CreateSandboxDirectoryRequest
{
    public string Path { get; set; } = string.Empty;
}

public sealed class MoveSandboxPathRequest
{
    public string SourcePath { get; set; } = string.Empty;
    public string DestinationPath { get; set; } = string.Empty;
}

public sealed class CopySandboxPathRequest
{
    public string SourcePath { get; set; } = string.Empty;
    public string DestinationPath { get; set; } = string.Empty;
}

public sealed class ExecuteSandboxCommandRequest
{
    public string Command { get; set; } = string.Empty;
    public string? WorkingDirectory { get; set; }
    public Dictionary<string, string>? Env { get; set; }
    public int? TimeoutSeconds { get; set; }
    public string? User { get; set; }
}

public sealed class SearchSandboxFilesRequest
{
    public string RootPath { get; set; } = "/";
    public string? NamePattern { get; set; }
    public string? ContentPattern { get; set; }
    public int MaxResults { get; set; } = 100;
}

public sealed class CreateSandboxSnapshotRequest
{
    public string Repository { get; set; } = string.Empty;
    public string? Tag { get; set; }
    public string? Comment { get; set; }
    public bool PauseContainer { get; set; } = true;
}
