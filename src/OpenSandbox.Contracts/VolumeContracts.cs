namespace OpenSandbox.Contracts;

public sealed class CreateVolumeRequest
{
    public string VolumeId { get; set; } = string.Empty;
    public int? SizeGb { get; set; }
}

public sealed class ResizeVolumeRequest
{
    public int SizeGb { get; set; }
}

public sealed class VolumeInfoResponse
{
    public string VolumeId { get; set; } = string.Empty;
    public string HostPath { get; set; } = string.Empty;
    public int SizeGb { get; set; }
    public long UsedBytes { get; set; }
    public long Generation { get; set; }
    public int? XfsProjectId { get; set; }
    public bool QuotaApplied { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class VolumeS3TargetDto
{
    public string Endpoint { get; set; } = string.Empty;
    public string Bucket { get; set; } = string.Empty;
    public string Region { get; set; } = "us-east-1";
    public string AccessKeyId { get; set; } = string.Empty;
    public string SecretAccessKey { get; set; } = string.Empty;
    public string? SessionToken { get; set; }
    public bool UsePathStyle { get; set; } = true;
    public string? Prefix { get; set; }
}

public sealed class PushVolumeS3Request
{
    public VolumeS3TargetDto S3 { get; set; } = new();
    public long? ExpectedGeneration { get; set; }
    public long NextGeneration { get; set; }
    public string? EncryptionKeyBase64 { get; set; }
}

public sealed class PushVolumeS3Response
{
    public string VolumeId { get; set; } = string.Empty;
    public long Generation { get; set; }
    public string SnapshotKey { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public int FileCount { get; set; }
    public long ArchiveBytes { get; set; }
    public bool Encrypted { get; set; }
    public DateTimeOffset SyncedAt { get; set; }
}

public sealed class PullVolumeS3Request
{
    public VolumeS3TargetDto S3 { get; set; } = new();
    public long ExpectedGeneration { get; set; }
    public string? SnapshotKey { get; set; }
    public string? ExpectedSha256 { get; set; }
    public int? SizeGb { get; set; }
    public string? EncryptionKeyBase64 { get; set; }
}

public sealed class PullVolumeS3Response
{
    public string VolumeId { get; set; } = string.Empty;
    public long Generation { get; set; }
    public string SnapshotKey { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public int FileCount { get; set; }
    public long RestoredBytes { get; set; }
    public DateTimeOffset RestoredAt { get; set; }
}
