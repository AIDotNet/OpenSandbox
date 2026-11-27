namespace OpenSandbox.Abstractions.Contracts;

public sealed class SandboxFileEntry
{
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public long? SizeBytes { get; set; }
    public DateTimeOffset? LastModifiedAt { get; set; }
}

public sealed class SandboxFileReadResult
{
    public string Path { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public byte[] Content { get; set; } = [];
}

public sealed class SandboxFileSearchRequest
{
    public string RootPath { get; set; } = "/";
    public string? NamePattern { get; set; }
    public string? ContentPattern { get; set; }
    public int MaxResults { get; set; } = 100;
}

public sealed class SandboxFileSearchMatch
{
    public string Path { get; set; } = string.Empty;
    public int? LineNumber { get; set; }
    public string? LineText { get; set; }
}
