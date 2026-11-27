namespace OpenSandbox.Contracts;

public sealed class ListFilesResponse
{
    public string Path { get; set; } = "/";
    public List<FileEntryResponse> Entries { get; set; } = new();
}

public sealed class FileEntryResponse
{
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public long? SizeBytes { get; set; }
    public DateTimeOffset? LastModifiedAt { get; set; }
}

public sealed class ReadFileResponse
{
    public string Path { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string ContentBase64 { get; set; } = string.Empty;
}

public sealed class WriteFileRequest
{
    public string Path { get; set; } = string.Empty;
    public string ContentBase64 { get; set; } = string.Empty;
}

public sealed class CreateDirectoryRequest
{
    public string Path { get; set; } = string.Empty;
}

public sealed class MovePathRequest
{
    public string SourcePath { get; set; } = string.Empty;
    public string DestinationPath { get; set; } = string.Empty;
}

public sealed class CopyPathRequest
{
    public string SourcePath { get; set; } = string.Empty;
    public string DestinationPath { get; set; } = string.Empty;
}

public sealed class SearchFilesRequest
{
    public string RootPath { get; set; } = "/";
    public string? NamePattern { get; set; }
    public string? ContentPattern { get; set; }
    public int MaxResults { get; set; } = 100;
}

public sealed class FileSearchMatchResponse
{
    public string Path { get; set; } = string.Empty;
    public int? LineNumber { get; set; }
    public string? LineText { get; set; }
}

public sealed class SearchFilesResponse
{
    public string RootPath { get; set; } = "/";
    public List<FileSearchMatchResponse> Matches { get; set; } = new();
}
