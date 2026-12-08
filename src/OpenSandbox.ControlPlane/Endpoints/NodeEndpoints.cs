using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenSandbox.Abstractions;
using OpenSandbox.ControlPlane.Contracts;
using OpenSandbox.ControlPlane.Data;
using OpenSandbox.ControlPlane.Domain;
using OpenSandbox.ControlPlane.Middleware;
using OpenSandbox.ControlPlane.Services;

namespace OpenSandbox.ControlPlane.Endpoints;

public static class NodeEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static RouteGroupBuilder MapNodeEndpoints(this RouteGroupBuilder v1)
    {
        v1.MapGet("/nodes", async (HttpContext ctx, ControlPlaneDbContext db, CancellationToken ct) =>
        {
            EnsurePlatformAdmin(ctx);
            var telemetryRegistry = ctx.RequestServices.GetService<NodeTelemetryRegistry>();
            var nodes = await db.Nodes.OrderBy(static x => x.Name).ToListAsync(ct);

            var liveParam = ctx.Request.Query["live"].ToString();
            var wantLive = string.Equals(liveParam, "1", StringComparison.Ordinal)
                || string.Equals(liveParam, "true", StringComparison.OrdinalIgnoreCase);

            if (wantLive && telemetryRegistry != null && nodes.Count > 0)
            {
                var gateway = ctx.RequestServices.GetService<ISandboxNodeGateway>();
                var secrets = ctx.RequestServices.GetService<SecretProtectionService>();
                if (gateway != null && secrets != null)
                {
                    var now = DateTimeOffset.UtcNow;
                    var minRefreshAge = TimeSpan.FromSeconds(2);
                    var staleNodes = nodes
                        .Where(n =>
                        {
                            var existing = telemetryRegistry.GetFresh(n.Id, now);
                            return existing == null || now - existing.ObservedAt >= minRefreshAge;
                        })
                        .ToList();

                    if (staleNodes.Count > 0)
                    {
                        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        probeCts.CancelAfter(TimeSpan.FromSeconds(3));
                        var probeTasks = staleNodes.Select(async node =>
                        {
                            try
                            {
                                var token = string.IsNullOrWhiteSpace(node.ApiTokenCipherText)
                                    ? string.Empty
                                    : secrets.UnprotectNodeToken(node.ApiTokenCipherText);
                                var (ok, telemetry) = await gateway.ProbeNodeAsync(node.BaseUrl, token, probeCts.Token);
                                if (ok && telemetry != null)
                                {
                                    telemetryRegistry.Update(node.Id, telemetry, DateTimeOffset.UtcNow);
                                }
                            }
                            catch
                            {
                                // Keep last known snapshot on transient live-probe timeout/failure.
                            }
                        });
                        await Task.WhenAll(probeTasks);
                    }
                }
            }

            return Results.Ok(nodes.Select(n => ToNodeView(n, telemetryRegistry?.GetFresh(n.Id))));
        });

        v1.MapPost("/nodes", async (
            HttpContext ctx,
            RegisterNodeRequest req,
            ControlPlaneDbContext db,
            SecretProtectionService secrets,
            AuditLogService audit,
            CancellationToken ct) =>
        {
            var caller = EnsurePlatformAdmin(ctx);
            if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.BaseUrl))
            {
                throw new SandboxValidationException("name and baseUrl are required.");
            }

            var name = req.Name.Trim();
            if (await db.Nodes.AnyAsync(x => x.Name == name, ct))
            {
                throw new SandboxConflictException($"Node '{name}' already exists.");
            }

            var node = new SandboxNode
            {
                Name = name,
                BaseUrl = req.BaseUrl.Trim().TrimEnd('/'),
                ApiTokenCipherText = string.IsNullOrWhiteSpace(req.ApiToken) ? string.Empty : secrets.ProtectNodeToken(req.ApiToken.Trim()),
                Region = string.IsNullOrWhiteSpace(req.Region) ? "default" : req.Region.Trim(),
                Zone = string.IsNullOrWhiteSpace(req.Zone) ? "default" : req.Zone.Trim(),
                LabelsJson = JsonSerializer.Serialize(req.Labels ?? new Dictionary<string, string>(), JsonOptions),
                CapacityCpuMillis = ResourceQuantityParser.ParseCpuMillis(req.CapacityCpu, 16000),
                CapacityMemoryMiB = ResourceQuantityParser.ParseMemoryMiB(req.CapacityMemory, 32768),
                MaxSandboxes = req.MaxSandboxes is > 0 ? req.MaxSandboxes.Value : 50,
                Status = NodeStatus.Active,
                HealthStatus = NodeHealthStatus.Unknown
            };

            db.Nodes.Add(node);
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync(null, caller.ActorName, caller.Role.ToString(), "node.register", "SandboxNode", node.Id.ToString(), true, $"name={node.Name}, region={node.Region}", ct);

            return Results.Ok(ToNodeView(node));
        });

        v1.MapPut("/nodes/{id:guid}", async (
            Guid id,
            HttpContext ctx,
            UpdateNodeRequest req,
            ControlPlaneDbContext db,
            SecretProtectionService secrets,
            AuditLogService audit,
            CancellationToken ct) =>
        {
            var caller = EnsurePlatformAdmin(ctx);
            var node = await db.Nodes.FirstOrDefaultAsync(x => x.Id == id, ct)
                ?? throw new SandboxNotFoundException("Sandbox node not found.");

            if (!string.IsNullOrWhiteSpace(req.BaseUrl))
            {
                node.BaseUrl = req.BaseUrl.Trim().TrimEnd('/');
            }

            if (req.ApiToken != null)
            {
                node.ApiTokenCipherText = string.IsNullOrWhiteSpace(req.ApiToken)
                    ? string.Empty
                    : secrets.ProtectNodeToken(req.ApiToken.Trim());
            }

            if (!string.IsNullOrWhiteSpace(req.Region))
            {
                node.Region = req.Region.Trim();
            }

            if (!string.IsNullOrWhiteSpace(req.Zone))
            {
                node.Zone = req.Zone.Trim();
            }

            if (req.Labels != null)
            {
                node.LabelsJson = JsonSerializer.Serialize(req.Labels, JsonOptions);
            }

            if (!string.IsNullOrWhiteSpace(req.CapacityCpu))
            {
                node.CapacityCpuMillis = ResourceQuantityParser.ParseCpuMillis(req.CapacityCpu, node.CapacityCpuMillis);
            }

            if (!string.IsNullOrWhiteSpace(req.CapacityMemory))
            {
                node.CapacityMemoryMiB = ResourceQuantityParser.ParseMemoryMiB(req.CapacityMemory, node.CapacityMemoryMiB);
            }

            if (req.MaxSandboxes is > 0)
            {
                node.MaxSandboxes = req.MaxSandboxes.Value;
            }

            if (!string.IsNullOrWhiteSpace(req.Status))
            {
                if (!Enum.TryParse<NodeStatus>(req.Status, ignoreCase: true, out var parsedStatus))
                {
                    throw new SandboxValidationException($"Invalid node status '{req.Status}'. Supported: Active, Cordoned, Draining.");
                }

                node.Status = parsedStatus;
            }

            await db.SaveChangesAsync(ct);
            await audit.WriteAsync(null, caller.ActorName, caller.Role.ToString(), "node.update", "SandboxNode", node.Id.ToString(), true, $"status={node.Status}", ct);
            return Results.Ok(ToNodeView(node));
        });

        v1.MapPost("/nodes/{id:guid}/health", async (
            Guid id,
            HttpContext ctx,
            ControlPlaneDbContext db,
            ISandboxNodeGateway gateway,
            SecretProtectionService secrets,
            CancellationToken ct) =>
        {
            EnsurePlatformAdmin(ctx);
            var telemetryRegistry = ctx.RequestServices.GetService<NodeTelemetryRegistry>();
            var node = await db.Nodes.FirstOrDefaultAsync(x => x.Id == id, ct)
                ?? throw new SandboxNotFoundException("Sandbox node not found.");

            var now = DateTimeOffset.UtcNow;
            NodeTelemetrySnapshot? snapshot = null;
            try
            {
                var token = string.IsNullOrWhiteSpace(node.ApiTokenCipherText) ? string.Empty : secrets.UnprotectNodeToken(node.ApiTokenCipherText);
                var (ok, telemetry) = await gateway.ProbeNodeAsync(node.BaseUrl, token, ct);
                node.HealthStatus = ok ? NodeHealthStatus.Healthy : NodeHealthStatus.Unhealthy;
                if (ok && telemetry != null)
                {
                    snapshot = telemetryRegistry?.Update(node.Id, telemetry, now) ?? new NodeTelemetrySnapshot(
                        telemetry.TotalMemoryMiB,
                        telemetry.AvailableMemoryMiB,
                        telemetry.TotalSwapMiB,
                        telemetry.AvailableSwapMiB,
                        telemetry.LoadAverage1m,
                        telemetry.DiskAvailableGiB,
                        now,
                        telemetry.CpuCores,
                        telemetry.CpuUsagePercent,
                        telemetry.LoadAverage5m,
                        telemetry.LoadAverage15m,
                        telemetry.DiskTotalGiB,
                        telemetry.UptimeSeconds);
                    node.LastHealthMessage = NodeTelemetryRegistry.FormatHealthMessage(telemetry);
                }
                else
                {
                    if (!ok)
                    {
                        telemetryRegistry?.Clear(node.Id);
                    }

                    node.LastHealthMessage = ok ? "OK" : "Ping failed";
                }
            }
            catch (Exception ex)
            {
                telemetryRegistry?.Clear(node.Id);
                node.HealthStatus = NodeHealthStatus.Unhealthy;
                node.LastHealthMessage = ex.Message;
            }

            node.LastCheckedAt = now;
            await db.SaveChangesAsync(ct);
            return Results.Ok(ToNodeView(node, snapshot));
        });

        v1.MapDelete("/nodes/{id:guid}", async (
            Guid id,
            HttpContext ctx,
            ControlPlaneDbContext db,
            AuditLogService audit,
            CancellationToken ct) =>
        {
            var caller = EnsurePlatformAdmin(ctx);
            var node = await db.Nodes.FirstOrDefaultAsync(x => x.Id == id, ct)
                ?? throw new SandboxNotFoundException("Sandbox node not found.");

            if (await db.Instances.AnyAsync(x => x.NodeId == id, ct))
            {
                throw new SandboxConflictException("Cannot delete a node that still hosts sandbox instances. Drain instances first.");
            }

            db.Nodes.Remove(node);
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync(null, caller.ActorName, caller.Role.ToString(), "node.delete", "SandboxNode", id.ToString(), true, $"name={node.Name}", ct);
            return Results.NoContent();
        });

        return v1;
    }

    private static CallerIdentity EnsurePlatformAdmin(HttpContext ctx)
    {
        var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
        if (caller.Role != PlatformRole.PlatformAdmin)
        {
            throw new SandboxForbiddenException("PlatformAdmin role is required.");
        }

        return caller;
    }

    private static object ToNodeView(SandboxNode n, NodeTelemetrySnapshot? telemetry = null) => new
    {
        n.Id,
        n.Name,
        n.BaseUrl,
        HasApiToken = !string.IsNullOrWhiteSpace(n.ApiTokenCipherText),
        n.Region,
        n.Zone,
        Labels = NodeScheduler.ParseLabels(n.LabelsJson),
        CapacityCpu = ResourceQuantityParser.FormatCpuMillis(n.CapacityCpuMillis),
        CapacityMemory = ResourceQuantityParser.FormatMemoryMiB(n.CapacityMemoryMiB),
        n.MaxSandboxes,
        AllocatedCpu = ResourceQuantityParser.FormatCpuMillis(n.AllocatedCpuMillis),
        AllocatedMemory = ResourceQuantityParser.FormatMemoryMiB(n.AllocatedMemoryMiB),
        n.ActiveSandboxes,
        Status = n.Status.ToString(),
        HealthStatus = n.HealthStatus.ToString(),
        n.LastHealthMessage,
        LastCheckedAt = telemetry != null && (!n.LastCheckedAt.HasValue || telemetry.ObservedAt > n.LastCheckedAt.Value)
            ? telemetry.ObservedAt
            : n.LastCheckedAt,
        n.CreatedAt,
        HostTelemetry = telemetry == null ? null : new
        {
            telemetry.CpuCores,
            telemetry.CpuUsagePercent,
            telemetry.TotalMemoryMiB,
            telemetry.UsedMemoryMiB,
            telemetry.AvailableMemoryMiB,
            telemetry.TotalSwapMiB,
            telemetry.UsedSwapMiB,
            telemetry.AvailableSwapMiB,
            telemetry.LoadAverage1m,
            telemetry.LoadAverage5m,
            telemetry.LoadAverage15m,
            telemetry.DiskTotalGiB,
            telemetry.DiskUsedGiB,
            telemetry.DiskAvailableGiB,
            telemetry.UptimeSeconds,
            telemetry.ObservedAt
        }
    };
}
