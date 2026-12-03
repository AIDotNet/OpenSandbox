using System.Collections.Concurrent;
using OpenSandbox.Contracts;

namespace OpenSandbox.ControlPlane.Services;

public sealed record NodeTelemetrySnapshot(
    long TotalMemoryMiB,
    long AvailableMemoryMiB,
    long TotalSwapMiB,
    long AvailableSwapMiB,
    double LoadAverage1m,
    long DiskAvailableGiB,
    DateTimeOffset ObservedAt);

/// <summary>
/// Thread-safe in-memory store of live node host telemetry collected during background health probes.
/// </summary>
public sealed class NodeTelemetryRegistry
{
    private static readonly TimeSpan MaxFreshness = TimeSpan.FromSeconds(120);
    private readonly ConcurrentDictionary<Guid, NodeTelemetrySnapshot> _snapshots = new();

    public void Update(Guid nodeId, NodeHostTelemetry telemetry, DateTimeOffset observedAt)
    {
        _snapshots[nodeId] = new NodeTelemetrySnapshot(
            telemetry.TotalMemoryMiB,
            telemetry.AvailableMemoryMiB,
            telemetry.TotalSwapMiB,
            telemetry.AvailableSwapMiB,
            telemetry.LoadAverage1m,
            telemetry.DiskAvailableGiB,
            observedAt);
    }

    public void Clear(Guid nodeId) => _snapshots.TryRemove(nodeId, out _);

    public NodeTelemetrySnapshot? GetFresh(Guid nodeId, DateTimeOffset? now = null)
    {
        if (!_snapshots.TryGetValue(nodeId, out var snap))
        {
            return null;
        }

        var current = now ?? DateTimeOffset.UtcNow;
        return current - snap.ObservedAt <= MaxFreshness ? snap : null;
    }

    public IReadOnlyDictionary<Guid, NodeTelemetrySnapshot> GetFreshSnapshot(DateTimeOffset? now = null)
    {
        var current = now ?? DateTimeOffset.UtcNow;
        var result = new Dictionary<Guid, NodeTelemetrySnapshot>();
        foreach (var (nodeId, snap) in _snapshots)
        {
            if (current - snap.ObservedAt <= MaxFreshness)
            {
                result[nodeId] = snap;
            }
        }

        return result;
    }
}
