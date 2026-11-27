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
        var secrets = scope.ServiceProvider.GetRequiredService<SecretProtectionService>();
        var previewRouting = scope.ServiceProvider.GetRequiredService<PreviewRoutingService>();
        var audit = scope.ServiceProvider.GetRequiredService<AuditLogService>();

        var now = DateTimeOffset.UtcNow;
        var instances = await db.Instances
            .Include(static x => x.Node)
            .Include(static x => x.Tenant)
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

                if (node != null)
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

            // 2. Idle auto-pause
            var idleMinutes = instance.Tenant?.IdleAutoPauseMinutes;
            if (idleMinutes is > 0
                && string.Equals(instance.State, SandboxStateNames.Running, StringComparison.OrdinalIgnoreCase)
                && instance.LastActivityAt.AddMinutes(idleMinutes.Value) <= now
                && node != null
                && !string.IsNullOrWhiteSpace(instance.SandboxId))
            {
                try
                {
                    var paused = await gateway.PauseSandboxAsync(node.BaseUrl, token, instance.SandboxId, cancellationToken);
                    instance.State = paused?.Status?.State ?? SandboxStateNames.Paused;
                    instance.StatusReason = "idle_auto_pause";
                    instance.StatusMessage = $"Auto-paused after {idleMinutes.Value} minutes of inactivity.";
                    instance.UpdatedAt = now;
                    await db.SaveChangesAsync(cancellationToken);

                    await audit.WriteAsync(instance.TenantId, "system:lifecycle", "System", "instance.auto_pause", "SandboxInstance", instance.Id.ToString(), true, $"idleMinutes={idleMinutes.Value}", cancellationToken);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to auto-pause idle instance {InstanceId}.", instance.Id);
                }
            }
        }
    }
}
