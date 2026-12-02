using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenSandbox.Contracts;
using OpenSandbox.ControlPlane.Data;
using OpenSandbox.ControlPlane.Domain;
using OpenSandbox.ControlPlane.Options;

namespace OpenSandbox.ControlPlane.Services;

public sealed record ClaimedWarmSlot(SandboxNode Node, string SandboxId, string? ContainerId);

public sealed class WarmPoolService(
    ControlPlaneDbContext dbContext,
    NodeScheduler scheduler,
    ISandboxNodeGateway nodeGateway,
    SecretProtectionService secretProtection,
    IOptions<ControlPlaneOptions> optionsAccessor,
    ILogger<WarmPoolService> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task ReconcileAllAsync(CancellationToken cancellationToken)
    {
        var poolIds = await dbContext.WarmPools.Select(static p => p.Id).ToListAsync(cancellationToken);
        foreach (var poolId in poolIds)
        {
            try
            {
                await ReconcilePoolAsync(poolId, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Failed to reconcile warm pool {PoolId}.", poolId);
            }
        }
    }

    public async Task<TemplateWarmPool?> ReconcilePoolAsync(Guid poolId, CancellationToken cancellationToken)
    {
        var pool = await dbContext.WarmPools
            .Include(static p => p.Template)
            .Include(static p => p.TemplateVersion)
            .Include(static p => p.Slots)
            .ThenInclude(static s => s.Node)
            .FirstOrDefaultAsync(p => p.Id == poolId, cancellationToken);
        if (pool?.TemplateVersion == null)
        {
            return null;
        }

        var targetSize = pool.IsEnabled ? Math.Max(0, pool.DesiredSize) : 0;
        var readySlots = pool.Slots.Where(static s => s.Status == WarmPoolSlotStatus.Ready).OrderBy(static s => s.CreatedAt).ToList();

        // Scale down excess warm slots
        if (readySlots.Count > targetSize)
        {
            var toRemove = readySlots.Skip(targetSize).ToList();
            foreach (var slot in toRemove)
            {
                await DeleteSlotAsync(slot, cancellationToken);
            }

            pool.UpdatedAt = DateTimeOffset.UtcNow;
            await dbContext.SaveChangesAsync(cancellationToken);
            return pool;
        }

        // Scale up missing warm slots
        var deficit = targetSize - readySlots.Count;
        if (deficit <= 0)
        {
            return pool;
        }

        var version = pool.TemplateVersion;
        var cpuMillis = ResourceQuantityParser.ParseCpuMillis(version.DefaultCpu, 500);
        var memoryMiB = ResourceQuantityParser.ParseMemoryMiB(version.DefaultMemory, 512);
        var selector = DeserializeOrDefault<Dictionary<string, string>>(version.NodeSelectorJson)
                       ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(pool.Region))
        {
            selector["region"] = pool.Region.Trim();
        }

        var entrypoint = DeserializeOrDefault<List<string>>(version.EntrypointJson) ?? [];
        var nodes = await dbContext.Nodes.ToListAsync(cancellationToken);

        for (var i = 0; i < deficit; i++)
        {
            SandboxNode node;
            try
            {
                node = scheduler.SelectNode(nodes, new SchedulingRequest(
                    RequestedCpuMillis: cpuMillis,
                    RequestedMemoryMiB: memoryMiB,
                    NodeSelector: selector,
                    PreferredRegion: pool.Region,
                    Strategy: optionsAccessor.Value.SchedulingStrategy,
                    CpuOvercommitRatio: optionsAccessor.Value.CpuOvercommitRatio,
                    MemoryOvercommitRatio: optionsAccessor.Value.MemoryOvercommitRatio));
            }
            catch (Exception ex)
            {
                logger.LogWarning("Warm pool '{PoolName}' cannot schedule slot ({Remaining} remaining): {Message}", pool.Name, deficit - i, ex.Message);
                break;
            }

            var nodeToken = string.IsNullOrWhiteSpace(node.ApiTokenCipherText)
                ? string.Empty
                : secretProtection.UnprotectNodeToken(node.ApiTokenCipherText);

            var createRequest = new CreateSandboxRequest
            {
                Image = new ImageSpec { Uri = version.Image },
                Entrypoint = entrypoint.Count > 0 ? entrypoint : null,
                NeverExpires = true,
                ResourceLimits = new ResourceLimits
                {
                    Cpu = ResourceQuantityParser.FormatCpuMillis(cpuMillis),
                    Memory = ResourceQuantityParser.FormatMemoryMiB(memoryMiB)
                },
                NetworkPolicy = new NetworkPolicy { DefaultAction = version.NetworkPolicyAction },
                Metadata = new Dictionary<string, string>
                {
                    ["managedBy"] = "opensandbox-warmpool",
                    ["warmPoolId"] = pool.Id.ToString(),
                    ["templateVersionId"] = version.Id.ToString()
                }
            };

            var created = await nodeGateway.CreateSandboxAsync(node.BaseUrl, nodeToken, createRequest, cancellationToken);

            node.ActiveSandboxes += 1;
            node.AllocatedCpuMillis += cpuMillis;
            node.AllocatedMemoryMiB += memoryMiB;

            var slot = new WarmPoolSlot
            {
                WarmPoolId = pool.Id,
                NodeId = node.Id,
                SandboxId = created.Id,
                ContainerId = created.ContainerId,
                CpuMillis = cpuMillis,
                MemoryMiB = memoryMiB,
                Status = WarmPoolSlotStatus.Ready
            };
            dbContext.WarmPoolSlots.Add(slot);
            pool.UpdatedAt = DateTimeOffset.UtcNow;
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return pool;
    }

    public async Task<ClaimedWarmSlot?> TryClaimReadySlotAsync(
        Guid templateVersionId,
        int cpuMillis,
        long memoryMiB,
        string? preferredRegion,
        Guid? preferredNodeId,
        CancellationToken cancellationToken)
    {
        var query = dbContext.WarmPoolSlots
            .Include(static s => s.WarmPool)
            .Include(static s => s.Node)
            .Where(s => s.Status == WarmPoolSlotStatus.Ready
                        && s.WarmPool != null
                        && s.WarmPool.TemplateVersionId == templateVersionId
                        && s.CpuMillis == cpuMillis
                        && s.MemoryMiB == memoryMiB
                        && s.Node != null
                        && s.Node.Status == NodeStatus.Active
                        && s.Node.HealthStatus != NodeHealthStatus.Unhealthy);

        if (preferredNodeId.HasValue)
        {
            query = query.Where(s => s.NodeId == preferredNodeId.Value);
        }

        var slots = await query.ToListAsync(cancellationToken);
        if (slots.Count == 0)
        {
            return null;
        }

        var chosen = slots
            .OrderByDescending(s => !string.IsNullOrWhiteSpace(preferredRegion)
                                    && string.Equals(s.Node!.Region, preferredRegion, StringComparison.OrdinalIgnoreCase))
            .ThenBy(static s => s.CreatedAt)
            .First();

        var claimedNode = chosen.Node!;
        var sandboxId = chosen.SandboxId;
        var containerId = chosen.ContainerId;

        // Transfer ownership from warm pool to SandboxInstance (node capacity is already accounted for!)
        dbContext.WarmPoolSlots.Remove(chosen);
        await dbContext.SaveChangesAsync(cancellationToken);

        return new ClaimedWarmSlot(claimedNode, sandboxId, containerId);
    }

    public async Task DrainAndDeletePoolAsync(TemplateWarmPool pool, CancellationToken cancellationToken)
    {
        foreach (var slot in pool.Slots.ToList())
        {
            await DeleteSlotAsync(slot, cancellationToken);
        }

        dbContext.WarmPools.Remove(pool);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task DeleteSlotAsync(WarmPoolSlot slot, CancellationToken cancellationToken)
    {
        var node = slot.Node ?? await dbContext.Nodes.FirstOrDefaultAsync(n => n.Id == slot.NodeId, cancellationToken);
        if (node != null)
        {
            try
            {
                var token = string.IsNullOrWhiteSpace(node.ApiTokenCipherText)
                    ? string.Empty
                    : secretProtection.UnprotectNodeToken(node.ApiTokenCipherText);
                await nodeGateway.DeleteSandboxAsync(node.BaseUrl, token, slot.SandboxId, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to delete warm pool sandbox {SandboxId} on node {NodeName}.", slot.SandboxId, node.Name);
            }

            node.ActiveSandboxes = Math.Max(0, node.ActiveSandboxes - 1);
            node.AllocatedCpuMillis = Math.Max(0, node.AllocatedCpuMillis - slot.CpuMillis);
            node.AllocatedMemoryMiB = Math.Max(0, node.AllocatedMemoryMiB - slot.MemoryMiB);
        }

        dbContext.WarmPoolSlots.Remove(slot);
    }

    private static T? DeserializeOrDefault<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return default;
        }
    }
}
