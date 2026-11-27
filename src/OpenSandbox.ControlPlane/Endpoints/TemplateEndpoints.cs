using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenSandbox.Abstractions;
using OpenSandbox.ControlPlane.Contracts;
using OpenSandbox.ControlPlane.Data;
using OpenSandbox.ControlPlane.Domain;
using OpenSandbox.ControlPlane.Middleware;
using OpenSandbox.ControlPlane.Services;

namespace OpenSandbox.ControlPlane.Endpoints;

public static class TemplateEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static RouteGroupBuilder MapTemplateEndpoints(this RouteGroupBuilder v1)
    {
        v1.MapGet("/templates", async (HttpContext ctx, ControlPlaneDbContext db, CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            IQueryable<AppTemplate> query = db.Templates.Include(static x => x.Versions);
            if (caller.Role != PlatformRole.PlatformAdmin)
            {
                query = query.Where(x => x.IsEnabled && (x.TenantId == null || x.TenantId == caller.TenantId));
            }

            var items = await query.OrderBy(static x => x.Slug).ToListAsync(ct);
            return Results.Ok(items.Select(ToTemplateView));
        });

        v1.MapPost("/templates", async (
            HttpContext ctx,
            CreateTemplateRequest req,
            ControlPlaneDbContext db,
            AuditLogService audit,
            CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            Guid? targetTenantId;
            if (caller.Role == PlatformRole.PlatformAdmin)
            {
                targetTenantId = req.TenantId;
            }
            else if (caller.Role == PlatformRole.TenantAdmin && caller.TenantId.HasValue)
            {
                if (req.TenantId.HasValue && req.TenantId.Value != caller.TenantId.Value)
                {
                    throw new SandboxForbiddenException("Cannot create template in another tenant.");
                }

                targetTenantId = caller.TenantId.Value;
            }
            else
            {
                throw new SandboxForbiddenException("Creating templates requires PlatformAdmin or TenantAdmin role.");
            }

            if (string.IsNullOrWhiteSpace(req.Slug) || string.IsNullOrWhiteSpace(req.Name))
            {
                throw new SandboxValidationException("slug and name are required.");
            }

            var slug = req.Slug.Trim().ToLowerInvariant();
            if (await db.Templates.AnyAsync(x => x.TenantId == targetTenantId && x.Slug == slug, ct))
            {
                throw new SandboxConflictException($"Template slug '{slug}' already exists in this scope.");
            }

            var template = new AppTemplate
            {
                TenantId = targetTenantId,
                Slug = slug,
                Name = req.Name.Trim(),
                Description = req.Description?.Trim() ?? string.Empty,
                IsEnabled = req.IsEnabled
            };

            db.Templates.Add(template);
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync(targetTenantId, caller.ActorName, caller.Role.ToString(), "template.create", "AppTemplate", template.Id.ToString(), true, $"slug={slug}", ct);
            return Results.Ok(ToTemplateView(template));
        });

        v1.MapPost("/templates/{templateId:guid}/versions", async (
            Guid templateId,
            HttpContext ctx,
            CreateTemplateVersionRequest req,
            ControlPlaneDbContext db,
            AuditLogService audit,
            CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var template = await db.Templates.Include(static x => x.Versions).FirstOrDefaultAsync(x => x.Id == templateId, ct)
                ?? throw new SandboxNotFoundException("Template not found.");

            EnsureCanManageTemplate(caller, template);

            if (string.IsNullOrWhiteSpace(req.Version) || string.IsNullOrWhiteSpace(req.Image))
            {
                throw new SandboxValidationException("version and image are required.");
            }

            var versionName = req.Version.Trim();
            if (template.Versions.Any(v => string.Equals(v.Version, versionName, StringComparison.OrdinalIgnoreCase)))
            {
                throw new SandboxConflictException($"Version '{versionName}' already exists for template '{template.Slug}'.");
            }

            // Validate resource quantities eagerly
            _ = ResourceQuantityParser.ParseCpuMillis(req.DefaultCpu, 500);
            _ = ResourceQuantityParser.ParseMemoryMiB(req.DefaultMemory, 512);

            var version = new AppTemplateVersion
            {
                TemplateId = template.Id,
                Version = versionName,
                Image = req.Image.Trim(),
                EntrypointJson = JsonSerializer.Serialize(req.Entrypoint ?? [], JsonOptions),
                DefaultCpu = string.IsNullOrWhiteSpace(req.DefaultCpu) ? "500m" : req.DefaultCpu.Trim(),
                DefaultMemory = string.IsNullOrWhiteSpace(req.DefaultMemory) ? "512Mi" : req.DefaultMemory.Trim(),
                DefaultTimeoutSeconds = req.DefaultTimeoutSeconds is > 0 ? req.DefaultTimeoutSeconds.Value : 3600,
                AllowNeverExpires = req.AllowNeverExpires,
                NetworkPolicyAction = string.IsNullOrWhiteSpace(req.NetworkPolicyAction) ? "Allow" : req.NetworkPolicyAction.Trim(),
                NodeSelectorJson = JsonSerializer.Serialize(req.NodeSelector ?? new Dictionary<string, string>(), JsonOptions),
                PortsJson = JsonSerializer.Serialize(req.Ports ?? [], JsonOptions),
                ParametersJson = JsonSerializer.Serialize(req.Parameters ?? [], JsonOptions),
                EnvTemplatesJson = JsonSerializer.Serialize(req.EnvTemplates ?? new Dictionary<string, string>(), JsonOptions),
                FileTemplatesJson = JsonSerializer.Serialize(req.FileTemplates ?? [], JsonOptions),
                WorkspaceMountPath = string.IsNullOrWhiteSpace(req.WorkspaceMountPath) ? null : req.WorkspaceMountPath.Trim()
            };

            db.TemplateVersions.Add(version);
            if (req.SetAsCurrent || template.CurrentVersionId == null)
            {
                template.CurrentVersionId = version.Id;
            }

            template.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync(template.TenantId, caller.ActorName, caller.Role.ToString(), "template.version.create", "AppTemplateVersion", version.Id.ToString(), true, $"template={template.Slug}, version={version.Version}", ct);

            return Results.Ok(ToVersionView(version));
        });

        v1.MapDelete("/templates/{templateId:guid}", async (
            Guid templateId,
            HttpContext ctx,
            ControlPlaneDbContext db,
            AuditLogService audit,
            CancellationToken ct) =>
        {
            var caller = ApiKeyAuthMiddleware.GetRequiredCaller(ctx);
            var template = await db.Templates.FirstOrDefaultAsync(x => x.Id == templateId, ct)
                ?? throw new SandboxNotFoundException("Template not found.");

            EnsureCanManageTemplate(caller, template);

            if (await db.Instances.AnyAsync(x => x.TemplateId == templateId, ct))
            {
                throw new SandboxConflictException("Template is still referenced by active sandbox instances.");
            }

            db.Templates.Remove(template);
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync(template.TenantId, caller.ActorName, caller.Role.ToString(), "template.delete", "AppTemplate", templateId.ToString(), true, $"slug={template.Slug}", ct);
            return Results.NoContent();
        });

        return v1;
    }

    private static void EnsureCanManageTemplate(CallerIdentity caller, AppTemplate template)
    {
        if (caller.Role == PlatformRole.PlatformAdmin)
        {
            return;
        }

        if (caller.Role == PlatformRole.TenantAdmin && template.TenantId.HasValue && template.TenantId == caller.TenantId)
        {
            return;
        }

        throw new SandboxForbiddenException("Insufficient permissions to manage this template.");
    }

    private static object ToTemplateView(AppTemplate t) => new
    {
        t.Id,
        t.TenantId,
        IsGlobal = t.TenantId == null,
        t.Slug,
        t.Name,
        t.Description,
        t.IsEnabled,
        t.CurrentVersionId,
        t.CreatedAt,
        t.UpdatedAt,
        Versions = t.Versions.OrderByDescending(static v => v.CreatedAt).Select(ToVersionView).ToList()
    };

    private static object ToVersionView(AppTemplateVersion v) => new
    {
        v.Id,
        v.Version,
        v.Image,
        Entrypoint = JsonSerializer.Deserialize<List<string>>(v.EntrypointJson, JsonOptions) ?? [],
        v.DefaultCpu,
        v.DefaultMemory,
        v.DefaultTimeoutSeconds,
        v.AllowNeverExpires,
        v.NetworkPolicyAction,
        NodeSelector = JsonSerializer.Deserialize<Dictionary<string, string>>(v.NodeSelectorJson, JsonOptions) ?? [],
        Ports = JsonSerializer.Deserialize<List<TemplatePortSpec>>(v.PortsJson, JsonOptions) ?? [],
        Parameters = JsonSerializer.Deserialize<List<TemplateParameterSpec>>(v.ParametersJson, JsonOptions) ?? [],
        EnvTemplates = JsonSerializer.Deserialize<Dictionary<string, string>>(v.EnvTemplatesJson, JsonOptions) ?? [],
        FileTemplates = JsonSerializer.Deserialize<List<TemplateFileSpec>>(v.FileTemplatesJson, JsonOptions) ?? [],
        v.WorkspaceMountPath,
        v.CreatedAt
    };
}
