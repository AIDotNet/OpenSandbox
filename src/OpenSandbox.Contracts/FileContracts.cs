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
