using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using OpenSandbox.Contracts;
using OpenSandbox.ControlPlane.Contracts;
using OpenSandbox.ControlPlane.Domain;
using OpenSandbox.ControlPlane.Middleware;
using OpenSandbox.ControlPlane.Services;

namespace OpenSandbox.ControlPlane.Endpoints;

public static class VolumeEndpoints
{
    private const long MaxSingleVolumeFileBytes = 256L * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static RouteGroupBuilder MapVolumeEndpoints(this RouteGroupBuilder v1)
    {
        v1.MapGet("/volumes", async (HttpContext ctx, InstanceOrchestrationService orchestration, Guid? tenantId, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var list = await orchestration.ListVolumesAsync(caller, tenantId, ct);
            return Results.Ok(list.Select(ToVolumeView));
        });

        v1.MapPost("/volumes", async (HttpContext ctx, CreateControlPlaneVolumeRequest req, InstanceOrchestrationService orchestration, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var volume = await orchestration.EnsureVolumeAsync(caller, req, ct);
            return Results.Ok(ToVolumeView(volume));
        });

        v1.MapGet("/volumes/{id:guid}", async (Guid id, HttpContext ctx, InstanceOrchestrationService orchestration, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var volume = await orchestration.GetAuthorizedVolumeAsync(caller, id, ct);
            return Results.Ok(ToVolumeView(volume));
        });

        v1.MapPatch("/volumes/{id:guid}", async (Guid id, HttpContext ctx, ResizeControlPlaneVolumeRequest req, InstanceOrchestrationService orchestration, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var volume = await orchestration.ResizeVolumeAsync(caller, id, req, ct);
            return Results.Ok(ToVolumeView(volume));
        });

        v1.MapPost("/volumes/{id:guid}/archive", async (Guid id, HttpContext ctx, InstanceOrchestrationService orchestration, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            ArchiveControlPlaneVolumeRequest? req = null;
            if (ctx.Request.ContentLength is > 0 || string.Equals(ctx.Request.Headers.TransferEncoding.ToString(), "chunked", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    req = await JsonSerializer.DeserializeAsync<ArchiveControlPlaneVolumeRequest>(ctx.Request.Body, JsonOptions, ct);
                }
                catch (JsonException)
                {
                    req = null;
                }
            }

            var volume = await orchestration.ArchiveVolumeAsync(caller, id, req, ct);
            return Results.Ok(ToVolumeView(volume));
        });

        v1.MapDelete("/volumes/{id:guid}", async (Guid id, HttpContext ctx, InstanceOrchestrationService orchestration, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            await orchestration.DeleteVolumeAsync(caller, id, ct);
            return Results.NoContent();
        });

        v1.MapGet("/volumes/{id:guid}/files", async (Guid id, string? path, HttpContext ctx, InstanceOrchestrationService orchestration, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var listed = await orchestration.ListVolumeFilesAsync(caller, id, path, ct);
            return Results.Ok(listed);
        });

        v1.MapGet("/volumes/{id:guid}/files/content", async (Guid id, string path, HttpContext ctx, InstanceOrchestrationService orchestration, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var download = await orchestration.OpenReadVolumeFileAsync(caller, id, path, ct);
            if (download.SizeBytes.HasValue)
            {
                ctx.Response.Headers["X-File-Size"] = download.SizeBytes.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                ctx.Response.ContentLength = download.SizeBytes.Value;
            }

            return Results.File(
                download.Content,
                contentType: "application/octet-stream",
                fileDownloadName: download.FileName,
                lastModified: download.LastModified,
                enableRangeProcessing: false);
        });

        v1.MapPut("/volumes/{id:guid}/files/content", async (Guid id, string path, long? maxVolumeBytes, HttpContext ctx, InstanceOrchestrationService orchestration, CancellationToken ct) =>
        {
            if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
            {
                bodyLimit.MaxRequestBodySize = MaxSingleVolumeFileBytes + (1024 * 1024);
            }

            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var written = await orchestration.WriteVolumeFileAsync(caller, id, path, ctx.Request.Body, maxVolumeBytes, ct);
            return Results.Ok(written);
        });

        v1.MapPost("/volumes/{id:guid}/files/mkdir", async (Guid id, VolumeCreateDirectoryRequest req, HttpContext ctx, InstanceOrchestrationService orchestration, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            await orchestration.CreateVolumeDirectoryAsync(caller, id, req, ct);
            return Results.NoContent();
        });

        v1.MapPost("/volumes/{id:guid}/files/rename", async (Guid id, VolumeRenameRequest req, HttpContext ctx, InstanceOrchestrationService orchestration, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            await orchestration.RenameVolumeEntryAsync(caller, id, req, ct);
            return Results.NoContent();
        });

        v1.MapDelete("/volumes/{id:guid}/files", async (Guid id, string path, HttpContext ctx, InstanceOrchestrationService orchestration, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var deleted = await orchestration.DeleteVolumeEntryAsync(caller, id, path, ct);
            return Results.Ok(deleted);
        });

        return v1;
    }

    private static object ToVolumeView(SandboxVolume v) => new
    {
        v.Id,
        v.TenantId,
        v.VolumeName,
        v.ExternalRef,
        v.Pool,
        v.MountPath,
        v.SizeGb,
        v.UsedBytes,
        v.CurrentNodeId,
        CurrentNodeName = v.CurrentNode?.Name,
        v.Generation,
        v.SyncedGeneration,
        v.LeaseNodeId,
        v.State,
        v.LastSyncedAt,
        v.EvictedAt,
        v.CreatedAt,
        v.UpdatedAt
    };
}
