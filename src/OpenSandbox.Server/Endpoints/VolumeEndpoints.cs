using Microsoft.AspNetCore.Http.Features;
using OpenSandbox.Abstractions;
using OpenSandbox.Abstractions.Services;
using OpenSandbox.Contracts;

namespace OpenSandbox.Server.Endpoints;

public static class VolumeEndpoints
{
    private const long MaxSingleVolumeFileBytes = 256L * 1024 * 1024;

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

        v1.MapGet("/volumes/{volumeId}/files", async (string volumeId, string? path, IManagedVolumeManager volumeManager, CancellationToken cancellationToken) =>
        {
            var listed = await volumeManager.ListFilesAsync(volumeId, path, cancellationToken);
            return Results.Ok(new VolumeFileListResponse
            {
                Path = listed.Path,
                UsedBytes = listed.UsedBytes,
                Entries = listed.Entries.Select(static e => new VolumeFileEntryDto
                {
                    Name = e.Name,
                    Path = e.Path,
                    IsDirectory = e.IsDirectory,
                    SizeBytes = e.SizeBytes,
                    ModifiedAt = e.ModifiedAt,
                    IsSymlink = e.IsSymlink
                }).ToList()
            });
        });

        v1.MapGet("/volumes/{volumeId}/files/content", async (string volumeId, string path, HttpContext httpContext, IManagedVolumeManager volumeManager, CancellationToken cancellationToken) =>
        {
            var download = await volumeManager.OpenReadFileAsync(volumeId, path, cancellationToken);
            httpContext.Response.Headers["X-File-Size"] = download.SizeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.File(
                download.Content,
                contentType: "application/octet-stream",
                fileDownloadName: download.FileName,
                lastModified: download.ModifiedAt,
                enableRangeProcessing: false);
        });

        v1.MapPut("/volumes/{volumeId}/files/content", async (string volumeId, string path, long? maxVolumeBytes, HttpContext httpContext, IManagedVolumeManager volumeManager, CancellationToken cancellationToken) =>
        {
            if (httpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
            {
                bodyLimit.MaxRequestBodySize = MaxSingleVolumeFileBytes + (1024 * 1024);
            }

            var written = await volumeManager.WriteFileAsync(
                volumeId,
                path,
                httpContext.Request.Body,
                maxVolumeBytes,
                MaxSingleVolumeFileBytes,
                cancellationToken);
            return Results.Ok(new VolumeFileWriteResponse
            {
                Path = written.Path,
                SizeBytes = written.SizeBytes,
                UsedBytes = written.UsedBytes
            });
        });

        v1.MapPost("/volumes/{volumeId}/files/mkdir", async (string volumeId, VolumeCreateDirectoryRequest request, IManagedVolumeManager volumeManager, CancellationToken cancellationToken) =>
        {
            await volumeManager.CreateDirectoryAsync(volumeId, request.Path, cancellationToken);
            return Results.NoContent();
        });

        v1.MapPost("/volumes/{volumeId}/files/rename", async (string volumeId, VolumeRenameRequest request, IManagedVolumeManager volumeManager, CancellationToken cancellationToken) =>
        {
            await volumeManager.RenameEntryAsync(volumeId, request.FromPath, request.ToPath, request.Overwrite, cancellationToken);
            return Results.NoContent();
        });

        v1.MapDelete("/volumes/{volumeId}/files", async (string volumeId, string path, IManagedVolumeManager volumeManager, CancellationToken cancellationToken) =>
        {
            var deleted = await volumeManager.DeleteEntryAsync(volumeId, path, cancellationToken);
            return Results.Ok(new VolumeFileDeleteResponse
            {
                Path = deleted.Path,
                FreedBytes = deleted.FreedBytes,
                UsedBytes = deleted.UsedBytes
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
