using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenSandbox.Abstractions;
using OpenSandbox.ControlPlane.Data;
using OpenSandbox.ControlPlane.Options;

namespace OpenSandbox.ControlPlane.Services;

/// <summary>
/// Periodically sweeps expired sandbox instances (removing them and reclaiming node capacity)
/// and auto-pauses idle instances belonging to tenants with IdleAutoPauseMinutes configured.
/// </summary>
public sealed class InstanceLifecycleBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOptions<ControlPlaneOptions> optionsAccessor,
    ILogger<InstanceLifecycleBackgroundService> logger) : BackgroundService
{
    private readonly bool _enabled = optionsAccessor.Value.EnableLifecycleSweep;
    private readonly TimeSpan _interval = TimeSpan.FromSeconds(Math.Max(5, optionsAccessor.Value.LifecycleSweepIntervalSeconds));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(_interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Instance lifecycle sweep failed.");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async Task SweepOnceAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var gateway = scope.ServiceProvider.GetRequiredService<ISandboxNodeGateway>();
        var orchestration = scope.ServiceProvider.GetRequiredService<InstanceOrchestrationService>();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretProtectionService>();
        var previewRouting = scope.ServiceProvider.GetRequiredService<PreviewRoutingService>();
        var audit = scope.ServiceProvider.GetRequiredService<AuditLogService>();

        var now = DateTimeOffset.UtcNow;
        var instances = await db.Instances
            .Include(static x => x.Node)
            .Include(static x => x.Tenant)
            .Include(static x => x.Volume)
            .Where(static x => x.State != SandboxStateNames.Deleted)
            .ToListAsync(cancellationToken);

        foreach (var instance in instances)
        {
            var node = instance.Node;
            var token = node != null && !string.IsNullOrWhiteSpace(node.ApiTokenCipherText)
                ? secrets.UnprotectNodeToken(node.ApiTokenCipherText)
                : string.Empty;

            // 1. Auto-expire
            if (!instance.NeverExpires && instance.ExpiresAt.HasValue && instance.ExpiresAt.Value <= now)
            {
                try
                {
                    if (node != null && !string.IsNullOrWhiteSpace(instance.SandboxId))
                    {
                        await gateway.DeleteSandboxAsync(node.BaseUrl, token, instance.SandboxId, cancellationToken);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to delete expired sandbox {SandboxId} on node {NodeName}.", instance.SandboxId, node?.Name);
                }

                if (node != null && SandboxStateNames.ConsumesComputeCapacity(instance.State))
                {
                    node.ActiveSandboxes = Math.Max(0, node.ActiveSandboxes - 1);
                    node.AllocatedCpuMillis = Math.Max(0, node.AllocatedCpuMillis - instance.CpuMillis);
                    node.AllocatedMemoryMiB = Math.Max(0, node.AllocatedMemoryMiB - instance.MemoryMiB);
                }

                var slug = instance.Slug;
                var tenantId = instance.TenantId;
                var instanceId = instance.Id;
                db.Instances.Remove(instance);
                await db.SaveChangesAsync(cancellationToken);

                previewRouting.EvictRoute(slug);
                await audit.WriteAsync(tenantId, "system:lifecycle", "System", "instance.auto_expire", "SandboxInstance", instanceId.ToString(), true, $"slug={slug}", cancellationToken);
                continue;
            }

            // 2. Idle auto-pause or auto-stop (hibernation)
            var idleMinutes = instance.Tenant?.IdleAutoPauseMinutes;
            if (idleMinutes is > 0
                && string.Equals(instance.State, SandboxStateNames.Running, StringComparison.OrdinalIgnoreCase)
                && instance.LastActivityAt.AddMinutes(idleMinutes.Value) <= now
                && node != null
                && !string.IsNullOrWhiteSpace(instance.SandboxId))
            {
                try
                {
                    if (optionsAccessor.Value.IdleAutoStopInsteadOfPause)
                    {
                        var stopped = await gateway.StopSandboxAsync(node.BaseUrl, token, instance.SandboxId, 10, cancellationToken);
                        instance.State = stopped?.Status?.State ?? SandboxStateNames.Stopped;
                        instance.StatusReason = "idle_auto_stop";
                        instance.StatusMessage = $"Auto-stopped after {idleMinutes.Value} minutes of inactivity.";
                        instance.UpdatedAt = now;

                        node.ActiveSandboxes = Math.Max(0, node.ActiveSandboxes - 1);
                        node.AllocatedCpuMillis = Math.Max(0, node.AllocatedCpuMillis - instance.CpuMillis);
                        node.AllocatedMemoryMiB = Math.Max(0, node.AllocatedMemoryMiB - instance.MemoryMiB);

                        await orchestration.HibernateVolumeToS3IfEligibleAsync(instance, node, token, cancellationToken);

                        await db.SaveChangesAsync(cancellationToken);
                        await audit.WriteAsync(instance.TenantId, "system:lifecycle", "System", "instance.auto_stop", "SandboxInstance", instance.Id.ToString(), true, $"idleMinutes={idleMinutes.Value}", cancellationToken);
                    }
                    else
                    {
                        var paused = await gateway.PauseSandboxAsync(node.BaseUrl, token, instance.SandboxId, cancellationToken);
                        instance.State = paused?.Status?.State ?? SandboxStateNames.Paused;
                        instance.StatusReason = "idle_auto_pause";
                        instance.StatusMessage = $"Auto-paused after {idleMinutes.Value} minutes of inactivity.";
                        instance.UpdatedAt = now;
                        await db.SaveChangesAsync(cancellationToken);

                        await audit.WriteAsync(instance.TenantId, "system:lifecycle", "System", "instance.auto_pause", "SandboxInstance", instance.Id.ToString(), true, $"idleMinutes={idleMinutes.Value}", cancellationToken);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to auto-hibernate idle instance {InstanceId}.", instance.Id);
                }
            }
        }

        // 3. LRU eviction of local S3-synced free-pool cached volumes
        await EvictCachedVolumesAsync(db, gateway, secrets, audit, now, cancellationToken);
    }

    private async Task EvictCachedVolumesAsync(
        ControlPlaneDbContext db,
        ISandboxNodeGateway gateway,
        SecretProtectionService secrets,
        AuditLogService audit,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var opts = optionsAccessor.Value;
        if (!opts.VolumeEviction.Enabled || !opts.S3.Enabled)
        {
            return;
        }

        var maxPerNode = opts.VolumeEviction.MaxCachedVolumesPerNode;
        var maxAgeMinutes = opts.VolumeEviction.MaxCachedVolumeAgeMinutes;
        if (maxPerNode <= 0 && maxAgeMinutes <= 0)
        {
            return;
        }

        var cachedVolumes = await db.Volumes
            .Include(static v => v.Instance)
                .ThenInclude(static i => i!.Node)
            .Where(static v => v.State == "Cached"
                               && v.SyncedGeneration > 0
                               && v.SyncedGeneration == v.Generation
                               && v.LeaseNodeId == null
                               && v.Instance != null
                               && v.Instance.State == OpenSandbox.Abstractions.SandboxStateNames.Stopped)
            .ToListAsync(cancellationToken);

        var eligible = cachedVolumes
            .Where(v => opts.S3.HibernateToS3Pools.Any(p => string.Equals(p, v.Pool, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        foreach (var nodeGroup in eligible.GroupBy(static v => v.Instance!.NodeId))
        {
            var ordered = nodeGroup
                .OrderBy(static v => v.Instance!.LastActivityAt)
                .ThenBy(static v => v.LastSyncedAt ?? v.UpdatedAt)
                .ToList();

            var remaining = ordered.Count;
            foreach (var volume in ordered)
            {
                var syncTime = volume.LastSyncedAt ?? volume.UpdatedAt;
                var expiredByAge = maxAgeMinutes > 0 && syncTime.AddMinutes(maxAgeMinutes) <= now;
                var exceededCount = maxPerNode > 0 && remaining > maxPerNode;
                if (!expiredByAge && !exceededCount)
                {
                    continue;
                }

                var instance = volume.Instance!;
                var node = instance.Node;
                if (node == null)
                {
                    continue;
                }

                var token = string.IsNullOrWhiteSpace(node.ApiTokenCipherText)
                    ? string.Empty
                    : secrets.UnprotectNodeToken(node.ApiTokenCipherText);

                try
                {
                    if (!string.IsNullOrWhiteSpace(instance.SandboxId))
                    {
                        await gateway.DeleteSandboxAsync(node.BaseUrl, token, instance.SandboxId, cancellationToken);
                    }

                    await gateway.DeleteVolumeAsync(node.BaseUrl, token, volume.VolumeName, cancellationToken);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to LRU-evict cached volume {VolumeName} on node {NodeName}.", volume.VolumeName, node.Name);
                    continue;
                }

                volume.State = "ArchivedOnly";
                volume.EvictedAt = now;
                volume.UpdatedAt = now;
                instance.SandboxId = string.Empty;
                instance.ContainerId = null;
                instance.StatusReason = "evicted_to_s3";
                instance.UpdatedAt = now;
                remaining--;

                await db.SaveChangesAsync(cancellationToken);
                await audit.WriteAsync(
                    instance.TenantId,
                    "system:lifecycle",
                    "System",
                    "volume.lru_evict",
                    "SandboxVolume",
                    volume.VolumeName,
                    true,
                    $"node={node.Name}, gen={volume.SyncedGeneration}, reason={(expiredByAge ? "age" : "count")}",
                    cancellationToken);
            }
        }
    }
}
