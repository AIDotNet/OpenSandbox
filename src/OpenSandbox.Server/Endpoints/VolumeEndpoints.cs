using OpenSandbox.Abstractions;
using OpenSandbox.Abstractions.Services;
using OpenSandbox.Contracts;

namespace OpenSandbox.Server.Endpoints;

public static class VolumeEndpoints
{
    public static RouteGroupBuilder MapVolumeEndpoints(this RouteGroupBuilder v1)
    {
        v1.MapPost("/volumes", async (CreateVolumeRequest request, IManagedVolumeManager volumeManager, CancellationToken cancellationToken) =>
        {
            var info = await volumeManager.EnsureVolumeAsync(request.VolumeId, request.SizeGb, cancellationToken);
            return Results.Ok(ToResponse(info));
        });

        v1.MapGet("/volumes/{volumeId}", async (string volumeId, IManagedVolumeManager volumeManager, CancellationToken cancellationToken) =>
        {
            var info = await volumeManager.InspectVolumeAsync(volumeId, cancellationToken)
                ?? throw new SandboxNotFoundException($"Volume '{volumeId}' not found.");
            return Results.Ok(ToResponse(info));
        });

        v1.MapPatch("/volumes/{volumeId}", async (string volumeId, ResizeVolumeRequest request, IManagedVolumeManager volumeManager, CancellationToken cancellationToken) =>
        {
            var info = await volumeManager.ResizeVolumeAsync(volumeId, request.SizeGb, cancellationToken);
            return Results.Ok(ToResponse(info));
        });

        v1.MapDelete("/volumes/{volumeId}", async (string volumeId, IManagedVolumeManager volumeManager, CancellationToken cancellationToken) =>
        {
            var deleted = await volumeManager.DeleteVolumeAsync(volumeId, cancellationToken);
            if (!deleted)
            {
                throw new SandboxNotFoundException($"Volume '{volumeId}' not found.");
            }

            return Results.NoContent();
        });

        v1.MapPost("/volumes/{volumeId}/push-s3", async (string volumeId, PushVolumeS3Request request, IManagedVolumeManager volumeManager, CancellationToken cancellationToken) =>
        {
            if (request.S3 == null)
            {
                throw new SandboxValidationException("s3 target configuration is required.");
            }

            var result = await volumeManager.PushToS3Async(
                volumeId,
                new VolumeS3PushRequest
                {
                    S3 = MapS3Target(request.S3),
                    ExpectedGeneration = request.ExpectedGeneration,
                    NextGeneration = request.NextGeneration,
                    EncryptionKeyBase64 = request.EncryptionKeyBase64
                },
                cancellationToken);

            return Results.Ok(new PushVolumeS3Response
            {
                VolumeId = result.VolumeId,
                Generation = result.Generation,
                SnapshotKey = result.SnapshotKey,
                Sha256 = result.Sha256,
                FileCount = result.FileCount,
                ArchiveBytes = result.ArchiveBytes,
                Encrypted = result.Encrypted,
                SyncedAt = result.SyncedAt
            });
        });

        v1.MapPost("/volumes/{volumeId}/pull-s3", async (string volumeId, PullVolumeS3Request request, IManagedVolumeManager volumeManager, CancellationToken cancellationToken) =>
        {
            if (request.S3 == null)
            {
                throw new SandboxValidationException("s3 target configuration is required.");
            }

            var result = await volumeManager.PullFromS3Async(
                volumeId,
                new VolumeS3PullRequest
                {
                    S3 = MapS3Target(request.S3),
                    ExpectedGeneration = request.ExpectedGeneration,
                    SnapshotKey = request.SnapshotKey,
                    ExpectedSha256 = request.ExpectedSha256,
                    SizeGb = request.SizeGb,
                    EncryptionKeyBase64 = request.EncryptionKeyBase64
                },
                cancellationToken);

            return Results.Ok(new PullVolumeS3Response
            {
                VolumeId = result.VolumeId,
                Generation = result.Generation,
                SnapshotKey = result.SnapshotKey,
                Sha256 = result.Sha256,
                FileCount = result.FileCount,
                RestoredBytes = result.RestoredBytes,
                RestoredAt = result.RestoredAt
            });
        });

        return v1;
    }

    private static VolumeS3Target MapS3Target(VolumeS3TargetDto dto) => new()
    {
        Endpoint = dto.Endpoint,
        Bucket = dto.Bucket,
        Region = dto.Region,
        AccessKeyId = dto.AccessKeyId,
        SecretAccessKey = dto.SecretAccessKey,
        SessionToken = dto.SessionToken,
        UsePathStyle = dto.UsePathStyle,
        Prefix = dto.Prefix
    };

    private static VolumeInfoResponse ToResponse(ManagedVolumeInfo info) => new()
    {
        VolumeId = info.VolumeId,
        HostPath = info.HostPath,
        SizeGb = info.SizeGb,
        UsedBytes = info.UsedBytes,
        Generation = info.Generation,
        XfsProjectId = info.XfsProjectId,
        QuotaApplied = info.QuotaApplied,
        CreatedAt = info.CreatedAt,
        UpdatedAt = info.UpdatedAt
    };
}
