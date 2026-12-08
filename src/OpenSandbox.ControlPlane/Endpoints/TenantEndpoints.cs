using Microsoft.EntityFrameworkCore;
using OpenSandbox.Abstractions;
using OpenSandbox.ControlPlane.Contracts;
using OpenSandbox.ControlPlane.Data;
using OpenSandbox.ControlPlane.Domain;
using OpenSandbox.ControlPlane.Middleware;
using OpenSandbox.ControlPlane.Services;

namespace OpenSandbox.ControlPlane.Endpoints;

public static class TenantEndpoints
{
    public static RouteGroupBuilder MapTenantEndpoints(this RouteGroupBuilder v1)
    {
        v1.MapGet("/tenants", async (HttpContext ctx, ControlPlaneDbContext db, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            IQueryable<Tenant> query = db.Tenants;
            if (caller.Role != PlatformRole.PlatformAdmin)
            {
                query = query.Where(x => x.Id == caller.TenantId);
            }

            var tenants = await query.OrderBy(static x => x.Slug).ToListAsync(ct);
            return Results.Ok(tenants.Select(ToTenantView));
        });

        v1.MapGet("/tenants/by-slug/{slug}", async (string slug, HttpContext ctx, ControlPlaneDbContext db, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var normalized = slug.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(normalized))
            {
                throw new SandboxValidationException("slug is required.");
            }

            IQueryable<Tenant> query = db.Tenants.Where(x => x.Slug == normalized);
            if (caller.Role != PlatformRole.PlatformAdmin)
            {
                query = query.Where(x => x.Id == caller.TenantId);
            }

            var tenant = await query.FirstOrDefaultAsync(ct)
                ?? throw new SandboxNotFoundException($"Tenant slug '{normalized}' not found.");
            return Results.Ok(ToTenantView(tenant));
        });

        v1.MapPost("/tenants", async (
            HttpContext ctx,
            CreateTenantRequest req,
            ControlPlaneDbContext db,
            AuditLogService audit,
            CancellationToken ct) =>
        {
            var caller = EnsurePlatformAdmin(ctx);
            if (string.IsNullOrWhiteSpace(req.Slug) || string.IsNullOrWhiteSpace(req.Name))
            {
                throw new SandboxValidationException("slug and name are required.");
            }

            var slug = req.Slug.Trim().ToLowerInvariant();
            if (await db.Tenants.AnyAsync(x => x.Slug == slug, ct))
            {
                throw new SandboxConflictException($"Tenant slug '{slug}' already exists.");
            }

            var tenant = new Tenant
            {
                Slug = slug,
                Name = req.Name.Trim(),
                MaxConcurrentSandboxes = req.MaxConcurrentSandboxes is > 0 ? req.MaxConcurrentSandboxes.Value : 10,
                MaxTotalCpuMillis = ResourceQuantityParser.ParseCpuMillis(req.MaxTotalCpu, 8000),
                MaxTotalMemoryMiB = ResourceQuantityParser.ParseMemoryMiB(req.MaxTotalMemory, 16384),
                MaxSandboxCpuMillis = ResourceQuantityParser.ParseCpuMillis(req.MaxSandboxCpu, 4000),
                MaxSandboxMemoryMiB = ResourceQuantityParser.ParseMemoryMiB(req.MaxSandboxMemory, 8192),
                MaxTimeoutSeconds = req.MaxTimeoutSeconds is > 0 ? req.MaxTimeoutSeconds.Value : 86400,
                AllowNeverExpires = req.AllowNeverExpires ?? false,
                IdleAutoPauseMinutes = req.IdleAutoPauseMinutes is > 0 ? req.IdleAutoPauseMinutes : null
            };

            db.Tenants.Add(tenant);
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync(tenant.Id, caller.ActorName, caller.Role.ToString(), "tenant.create", "Tenant", tenant.Id.ToString(), true, $"slug={tenant.Slug}", ct);
            return Results.Ok(ToTenantView(tenant));
        });

        v1.MapPut("/tenants/{tenantId:guid}", async (
            Guid tenantId,
            HttpContext ctx,
            UpdateTenantQuotaRequest req,
            ControlPlaneDbContext db,
            AuditLogService audit,
            CancellationToken ct) =>
        {
            var caller = EnsurePlatformAdmin(ctx);
            var tenant = await db.Tenants.FirstOrDefaultAsync(x => x.Id == tenantId, ct)
                ?? throw new SandboxNotFoundException("Tenant not found.");

            if (!string.IsNullOrWhiteSpace(req.Name))
            {
                tenant.Name = req.Name.Trim();
            }

            if (req.IsEnabled.HasValue)
            {
                tenant.IsEnabled = req.IsEnabled.Value;
            }

            if (req.MaxConcurrentSandboxes is > 0)
            {
                tenant.MaxConcurrentSandboxes = req.MaxConcurrentSandboxes.Value;
            }

            if (!string.IsNullOrWhiteSpace(req.MaxTotalCpu))
            {
                tenant.MaxTotalCpuMillis = ResourceQuantityParser.ParseCpuMillis(req.MaxTotalCpu, tenant.MaxTotalCpuMillis);
            }

            if (!string.IsNullOrWhiteSpace(req.MaxTotalMemory))
            {
                tenant.MaxTotalMemoryMiB = ResourceQuantityParser.ParseMemoryMiB(req.MaxTotalMemory, tenant.MaxTotalMemoryMiB);
            }

            if (!string.IsNullOrWhiteSpace(req.MaxSandboxCpu))
            {
                tenant.MaxSandboxCpuMillis = ResourceQuantityParser.ParseCpuMillis(req.MaxSandboxCpu, tenant.MaxSandboxCpuMillis);
            }

            if (!string.IsNullOrWhiteSpace(req.MaxSandboxMemory))
            {
                tenant.MaxSandboxMemoryMiB = ResourceQuantityParser.ParseMemoryMiB(req.MaxSandboxMemory, tenant.MaxSandboxMemoryMiB);
            }

            if (req.MaxTimeoutSeconds is > 0)
            {
                tenant.MaxTimeoutSeconds = req.MaxTimeoutSeconds.Value;
            }

            if (req.AllowNeverExpires.HasValue)
            {
                tenant.AllowNeverExpires = req.AllowNeverExpires.Value;
            }

            if (req.IdleAutoPauseMinutes.HasValue)
            {
                tenant.IdleAutoPauseMinutes = req.IdleAutoPauseMinutes.Value > 0 ? req.IdleAutoPauseMinutes.Value : null;
            }

            tenant.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync(tenant.Id, caller.ActorName, caller.Role.ToString(), "tenant.update", "Tenant", tenant.Id.ToString(), true, null, ct);
            return Results.Ok(ToTenantView(tenant));
        });

        v1.MapGet("/tenants/{tenantId:guid}/api-keys", async (Guid tenantId, HttpContext ctx, ControlPlaneDbContext db, CancellationToken ct) =>
        {
            EnsureTenantAdminOrPlatformAdmin(ctx, tenantId);
            var keys = await db.ApiKeys
                .Where(x => x.TenantId == tenantId)
                .OrderByDescending(static x => x.CreatedAt)
                .Select(static k => new
                {
                    k.Id,
                    k.TenantId,
                    k.Name,
                    k.KeyPrefix,
                    Role = k.Role.ToString(),
                    k.IsRevoked,
                    k.ExpiresAt,
                    k.LastUsedAt,
                    k.CreatedAt
                })
                .ToListAsync(ct);
            return Results.Ok(keys);
        });

        v1.MapPost("/tenants/{tenantId:guid}/api-keys", async (
            Guid tenantId,
            HttpContext ctx,
            CreateApiKeyRequest req,
            ControlPlaneDbContext db,
            AuditLogService audit,
            CancellationToken ct) =>
        {
            var caller = EnsureTenantAdminOrPlatformAdmin(ctx, tenantId);
            var tenant = await db.Tenants.FirstOrDefaultAsync(x => x.Id == tenantId, ct)
                ?? throw new SandboxNotFoundException("Tenant not found.");

            if (string.IsNullOrWhiteSpace(req.Name))
            {
                throw new SandboxValidationException("name is required.");
            }

            if (!Enum.TryParse<PlatformRole>(req.Role, ignoreCase: true, out var role))
            {
                throw new SandboxValidationException($"Invalid role '{req.Role}'.");
            }

            if (role == PlatformRole.PlatformAdmin && caller.Role != PlatformRole.PlatformAdmin)
            {
                throw new SandboxForbiddenException("Only PlatformAdmin can issue PlatformAdmin API keys.");
            }

            var (rawKey, prefix, hash) = ApiKeyHelper.GenerateKey(tenant.Slug);
            var entity = new TenantApiKey
            {
                TenantId = role == PlatformRole.PlatformAdmin ? null : tenantId,
                Name = req.Name.Trim(),
                KeyPrefix = prefix,
                KeyHash = hash,
                Role = role,
                ExpiresAt = req.ExpiresAt
            };

            db.ApiKeys.Add(entity);
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync(tenantId, caller.ActorName, caller.Role.ToString(), "apikey.create", "TenantApiKey", entity.Id.ToString(), true, $"role={role}, prefix={prefix}", ct);

            return Results.Ok(new
            {
                entity.Id,
                entity.TenantId,
                entity.Name,
                entity.KeyPrefix,
                Role = entity.Role.ToString(),
                entity.ExpiresAt,
                entity.CreatedAt,
                ApiKey = rawKey
            });
        });

        v1.MapPost("/tenants/{tenantId:guid}/api-keys/{keyId:guid}/revoke", async (
            Guid tenantId,
            Guid keyId,
            HttpContext ctx,
            ControlPlaneDbContext db,
            AuditLogService audit,
            CancellationToken ct) =>
        {
            var caller = EnsureTenantAdminOrPlatformAdmin(ctx, tenantId);
            var key = await db.ApiKeys.FirstOrDefaultAsync(x => x.Id == keyId && x.TenantId == tenantId, ct)
                ?? throw new SandboxNotFoundException("API key not found.");

            key.IsRevoked = true;
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync(tenantId, caller.ActorName, caller.Role.ToString(), "apikey.revoke", "TenantApiKey", key.Id.ToString(), true, $"prefix={key.KeyPrefix}", ct);
            return Results.Ok(new { key.Id, key.IsRevoked });
        });

        v1.MapGet("/audit-logs", async (HttpContext ctx, ControlPlaneDbContext db, int? limit, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var take = Math.Clamp(limit ?? 100, 1, 500);
            IQueryable<AuditLogEntry> query = db.AuditLogs;
            if (caller.Role != PlatformRole.PlatformAdmin)
            {
                if (caller.Role != PlatformRole.TenantAdmin)
                {
                    throw new SandboxForbiddenException("Audit logs require PlatformAdmin or TenantAdmin role.");
                }

                query = query.Where(x => x.TenantId == caller.TenantId);
            }

            var items = await query.ToListAsync(ct);
            return Results.Ok(items.OrderByDescending(static x => x.Timestamp).Take(take).ToList());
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

    private static CallerIdentity EnsureTenantAdminOrPlatformAdmin(HttpContext ctx, Guid tenantId)
    {
        var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
        if (caller.Role == PlatformRole.PlatformAdmin)
        {
            return caller;
        }

        if (caller.Role == PlatformRole.TenantAdmin && caller.TenantId == tenantId)
        {
            return caller;
        }

        throw new SandboxForbiddenException("TenantAdmin or PlatformAdmin role is required for this tenant.");
    }

    private static object ToTenantView(Tenant t) => new
    {
        t.Id,
        t.Slug,
        t.Name,
        t.IsEnabled,
        Quota = new
        {
            t.MaxConcurrentSandboxes,
            MaxTotalCpu = ResourceQuantityParser.FormatCpuMillis(t.MaxTotalCpuMillis),
            MaxTotalMemory = ResourceQuantityParser.FormatMemoryMiB(t.MaxTotalMemoryMiB),
            MaxSandboxCpu = ResourceQuantityParser.FormatCpuMillis(t.MaxSandboxCpuMillis),
            MaxSandboxMemory = ResourceQuantityParser.FormatMemoryMiB(t.MaxSandboxMemoryMiB),
            t.MaxTimeoutSeconds,
            t.AllowNeverExpires,
            t.IdleAutoPauseMinutes
        },
        t.CreatedAt,
        t.UpdatedAt
    };
}
