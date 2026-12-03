using System.Text.Json;
using OpenSandbox.Abstractions;
using OpenSandbox.Contracts;
using OpenSandbox.ControlPlane.Contracts;
using OpenSandbox.ControlPlane.Domain;
using OpenSandbox.ControlPlane.Middleware;
using OpenSandbox.ControlPlane.Services;

namespace OpenSandbox.ControlPlane.Endpoints;

public static class InstanceEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static RouteGroupBuilder MapInstanceEndpoints(this RouteGroupBuilder v1)
    {
        v1.MapGet("/instances", async (HttpContext ctx, InstanceOrchestrationService orchestration, PreviewRoutingService preview, Guid? tenantId, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var list = await orchestration.ListInstancesAsync(caller, tenantId, ct);
            return Results.Ok(list.Select(i => ToInstanceView(i, ctx, preview)));
        });

        v1.MapPost("/instances", async (HttpContext ctx, CreateInstanceRequest req, InstanceOrchestrationService orchestration, PreviewRoutingService preview, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var instance = await orchestration.CreateInstanceAsync(caller, req, ct);
            return Results.Ok(ToInstanceView(instance, ctx, preview));
        });

        v1.MapGet("/instances/{id:guid}", async (Guid id, HttpContext ctx, InstanceOrchestrationService orchestration, PreviewRoutingService preview, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var instance = await orchestration.GetAuthorizedInstanceAsync(caller, id, ct);
            return Results.Ok(ToInstanceView(instance, ctx, preview));
        });

        v1.MapDelete("/instances/{id:guid}", async (Guid id, bool? deleteVolume, HttpContext ctx, InstanceOrchestrationService orchestration, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            await orchestration.DeleteInstanceAsync(caller, id, deleteVolume == true, ct);
            return Results.NoContent();
        });

        v1.MapPost("/instances/{id:guid}/pause", async (Guid id, HttpContext ctx, InstanceOrchestrationService orchestration, PreviewRoutingService preview, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var instance = await orchestration.RunLifecycleActionAsync(caller, id, "pause", ct);
            return Results.Ok(ToInstanceView(instance, ctx, preview));
        });

        v1.MapPost("/instances/{id:guid}/resume", async (Guid id, HttpContext ctx, InstanceOrchestrationService orchestration, PreviewRoutingService preview, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var instance = await orchestration.RunLifecycleActionAsync(caller, id, "resume", ct);
            return Results.Ok(ToInstanceView(instance, ctx, preview));
        });

        v1.MapPost("/instances/{id:guid}/stop", async (Guid id, HttpContext ctx, InstanceOrchestrationService orchestration, PreviewRoutingService preview, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var instance = await orchestration.RunLifecycleActionAsync(caller, id, "stop", ct);
            return Results.Ok(ToInstanceView(instance, ctx, preview));
        });

        v1.MapPost("/instances/{id:guid}/start", async (Guid id, HttpContext ctx, InstanceOrchestrationService orchestration, PreviewRoutingService preview, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            StartInstanceRequest? startRequest = null;
            if (ctx.Request.ContentLength is > 0 || string.Equals(ctx.Request.Headers.TransferEncoding.ToString(), "chunked", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    startRequest = await JsonSerializer.DeserializeAsync<StartInstanceRequest>(ctx.Request.Body, JsonOptions, ct);
                }
                catch (JsonException)
                {
                    startRequest = null;
                }
            }

            var instance = await orchestration.RunLifecycleActionAsync(caller, id, "start", startRequest, ct);
            return Results.Ok(ToInstanceView(instance, ctx, preview));
        });

        v1.MapPost("/instances/{id:guid}/reset", async (Guid id, HttpContext ctx, InstanceOrchestrationService orchestration, PreviewRoutingService preview, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            ResetInstanceRequest? resetRequest = null;
            if (ctx.Request.ContentLength is > 0 || string.Equals(ctx.Request.Headers.TransferEncoding.ToString(), "chunked", StringComparison.OrdinalIgnoreCase))
            {
                resetRequest = await JsonSerializer.DeserializeAsync<ResetInstanceRequest>(ctx.Request.Body, JsonOptions, ct);
            }

            // A reset must not be torn in half by a caller that gives up waiting: run it to completion.
            var instance = await orchestration.ResetInstanceAsync(caller, id, resetRequest, CancellationToken.None);
            return Results.Ok(ToInstanceView(instance, ctx, preview));
        });

        v1.MapPost("/instances/{id:guid}/volume/restore", async (Guid id, HttpContext ctx, RestoreVolumeRequest req, InstanceOrchestrationService orchestration, PreviewRoutingService preview, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var instance = await orchestration.RestoreVolumeFromS3Async(caller, id, req.Generation, CancellationToken.None);
            return Results.Ok(ToInstanceView(instance, ctx, preview));
        });

        v1.MapPatch("/instances/{id:guid}/resources", async (Guid id, HttpContext ctx, UpdateInstanceResourcesRequest req, InstanceOrchestrationService orchestration, PreviewRoutingService preview, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            // A cross-node migration pushes/pulls volumes via S3 and must not be torn in half if the caller stops waiting.
            var effectiveCt = req.AllowMigrate ? CancellationToken.None : ct;
            var instance = await orchestration.UpdateInstanceResourcesAsync(caller, id, req, effectiveCt);
            return Results.Ok(ToInstanceView(instance, ctx, preview));
        });

        v1.MapPost("/instances/{id:guid}/throttle", async (Guid id, HttpContext ctx, ThrottleInstanceRequest req, InstanceOrchestrationService orchestration, PreviewRoutingService preview, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var instance = await orchestration.ThrottleInstanceAsync(caller, id, req, ct);
            return Results.Ok(ToInstanceView(instance, ctx, preview));
        });

        v1.MapPost("/instances/{id:guid}/egress-proxy", async (Guid id, HttpContext ctx, SetEgressProxyRequest req, InstanceOrchestrationService orchestration, PreviewRoutingService preview, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var instance = await orchestration.SetEgressProxyAsync(caller, id, req.ProxyUrl, ct);
            return Results.Ok(ToInstanceView(instance, ctx, preview));
        });

        v1.MapPost("/instances/{id:guid}/restart", async (Guid id, HttpContext ctx, InstanceOrchestrationService orchestration, PreviewRoutingService preview, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var instance = await orchestration.RunLifecycleActionAsync(caller, id, "restart", ct);
            return Results.Ok(ToInstanceView(instance, ctx, preview));
        });

        v1.MapPost("/instances/{id:guid}/snapshot", async (Guid id, HttpContext ctx, CreateInstanceSnapshotRequest req, InstanceOrchestrationService orchestration, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            return Results.Ok(await orchestration.CreateSnapshotAsync(caller, id, req, ct));
        });

        v1.MapPost("/instances/{id:guid}/exec", async (Guid id, HttpContext ctx, ExecuteCommandRequest req, InstanceOrchestrationService orchestration, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            return Results.Ok(await orchestration.ExecuteCommandAsync(caller, id, req, ct));
        });

        v1.MapPost("/instances/{id:guid}/exec/stream", async (
            Guid id,
            HttpContext ctx,
            ExecuteCommandRequest req,
            InstanceOrchestrationService orchestration,
            ISandboxNodeGateway gateway,
            CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var (node, token, sandboxId) = await orchestration.PrepareCommandStreamAsync(caller, id, ct);

            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";

            await foreach (var evt in gateway.ExecuteCommandStreamAsync(node.BaseUrl, token, sandboxId, req, ct))
            {
                var json = JsonSerializer.Serialize(evt, JsonOptions);
                await ctx.Response.WriteAsync($"event: {evt.Type}\ndata: {json}\n\n", ct);
                await ctx.Response.Body.FlushAsync(ct);
            }
        });

        v1.MapGet("/instances/{id:guid}/files", async (Guid id, string? path, HttpContext ctx, InstanceOrchestrationService orchestration, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            return Results.Ok(await orchestration.ListFilesAsync(caller, id, path ?? "/", ct));
        });

        v1.MapGet("/instances/{id:guid}/files/content", async (Guid id, string path, HttpContext ctx, InstanceOrchestrationService orchestration, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            return Results.Ok(await orchestration.ReadFileAsync(caller, id, path, ct));
        });

        v1.MapPost("/instances/{id:guid}/files/content", async (Guid id, HttpContext ctx, WriteFileRequest req, InstanceOrchestrationService orchestration, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            await orchestration.WriteFileAsync(caller, id, req, ct);
            return Results.Ok(new { success = true });
        });

        v1.MapPost("/instances/{id:guid}/files/search", async (Guid id, HttpContext ctx, SearchFilesRequest req, InstanceOrchestrationService orchestration, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            return Results.Ok(await orchestration.SearchFilesAsync(caller, id, req, ct));
        });

        v1.MapGet("/instances/{id:guid}/logs", async (Guid id, HttpContext ctx, InstanceOrchestrationService orchestration, int? tail, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            return Results.Ok(await orchestration.GetLogsAsync(caller, id, tail ?? 200, ct));
        });

        v1.MapGet("/instances/{id:guid}/stats", async (Guid id, HttpContext ctx, InstanceOrchestrationService orchestration, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            return Results.Ok(await orchestration.GetStatsAsync(caller, id, ct));
        });

        v1.MapGet("/instances/{id:guid}/previews/{port:int}", async (Guid id, int port, HttpContext ctx, InstanceOrchestrationService orchestration, PreviewRoutingService preview, CancellationToken ct) =>
        {
            if (port is < 1 or > 65535)
            {
                throw new SandboxValidationException("port must be between 1 and 65535.");
            }

            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var instance = await orchestration.GetAuthorizedInstanceAsync(caller, id, ct);
            var access = preview.CreatePreviewAccess(ctx, instance.Slug, port);
            return Results.Ok(new
            {
                instance.Id,
                instance.Slug,
                Port = port,
                access.Url,
                access.HostOrPath,
                access.ExpiresAt
            });
        });

        v1.Map("/instances/{id:guid}/terminal/ws", (Guid id, HttpContext ctx, InstanceOrchestrationService orchestration, ISandboxNodeGateway gateway, CancellationToken ct)
            => BridgeInstanceWebSocketAsync(id, "terminal", ctx, orchestration, gateway, ct));

        v1.Map("/instances/{id:guid}/logs/ws", (Guid id, HttpContext ctx, InstanceOrchestrationService orchestration, ISandboxNodeGateway gateway, CancellationToken ct)
            => BridgeInstanceWebSocketAsync(id, "logs", ctx, orchestration, gateway, ct));

        return v1;
    }

    private static async Task<IResult> BridgeInstanceWebSocketAsync(
        Guid id,
        string streamType,
        HttpContext ctx,
        InstanceOrchestrationService orchestration,
        ISandboxNodeGateway gateway,
        CancellationToken ct)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            throw new SandboxValidationException("WebSocket upgrade request is required.");
        }

        var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
        if (streamType == "terminal" && caller.Role == PlatformRole.Viewer)
        {
            throw new SandboxForbiddenException("Viewer role cannot attach to interactive terminals.");
        }

        var instance = await orchestration.GetAuthorizedInstanceAsync(caller, id, ct);
        var (node, token) = orchestration.ResolveNodeConnection(instance);

        var baseUri = new Uri($"{node.BaseUrl.TrimEnd('/')}/v1/sandboxes/{Uri.EscapeDataString(instance.SandboxId)}/{streamType}/ws");
        var wsUri = new UriBuilder(baseUri)
        {
            Scheme = string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ? "wss" : "ws"
        }.Uri;

        using var upstream = await gateway.ConnectWebSocketAsync(wsUri, token, ct);
        using var clientSocket = await ctx.WebSockets.AcceptWebSocketAsync();
        await gateway.BridgeWebSocketAsync(upstream, clientSocket, ct);
        return Results.Empty;
    }

    private static object ToInstanceView(SandboxInstance i, HttpContext ctx, PreviewRoutingService preview)
    {
        var ports = string.IsNullOrWhiteSpace(i.PortsJson)
            ? []
            : JsonSerializer.Deserialize<List<TemplatePortSpec>>(i.PortsJson, JsonOptions) ?? [];

        var previews = ports
            .Where(static p => p.Port is > 0 and <= 65535)
            .Select(p =>
            {
                var access = preview.CreatePreviewAccess(ctx, i.Slug, p.Port);
                return new
                {
                    p.Name,
                    p.Port,
                    p.Protocol,
                    p.PublicPreview,
                    access.Url,
                    access.ExpiresAt
                };
            })
            .ToList();

        return new
        {
            i.Id,
            i.Slug,
            i.Name,
            i.TenantId,
            TenantSlug = i.Tenant?.Slug,
            i.NodeId,
            NodeName = i.Node?.Name,
            NodeRegion = i.Node?.Region,
            i.TemplateId,
            i.TemplateVersionId,
            i.SandboxId,
            i.ContainerId,
            i.Image,
            i.Pool,
            i.Runtime,
            Cpu = ResourceQuantityParser.FormatCpuMillis(i.CpuMillis),
            Memory = ResourceQuantityParser.FormatMemoryMiB(i.MemoryMiB),
            i.PidsLimit,
            i.StorageSize,
            i.ThrottledMbps,
            i.NetworkPolicyAction,
            i.State,
            i.StatusReason,
            i.StatusMessage,
            i.NeverExpires,
            i.ExpiresAt,
            i.CreatedBy,
            i.CreatedAt,
            i.UpdatedAt,
            Volume = i.Volume == null ? null : new
            {
                i.Volume.Id,
                i.Volume.VolumeName,
                i.Volume.ExternalRef,
                i.Volume.Pool,
                MountPath = i.VolumeMountPath ?? i.Volume.MountPath,
                ReadOnly = i.VolumeReadOnly,
                i.Volume.SizeGb,
                i.Volume.UsedBytes,
                i.Volume.CurrentNodeId,
                i.Volume.Generation,
                i.Volume.SyncedGeneration,
                i.Volume.LeaseNodeId,
                i.Volume.State,
                i.Volume.LastSyncedAt,
                i.Volume.EvictedAt
            },
            Previews = previews
        };
    }
}
