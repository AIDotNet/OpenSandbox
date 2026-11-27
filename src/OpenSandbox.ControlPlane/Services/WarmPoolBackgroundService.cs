using Microsoft.Extensions.Options;
using OpenSandbox.ControlPlane.Options;

namespace OpenSandbox.ControlPlane.Services;

public sealed class WarmPoolBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOptions<ControlPlaneOptions> optionsAccessor,
    ILogger<WarmPoolBackgroundService> logger) : BackgroundService
{
    private readonly bool _enabled = optionsAccessor.Value.EnableWarmPoolReconcile;
    private readonly TimeSpan _interval = TimeSpan.FromSeconds(Math.Max(5, optionsAccessor.Value.WarmPoolReconcileIntervalSeconds));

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
                using var scope = scopeFactory.CreateScope();
                var warmPoolService = scope.ServiceProvider.GetRequiredService<WarmPoolService>();
                await warmPoolService.ReconcileAllAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Warm pool reconciliation loop failed.");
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
}
