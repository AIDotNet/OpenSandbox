using System.Text.Json;
using OpenSandbox.Abstractions;
using OpenSandbox.ControlPlane.Domain;

namespace OpenSandbox.ControlPlane.Services;

public sealed record SchedulingRequest(
    int RequestedCpuMillis,
    long RequestedMemoryMiB,
    IReadOnlyDictionary<string, string>? NodeSelector = null,
    string? PreferredRegion = null,
    Guid? PreferredNodeId = null,
    string Strategy = "LeastAllocated",
    double CpuOvercommitRatio = 8.0,
    double MemoryOvercommitRatio = 8.0);

public sealed class NodeScheduler
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static bool HasCapacity(
        SandboxNode node,
        int requestedCpuMillis,
        long requestedMemoryMiB,
        bool checkSandboxSlot,
        double cpuOvercommitRatio,
        double memoryOvercommitRatio)
    {
        if (checkSandboxSlot && node.MaxSandboxes > 0 && node.ActiveSandboxes >= node.MaxSandboxes)
        {
            return false;
        }

        if (cpuOvercommitRatio > 0)
        {
            var effectiveCpu = node.CapacityCpuMillis * cpuOvercommitRatio;
            if (node.AllocatedCpuMillis + requestedCpuMillis > effectiveCpu)
            {
                return false;
            }
        }

        if (memoryOvercommitRatio > 0)
        {
            var effectiveMem = node.CapacityMemoryMiB * memoryOvercommitRatio;
            if (node.AllocatedMemoryMiB + requestedMemoryMiB > effectiveMem)
            {
                return false;
            }
        }

        return true;
    }

    public SandboxNode SelectNode(IReadOnlyCollection<SandboxNode> candidates, SchedulingRequest request)
    {
        if (candidates.Count == 0)
        {
            throw new SandboxConflictException("No sandbox nodes are registered in the control plane.", "NoNodesAvailable");
        }

        var filteredOutByStatus = 0;
        var filteredOutByHealth = 0;
        var filteredOutBySelector = 0;
        var filteredOutByCapacity = 0;

        var eligible = new List<SandboxNode>();
        foreach (var node in candidates)
        {
            if (request.PreferredNodeId.HasValue && node.Id != request.PreferredNodeId.Value)
            {
                continue;
            }

            if (node.Status != NodeStatus.Active)
            {
                filteredOutByStatus++;
                continue;
            }

            if (node.HealthStatus == NodeHealthStatus.Unhealthy)
            {
                filteredOutByHealth++;
                continue;
            }

            if (!MatchesSelector(node, request.NodeSelector))
            {
                filteredOutBySelector++;
                continue;
            }

            if (!HasCapacity(
                    node,
                    request.RequestedCpuMillis,
                    request.RequestedMemoryMiB,
                    checkSandboxSlot: true,
                    request.CpuOvercommitRatio,
                    request.MemoryOvercommitRatio))
            {
                filteredOutByCapacity++;
                continue;
            }

            eligible.Add(node);
        }

        if (eligible.Count == 0)
        {
            throw new SandboxConflictException(
                $"No eligible sandbox node available for {request.RequestedCpuMillis}m CPU / {request.RequestedMemoryMiB}Mi memory " +
                $"(filtered: status={filteredOutByStatus}, unhealthy={filteredOutByHealth}, selector={filteredOutBySelector}, capacity={filteredOutByCapacity}).",
                "SchedulingFailed");
        }

        var binPacking = string.Equals(request.Strategy, "BinPacking", StringComparison.OrdinalIgnoreCase);

        return eligible
            .OrderByDescending(node => ScoreNode(node, request, binPacking))
            .ThenBy(static node => node.ActiveSandboxes)
            .ThenBy(static node => node.Name, StringComparer.OrdinalIgnoreCase)
            .First();
    }

    private static double ScoreNode(SandboxNode node, SchedulingRequest request, bool binPacking)
    {
        double score = 0;

        // Strongly prefer verified healthy nodes over unknown newly registered nodes.
        if (node.HealthStatus == NodeHealthStatus.Healthy)
        {
            score += 1000;
        }

        // Region affinity preference.
        if (!string.IsNullOrWhiteSpace(request.PreferredRegion)
            && string.Equals(node.Region, request.PreferredRegion.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            score += 50;
        }

        var cpuRatio = node.CapacityCpuMillis > 0
            ? (double)(node.AllocatedCpuMillis + request.RequestedCpuMillis) / node.CapacityCpuMillis
            : 1d;
        var memRatio = node.CapacityMemoryMiB > 0
            ? (double)(node.AllocatedMemoryMiB + request.RequestedMemoryMiB) / node.CapacityMemoryMiB
            : 1d;
        var slotRatio = node.MaxSandboxes > 0
            ? (double)(node.ActiveSandboxes + 1) / node.MaxSandboxes
            : 1d;

        var utilization = Math.Max(0d, (cpuRatio + memRatio + slotRatio) / 3d);
        score += binPacking ? utilization * 100d : (1d - utilization) * 100d;

        return score;
    }

    private static bool MatchesSelector(SandboxNode node, IReadOnlyDictionary<string, string>? selector)
    {
        if (selector == null || selector.Count == 0)
        {
            return true;
        }

        var labels = ParseLabels(node.LabelsJson);
        foreach (var (key, expectedValue) in selector)
        {
            if (string.Equals(key, "region", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(node.Region, expectedValue, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                continue;
            }

            if (string.Equals(key, "zone", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(node.Zone, expectedValue, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                continue;
            }

            if (!labels.TryGetValue(key, out var actualValue)
                || !string.Equals(actualValue, expectedValue, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public static Dictionary<string, string> ParseLabels(string? labelsJson)
    {
        if (string.IsNullOrWhiteSpace(labelsJson))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(labelsJson, JsonOptions);
            return parsed == null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }
}
