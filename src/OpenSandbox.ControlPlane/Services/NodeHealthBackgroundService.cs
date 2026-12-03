using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenSandbox.Abstractions;
using OpenSandbox.ControlPlane.Data;
using OpenSandbox.ControlPlane.Domain;
using OpenSandbox.ControlPlane.Options;

namespace OpenSandbox.ControlPlane.Services;

public sealed class NodeHealthBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOptions<ControlPlaneOptions> optionsAccessor,
    ILogger<NodeHealthBackgroundService> logger) : BackgroundService
{
    private readonly bool _enabled = optionsAccessor.Value.EnableNodeHealthPolling;
    private readonly TimeSpan _interval = TimeSpan.FromSeconds(Math.Max(5, optionsAccessor.Value.NodeHealthCheckIntervalSeconds));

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
                await PollOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Node health and telemetry sync failed.");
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

    public async Task PollOnceAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var gateway = scope.ServiceProvider.GetRequiredService<ISandboxNodeGateway>();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretProtectionService>();
        var telemetryRegistry = scope.ServiceProvider.GetService<NodeTelemetryRegistry>();

        var nodes = await dbContext.Nodes.ToListAsync(cancellationToken);
        if (nodes.Count == 0)
        {
            return;
        }

        // Recalculate allocated capacity per node from compute-consuming instances in DB (Stopped/Deleted release compute).
        var activeInstances = await dbContext.Instances
            .Where(static x => x.State != SandboxStateNames.Deleted && x.State != SandboxStateNames.Stopped)
            .GroupBy(static x => x.NodeId)
            .Select(static g => new
            {
                NodeId = g.Key,
                Count = g.Count(),
                Cpu = g.Sum(static i => i.CpuMillis),
                Mem = g.Sum(static i => i.MemoryMiB)
            })
            .ToDictionaryAsync(static x => x.NodeId, cancellationToken);

        var now = DateTimeOffset.UtcNow;
        foreach (var node in nodes)
        {
            if (activeInstances.TryGetValue(node.Id, out var usage))
            {
                node.ActiveSandboxes = usage.Count;
                node.AllocatedCpuMillis = usage.Cpu;
                node.AllocatedMemoryMiB = usage.Mem;
            }
            else
            {
                node.ActiveSandboxes = 0;
                node.AllocatedCpuMillis = 0;
                node.AllocatedMemoryMiB = 0;
            }

            try
            {
                var token = string.IsNullOrWhiteSpace(node.ApiTokenCipherText)
                    ? string.Empty
                    : secrets.UnprotectNodeToken(node.ApiTokenCipherText);
                var (ok, telemetry) = await gateway.ProbeNodeAsync(node.BaseUrl, token, cancellationToken);
                node.HealthStatus = ok ? NodeHealthStatus.Healthy : NodeHealthStatus.Unhealthy;
                if (ok && telemetry != null)
                {
                    telemetryRegistry?.Update(node.Id, telemetry, now);
                    node.LastHealthMessage =
                        $"OK (mem={telemetry.AvailableMemoryMiB / 1024.0:F1}/{telemetry.TotalMemoryMiB / 1024.0:F1}GiB free, " +
                        $"swap={telemetry.AvailableSwapMiB / 1024.0:F1}/{telemetry.TotalSwapMiB / 1024.0:F1}GiB free, " +
                        $"disk={telemetry.DiskAvailableGiB}GiB free, load={telemetry.LoadAverage1m:F2})";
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
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
