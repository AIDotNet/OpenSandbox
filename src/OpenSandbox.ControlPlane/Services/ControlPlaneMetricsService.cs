using System.Text;
using Microsoft.EntityFrameworkCore;
using OpenSandbox.ControlPlane.Data;
using OpenSandbox.ControlPlane.Domain;

namespace OpenSandbox.ControlPlane.Services;

public sealed class ControlPlaneMetricsService(ControlPlaneDbContext dbContext)
{
    public async Task<string> RenderPrometheusMetricsAsync(CancellationToken cancellationToken)
    {
        var nodes = await dbContext.Nodes.AsNoTracking().ToListAsync(cancellationToken);
        var instances = await dbContext.Instances.AsNoTracking().Select(static x => x.State).ToListAsync(cancellationToken);
        var tenantCount = await dbContext.Tenants.CountAsync(cancellationToken);

        var sb = new StringBuilder();
        sb.AppendLine("# HELP opensandbox_cp_nodes_total Total registered sandbox nodes.");
        sb.AppendLine("# TYPE opensandbox_cp_nodes_total gauge");
        sb.AppendLine($"opensandbox_cp_nodes_total {nodes.Count}");

        sb.AppendLine("# HELP opensandbox_cp_nodes_healthy Number of healthy sandbox nodes.");
        sb.AppendLine("# TYPE opensandbox_cp_nodes_healthy gauge");
        sb.AppendLine($"opensandbox_cp_nodes_healthy {nodes.Count(static n => n.HealthStatus == NodeHealthStatus.Healthy)}");

        sb.AppendLine("# HELP opensandbox_cp_node_cpu_capacity_millis Node total CPU capacity in millicores.");
        sb.AppendLine("# TYPE opensandbox_cp_node_cpu_capacity_millis gauge");
        sb.AppendLine("# HELP opensandbox_cp_node_cpu_allocated_millis Node allocated CPU in millicores.");
        sb.AppendLine("# TYPE opensandbox_cp_node_cpu_allocated_millis gauge");
        sb.AppendLine("# HELP opensandbox_cp_node_memory_capacity_mib Node total memory capacity in MiB.");
        sb.AppendLine("# TYPE opensandbox_cp_node_memory_capacity_mib gauge");
        sb.AppendLine("# HELP opensandbox_cp_node_memory_allocated_mib Node allocated memory in MiB.");
        sb.AppendLine("# TYPE opensandbox_cp_node_memory_allocated_mib gauge");

        foreach (var node in nodes)
        {
            var label = $"node=\"{EscapeLabel(node.Name)}\",region=\"{EscapeLabel(node.Region)}\"";
            sb.AppendLine($"opensandbox_cp_node_cpu_capacity_millis{{{label}}} {node.CapacityCpuMillis}");
            sb.AppendLine($"opensandbox_cp_node_cpu_allocated_millis{{{label}}} {node.AllocatedCpuMillis}");
            sb.AppendLine($"opensandbox_cp_node_memory_capacity_mib{{{label}}} {node.CapacityMemoryMiB}");
            sb.AppendLine($"opensandbox_cp_node_memory_allocated_mib{{{label}}} {node.AllocatedMemoryMiB}");
        }

        sb.AppendLine("# HELP opensandbox_cp_instances_total Total managed sandbox instances.");
        sb.AppendLine("# TYPE opensandbox_cp_instances_total gauge");
        sb.AppendLine($"opensandbox_cp_instances_total {instances.Count}");

        sb.AppendLine("# HELP opensandbox_cp_instances_by_state Managed sandbox instances grouped by state.");
        sb.AppendLine("# TYPE opensandbox_cp_instances_by_state gauge");
        foreach (var group in instances.GroupBy(static s => s, StringComparer.OrdinalIgnoreCase).OrderBy(static g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine($"opensandbox_cp_instances_by_state{{state=\"{EscapeLabel(group.Key)}\"}} {group.Count()}");
        }

        sb.AppendLine("# HELP opensandbox_cp_tenants_total Total registered tenants.");
        sb.AppendLine("# TYPE opensandbox_cp_tenants_total gauge");
        sb.AppendLine($"opensandbox_cp_tenants_total {tenantCount}");

        return sb.ToString();
    }

    private static string EscapeLabel(string value)
        => value.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
