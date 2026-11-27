using Microsoft.EntityFrameworkCore;
using OpenSandbox.Abstractions;
using OpenSandbox.ControlPlane.Contracts;
using OpenSandbox.ControlPlane.Data;
using OpenSandbox.ControlPlane.Domain;
using OpenSandbox.ControlPlane.Middleware;
using OpenSandbox.ControlPlane.Services;

namespace OpenSandbox.ControlPlane.Endpoints;

public static class WarmPoolEndpoints
{
    public static RouteGroupBuilder MapWarmPoolEndpoints(this RouteGroupBuilder v1)
    {
        v1.MapGet("/warm-pools", async (HttpContext ctx, ControlPlaneDbContext db, CancellationToken ct) =>
        {
            EnsurePlatformAdmin(ctx);
            var pools = await db.WarmPools
                .Include(static p => p.Template)
                .Include(static p => p.TemplateVersion)
                .Include(static p => p.Slots)
                .ThenInclude(static s => s.Node)
                .OrderBy(static p => p.Name)
                .ToListAsync(ct);

            return Results.Ok(pools.Select(ToView));
        });

        v1.MapPost("/warm-pools", async (
            HttpContext ctx,
            CreateWarmPoolRequest req,
            ControlPlaneDbContext db,
            WarmPoolService warmPoolService,
            AuditLogService audit,
            CancellationToken ct) =>
        {
            var caller = EnsurePlatformAdmin(ctx);
            if (string.IsNullOrWhiteSpace(req.Name))
            {
                throw new SandboxValidationException("name is required.");
            }

            if (req.DesiredSize < 0)
            {
                throw new SandboxValidationException("desiredSize must be >= 0.");
            }

            var name = req.Name.Trim();
            if (await db.WarmPools.AnyAsync(p => p.Name == name, ct))
            {
                throw new SandboxConflictException($"Warm pool '{name}' already exists.");
            }

            AppTemplate? template = req.TemplateId.HasValue
                ? await db.Templates.Include(static t => t.Versions).FirstOrDefaultAsync(t => t.Id == req.TemplateId.Value, ct)
                : !string.IsNullOrWhiteSpace(req.TemplateSlug)
                    ? await db.Templates.Include(static t => t.Versions).FirstOrDefaultAsync(t => t.Slug == req.TemplateSlug.Trim().ToLowerInvariant(), ct)
                    : null;

            if (template == null)
            {
                throw new SandboxNotFoundException("Template not found.");
            }

            var version = !string.IsNullOrWhiteSpace(req.TemplateVersion)
                ? template.Versions.FirstOrDefault(v => string.Equals(v.Version, req.TemplateVersion.Trim(), StringComparison.OrdinalIgnoreCase))
                : template.Versions.FirstOrDefault(v => v.Id == template.CurrentVersionId)
                  ?? template.Versions.OrderByDescending(static v => v.CreatedAt).FirstOrDefault();

            if (version == null)
            {
                throw new SandboxNotFoundException("Template version not found.");
            }

            var pool = new TemplateWarmPool
            {
                Name = name,
                TemplateId = template.Id,
                TemplateVersionId = version.Id,
                DesiredSize = req.DesiredSize,
                Region = string.IsNullOrWhiteSpace(req.Region) ? null : req.Region.Trim(),
                IsEnabled = req.IsEnabled
            };

            db.WarmPools.Add(pool);
            await db.SaveChangesAsync(ct);

            var reconciled = await warmPoolService.ReconcilePoolAsync(pool.Id, ct) ?? pool;
            await audit.WriteAsync(null, caller.ActorName, caller.Role.ToString(), "warmpool.create", "TemplateWarmPool", pool.Id.ToString(), true, $"name={pool.Name}, desired={pool.DesiredSize}", ct);
            return Results.Ok(ToView(reconciled));
        });

        v1.MapPut("/warm-pools/{id:guid}", async (
            Guid id,
            HttpContext ctx,
            UpdateWarmPoolRequest req,
            ControlPlaneDbContext db,
            WarmPoolService warmPoolService,
            AuditLogService audit,
            CancellationToken ct) =>
        {
            var caller = EnsurePlatformAdmin(ctx);
            var pool = await db.WarmPools.FirstOrDefaultAsync(p => p.Id == id, ct)
                ?? throw new SandboxNotFoundException("Warm pool not found.");

            if (req.DesiredSize.HasValue)
            {
                if (req.DesiredSize.Value < 0)
                {
                    throw new SandboxValidationException("desiredSize must be >= 0.");
                }

                pool.DesiredSize = req.DesiredSize.Value;
            }

            if (req.IsEnabled.HasValue)
            {
                pool.IsEnabled = req.IsEnabled.Value;
            }

            pool.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);

            var reconciled = await warmPoolService.ReconcilePoolAsync(pool.Id, ct) ?? pool;
            await audit.WriteAsync(null, caller.ActorName, caller.Role.ToString(), "warmpool.update", "TemplateWarmPool", pool.Id.ToString(), true, $"desired={pool.DesiredSize}, enabled={pool.IsEnabled}", ct);
            return Results.Ok(ToView(reconciled));
        });

        v1.MapPost("/warm-pools/{id:guid}/reconcile", async (
            Guid id,
            HttpContext ctx,
            WarmPoolService warmPoolService,
            CancellationToken ct) =>
        {
            EnsurePlatformAdmin(ctx);
            var reconciled = await warmPoolService.ReconcilePoolAsync(id, ct)
                ?? throw new SandboxNotFoundException("Warm pool not found.");
            return Results.Ok(ToView(reconciled));
        });

        v1.MapDelete("/warm-pools/{id:guid}", async (
            Guid id,
            HttpContext ctx,
            ControlPlaneDbContext db,
            WarmPoolService warmPoolService,
            AuditLogService audit,
            CancellationToken ct) =>
        {
            var caller = EnsurePlatformAdmin(ctx);
            var pool = await db.WarmPools
                .Include(static p => p.Slots)
                .ThenInclude(static s => s.Node)
                .FirstOrDefaultAsync(p => p.Id == id, ct)
                ?? throw new SandboxNotFoundException("Warm pool not found.");

            await warmPoolService.DrainAndDeletePoolAsync(pool, ct);
            await audit.WriteAsync(null, caller.ActorName, caller.Role.ToString(), "warmpool.delete", "TemplateWarmPool", id.ToString(), true, $"name={pool.Name}", ct);
            return Results.NoContent();
        });

        return v1;
    }

    private static CallerIdentity EnsurePlatformAdmin(HttpContext ctx)
    {
        var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
        if (caller.Role != PlatformRole.PlatformAdmin)
        {
            throw new SandboxForbiddenException("PlatformAdmin role is required.");
        }

        return caller;
    }

    private static object ToView(TemplateWarmPool p) => new
    {
        p.Id,
        p.Name,
        p.TemplateId,
        TemplateSlug = p.Template?.Slug,
        p.TemplateVersionId,
        TemplateVersion = p.TemplateVersion?.Version,
        Image = p.TemplateVersion?.Image,
        p.DesiredSize,
        ReadyCount = p.Slots.Count(static s => s.Status == WarmPoolSlotStatus.Ready),
        p.Region,
        p.IsEnabled,
        p.CreatedAt,
        p.UpdatedAt,
        Slots = p.Slots.Select(static s => new
        {
            s.Id,
            s.NodeId,
            NodeName = s.Node?.Name,
            s.SandboxId,
            Status = s.Status.ToString(),
            s.CreatedAt
        }).ToList()
    };
}
