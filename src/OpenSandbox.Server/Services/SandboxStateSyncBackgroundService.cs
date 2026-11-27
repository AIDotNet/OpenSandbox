using Microsoft.Extensions.Options;
using OpenSandbox.Abstractions.Services;
using OpenSandbox.Server.Options;

namespace OpenSandbox.Server.Services;

/// <summary>
/// Reconciles managed sandbox containers on startup and streams live Docker Engine events
/// to keep sandbox states synchronized without polling docker inspect on every list request.
/// </summary>
public sealed class SandboxStateSyncBackgroundService(
    ISandboxRuntime runtime,
    OpenSandboxService sandboxService,
    IOptions<OpenSandboxServerOptions> options,
    ILogger<SandboxStateSyncBackgroundService> logger) : BackgroundService
{
    private readonly bool _enabled = options.Value.EnableEventSync;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_enabled)
        {
            sandboxService.MarkEventSyncActive(false);
            return;
        }

        var retryDelaySeconds = 2;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await sandboxService.ReconcileFromRuntimeAsync(stoppingToken);
                sandboxService.MarkEventSyncActive(true);
                retryDelaySeconds = 2;

                await foreach (var runtimeEvent in runtime.WatchEventsAsync(stoppingToken))
                {
                    await sandboxService.ApplyRuntimeEventAsync(runtimeEvent, stoppingToken);
                }

                // Stream ended cleanly (e.g. Docker daemon restarted); mark inactive until re-synced.
                sandboxService.MarkEventSyncActive(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                sandboxService.MarkEventSyncActive(false);
                logger.LogWarning(
                    ex,
                    "Docker Engine event stream disconnected; falling back to on-demand inspect and retrying in {DelaySeconds}s.",
                    retryDelaySeconds);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(retryDelaySeconds), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            retryDelaySeconds = Math.Min(retryDelaySeconds * 2, 30);
        }

        sandboxService.MarkEventSyncActive(false);
    }
}
