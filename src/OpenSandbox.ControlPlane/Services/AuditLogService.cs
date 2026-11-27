using OpenSandbox.ControlPlane.Data;
using OpenSandbox.ControlPlane.Domain;

namespace OpenSandbox.ControlPlane.Services;

public sealed class AuditLogService(ControlPlaneDbContext dbContext)
{
    public async Task WriteAsync(
        Guid? tenantId,
        string actor,
        string role,
        string action,
        string resourceType,
        string? resourceId,
        bool success,
        string? detail = null,
        CancellationToken cancellationToken = default)
    {
        dbContext.AuditLogs.Add(new AuditLogEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            TenantId = tenantId,
            Actor = actor,
            Role = role,
            Action = action,
            ResourceType = resourceType,
            ResourceId = resourceId,
            Success = success,
            Detail = detail
        });

        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
