namespace OpenSandbox.Abstractions.Services;

public sealed record ManagedVolumeInfo(
    string VolumeId,
    string HostPath,
    int SizeGb,
    long UsedBytes,
    long Generation,
    int? XfsProjectId,
    bool QuotaApplied,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed class VolumeS3Target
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

public sealed class VolumeS3PushRequest
{
    public VolumeS3Target S3 { get; set; } = new();
    public long? ExpectedGeneration { get; set; }
    public long NextGeneration { get; set; }
    public string? EncryptionKeyBase64 { get; set; }
}

public sealed record VolumeS3PushResult(
    string VolumeId,
    long Generation,
    string SnapshotKey,
    string Sha256,
    int FileCount,
    long ArchiveBytes,
    bool Encrypted,
    DateTimeOffset SyncedAt);

public sealed class VolumeS3PullRequest
{
    public VolumeS3Target S3 { get; set; } = new();
    public long ExpectedGeneration { get; set; }
    public string? SnapshotKey { get; set; }
    public string? ExpectedSha256 { get; set; }
    public int? SizeGb { get; set; }
    public string? EncryptionKeyBase64 { get; set; }
}

public sealed record VolumeS3PullResult(
    string VolumeId,
    long Generation,
    string SnapshotKey,
    string Sha256,
    int FileCount,
    long RestoredBytes,
    DateTimeOffset RestoredAt);

public interface IManagedVolumeManager
{
    Task<ManagedVolumeInfo> EnsureVolumeAsync(string volumeId, int? sizeGb, CancellationToken cancellationToken);
    Task<ManagedVolumeInfo?> InspectVolumeAsync(string volumeId, CancellationToken cancellationToken);
    Task<ManagedVolumeInfo> ResizeVolumeAsync(string volumeId, int sizeGb, CancellationToken cancellationToken);
    Task<bool> DeleteVolumeAsync(string volumeId, CancellationToken cancellationToken);
    string ResolveVolumeHostPath(string volumeId);
    Task<VolumeS3PushResult> PushToS3Async(string volumeId, VolumeS3PushRequest request, CancellationToken cancellationToken);
    Task<VolumeS3PullResult> PullFromS3Async(string volumeId, VolumeS3PullRequest request, CancellationToken cancellationToken);
}
