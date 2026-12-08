using System.Collections.Concurrent;
using System.Globalization;
using OpenSandbox.Contracts;

namespace OpenSandbox.ControlPlane.Services;

public sealed record NodeTelemetrySnapshot(
    long TotalMemoryMiB,
    long AvailableMemoryMiB,
    long TotalSwapMiB,
    long AvailableSwapMiB,
    double LoadAverage1m,
    long DiskAvailableGiB,
    DateTimeOffset ObservedAt,
    int CpuCores = 0,
    double? CpuUsagePercent = null,
    double? LoadAverage5m = null,
    double? LoadAverage15m = null,
    long DiskTotalGiB = 0,
    long? UptimeSeconds = null)
{
    public long UsedMemoryMiB => Math.Max(0L, TotalMemoryMiB - AvailableMemoryMiB);
    public long UsedSwapMiB => Math.Max(0L, TotalSwapMiB - AvailableSwapMiB);
    public long DiskUsedGiB => DiskTotalGiB > 0 ? Math.Max(0L, DiskTotalGiB - DiskAvailableGiB) : 0L;
}

/// <summary>
/// Thread-safe in-memory store of live node host telemetry collected during background health probes.
/// </summary>
public sealed class NodeTelemetryRegistry
{
    private static readonly TimeSpan MaxFreshness = TimeSpan.FromSeconds(120);
    private readonly ConcurrentDictionary<Guid, NodeTelemetrySnapshot> _snapshots = new();

    public NodeTelemetrySnapshot Update(Guid nodeId, NodeHostTelemetry telemetry, DateTimeOffset observedAt)
    {
        var snapshot = new NodeTelemetrySnapshot(
            telemetry.TotalMemoryMiB,
            telemetry.AvailableMemoryMiB,
            telemetry.TotalSwapMiB,
            telemetry.AvailableSwapMiB,
            telemetry.LoadAverage1m,
            telemetry.DiskAvailableGiB,
            observedAt,
            telemetry.CpuCores,
            telemetry.CpuUsagePercent,
            telemetry.LoadAverage5m,
            telemetry.LoadAverage15m,
            telemetry.DiskTotalGiB,
            telemetry.UptimeSeconds);
        _snapshots[nodeId] = snapshot;
        return snapshot;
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

    public static string FormatHealthMessage(NodeHostTelemetry telemetry)
    {
        var parts = new List<string>(5);
        if (telemetry.CpuUsagePercent.HasValue)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"cpu={telemetry.CpuUsagePercent.Value:F1}%"));
        }

        parts.Add(string.Create(
            CultureInfo.InvariantCulture,
            $"mem={telemetry.AvailableMemoryMiB / 1024.0:F1}/{telemetry.TotalMemoryMiB / 1024.0:F1}GiB free"));

        parts.Add(string.Create(
            CultureInfo.InvariantCulture,
            $"swap={telemetry.AvailableSwapMiB / 1024.0:F1}/{telemetry.TotalSwapMiB / 1024.0:F1}GiB free"));

        parts.Add(telemetry.DiskTotalGiB > 0
            ? string.Create(CultureInfo.InvariantCulture, $"disk={telemetry.DiskAvailableGiB}/{telemetry.DiskTotalGiB}GiB free")
            : string.Create(CultureInfo.InvariantCulture, $"disk={telemetry.DiskAvailableGiB}GiB free"));

        parts.Add(string.Create(CultureInfo.InvariantCulture, $"load={telemetry.LoadAverage1m:F2}"));
        return $"OK ({string.Join(", ", parts)})";
    }
}
