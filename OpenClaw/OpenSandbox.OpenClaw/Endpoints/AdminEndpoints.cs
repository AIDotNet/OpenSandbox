using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenSandbox.OpenClaw.Contracts;
using OpenSandbox.OpenClaw.Data;
using OpenSandbox.OpenClaw.Domain;
using OpenSandbox.OpenClaw.Services;

namespace OpenSandbox.OpenClaw.Endpoints;

public static class AdminEndpoints
{
    public static RouteGroupBuilder MapAdminEndpoints(this RouteGroupBuilder api)
    {
        var admin = api.MapGroup("/admin").RequireAuthorization("AdminOnly");

        MapUserAdminEndpoints(admin);
        MapSandboxServerAdminEndpoints(admin);
        MapSettingsAdminEndpoints(admin);
        MapTemplateAdminEndpoints(admin);

        return api;
    }

    private static void MapUserAdminEndpoints(RouteGroupBuilder admin)
    {
        admin.MapGet("/users", async (OpenClawDbContext dbContext, CancellationToken cancellationToken) =>
            Results.Ok(await dbContext.Users
                .OrderBy(x => x.UserName)
                .Select(x => new { x.Id, x.UserName, x.DisplayName, Role = x.Role.ToString(), Status = x.Status.ToString(), x.CreatedAt })
                .ToListAsync(cancellationToken)));

        admin.MapPost("/users", async (CreateUserRequest request, OpenClawDbContext dbContext, PasswordService passwordService, CancellationToken cancellationToken) =>
        {
            if (await dbContext.Users.AnyAsync(x => x.UserName == request.UserName, cancellationToken))
            {
                return Results.BadRequest(new { message = "用户名已存在" });
            }

            var role = Enum.TryParse<UserRole>(request.Role, true, out var parsedRole) ? parsedRole : UserRole.Employee;
            var user = new AppUser { UserName = request.UserName.Trim(), DisplayName = request.DisplayName.Trim(), Role = role };
            user.PasswordHash = passwordService.HashPassword(user, request.Password);
            dbContext.Users.Add(user);
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.Ok(new { user.Id });
        });

        admin.MapPut("/users/{id:guid}", async (Guid id, UpdateUserRequest request, OpenClawDbContext dbContext, CancellationToken cancellationToken) =>
        {
            var user = await dbContext.Users.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
            if (user == null)
            {
                return Results.NotFound();
            }

            var nextRole = Enum.TryParse<UserRole>(request.Role, true, out var parsedRole) ? parsedRole : user.Role;
            var nextStatus = Enum.TryParse<UserStatus>(request.Status, true, out var parsedStatus) ? parsedStatus : user.Status;
            if (user.Role == UserRole.Admin && (nextRole != UserRole.Admin || nextStatus != UserStatus.Active))
            {
                var activeAdminCount = await dbContext.Users.CountAsync(x => x.Role == UserRole.Admin && x.Status == UserStatus.Active, cancellationToken);
                if (activeAdminCount <= 1)
                {
                    return Results.BadRequest(new { message = "至少保留一个启用中的管理员" });
                }
            }

            user.DisplayName = request.DisplayName.Trim();
            user.Role = nextRole;
            user.Status = nextStatus;
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.Ok();
        });

        admin.MapPost("/users/{id:guid}/password", async (Guid id, ResetPasswordRequest request, OpenClawDbContext dbContext, PasswordService passwordService, CancellationToken cancellationToken) =>
        {
            var user = await dbContext.Users.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
            if (user == null)
            {
                return Results.NotFound();
            }

            user.PasswordHash = passwordService.HashPassword(user, request.Password);
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.Ok();
        });

        admin.MapDelete("/users/{id:guid}", async (Guid id, ClaimsPrincipal principal, OpenClawDbContext dbContext, CancellationToken cancellationToken) =>
        {
            var currentUser = await EndpointHelpers.GetCurrentUserAsync(principal, dbContext, cancellationToken);
            var user = await dbContext.Users.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
            if (user == null)
            {
                return Results.NotFound();
            }

            if (currentUser?.Id == user.Id)
            {
                return Results.BadRequest(new { message = "不能删除当前登录账号" });
            }

            if (user.Role == UserRole.Admin)
            {
                var adminCount = await dbContext.Users.CountAsync(x => x.Role == UserRole.Admin && x.Status == UserStatus.Active, cancellationToken);
                if (adminCount <= 1)
                {
                    return Results.BadRequest(new { message = "至少保留一个启用中的管理员" });
                }
            }

            var hasDeployments = await dbContext.DeploymentInstances.AnyAsync(x => x.UserId == id, cancellationToken);
            if (hasDeployments)
            {
                return Results.BadRequest(new { message = "该用户仍有关联部署实例，不能删除" });
            }

            dbContext.Users.Remove(user);
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        });
    }

    private static void MapSandboxServerAdminEndpoints(RouteGroupBuilder admin)
    {
        admin.MapGet("/sandbox-servers", async (OpenClawDbContext dbContext, CancellationToken cancellationToken) =>
            Results.Ok(await dbContext.SandboxServers
                .OrderBy(x => x.Name)
                .Select(x => new
                {
                    x.Id,
                    x.Name,
                    x.BaseUrl,
                    x.ApiToken,
                    x.PersistentRootPath,
                    x.IsEnabled,
                    HealthStatus = x.HealthStatus.ToString(),
                    x.LastCheckedAt,
                    x.LastHealthMessage
                })
                .ToListAsync(cancellationToken)));

        admin.MapPost("/sandbox-servers", async (SandboxServerRequest request, OpenClawDbContext dbContext, CancellationToken cancellationToken) =>
        {
            var entity = new SandboxServerNode
            {
                Name = request.Name.Trim(),
                BaseUrl = request.BaseUrl.Trim().TrimEnd('/'),
                ApiToken = request.ApiToken.Trim(),
                PersistentRootPath = request.PersistentRootPath.Trim(),
                IsEnabled = request.IsEnabled
            };
            dbContext.SandboxServers.Add(entity);
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.Ok(entity);
        });

        admin.MapPut("/sandbox-servers/{id:guid}", async (Guid id, SandboxServerRequest request, OpenClawDbContext dbContext, CancellationToken cancellationToken) =>
        {
            var entity = await dbContext.SandboxServers.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
            if (entity == null)
            {
                return Results.NotFound();
            }

            entity.Name = request.Name.Trim();
            entity.BaseUrl = request.BaseUrl.Trim().TrimEnd('/');
            entity.ApiToken = request.ApiToken.Trim();
            entity.PersistentRootPath = request.PersistentRootPath.Trim();
            entity.IsEnabled = request.IsEnabled;
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.Ok(entity);
        });

        admin.MapPost("/sandbox-servers/{id:guid}/health", async (Guid id, OpenClawDbContext dbContext, OpenSandboxGateway gateway, CancellationToken cancellationToken) =>
        {
            var entity = await dbContext.SandboxServers.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
            if (entity == null)
            {
                return Results.NotFound();
            }

            try
            {
                var ok = await gateway.PingAsync(entity.BaseUrl, entity.ApiToken, cancellationToken);
                entity.HealthStatus = ok ? SandboxServerStatus.Healthy : SandboxServerStatus.Unhealthy;
                entity.LastHealthMessage = ok ? "OK" : "Ping failed";
            }
            catch (Exception ex)
            {
                entity.HealthStatus = SandboxServerStatus.Unhealthy;
                entity.LastHealthMessage = ex.Message;
            }

            entity.LastCheckedAt = DateTimeOffset.UtcNow;
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.Ok(entity);
        });

        admin.MapDelete("/sandbox-servers/{id:guid}", async (Guid id, OpenClawDbContext dbContext, CancellationToken cancellationToken) =>
        {
            var entity = await dbContext.SandboxServers.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
            if (entity == null)
            {
                return Results.NotFound();
            }

            var inUse = await dbContext.DeploymentInstances.AnyAsync(x => x.SandboxServerId == id, cancellationToken);
            if (inUse)
            {
                return Results.BadRequest(new { message = "该沙盒服务端仍有关联部署实例，不能删除" });
            }

            dbContext.SandboxServers.Remove(entity);
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        });
    }

    private static void MapSettingsAdminEndpoints(RouteGroupBuilder admin)
    {
        admin.MapGet("/settings", async (OpenClawDbContext dbContext, CancellationToken cancellationToken) =>
            Results.Ok(await dbContext.SystemSettings.FirstAsync(cancellationToken)));

        admin.MapPut("/settings", async (SystemSettingsRequest request, OpenClawDbContext dbContext, CancellationToken cancellationToken) =>
        {
            var settings = await dbContext.SystemSettings.FirstAsync(cancellationToken);
            settings.DefaultCpu = request.DefaultCpu.Trim();
            settings.DefaultMemory = request.DefaultMemory.Trim();
            settings.DefaultLogTailLines = Math.Clamp(request.DefaultLogTailLines, 10, 2000);
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.Ok(settings);
        });
    }

    private static void MapTemplateAdminEndpoints(RouteGroupBuilder admin)
    {
        admin.MapGet("/templates", async (OpenClawDbContext dbContext, CancellationToken cancellationToken) =>
        {
            var templates = await dbContext.Templates
                .Include(x => x.Versions)
                .OrderBy(x => x.Name)
                .ToListAsync(cancellationToken);

            return Results.Ok(templates.Select(x => new
            {
                x.Id,
                x.Name,
                x.Description,
                x.IsBuiltin,
                x.IsEnabled,
                x.CurrentVersionId,
                Versions = x.Versions
                    .OrderByDescending(v => v.CreatedAt)
                    .Select(v => new
                    {
                        v.Id,
                        v.Version,
                        v.Image,
                        v.ContainerPort,
                        v.ConfigMountPath,
                        v.ConfigFileName,
                        v.WorkspaceMountPath,
                        v.IsActive,
                        v.CreatedAt,
                        Command = JsonSerializer.Deserialize<List<string>>(v.CommandJson) ?? new List<string>()
                    })
                    .ToList()
            }));
        });

        admin.MapPost("/templates", async (TemplateRequest request, OpenClawDbContext dbContext, CancellationToken cancellationToken) =>
        {
            var template = new DeploymentTemplate { Name = request.Name.Trim(), Description = request.Description.Trim(), IsEnabled = request.IsEnabled };
            dbContext.Templates.Add(template);
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.Ok(template);
        });

        admin.MapPost("/templates/{id:guid}/versions", async (Guid id, TemplateVersionRequest request, OpenClawDbContext dbContext, CancellationToken cancellationToken) =>
        {
            var template = await dbContext.Templates.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
            if (template == null)
            {
                return Results.NotFound();
            }

            if (request.IsActive)
            {
                var oldVersions = await dbContext.TemplateVersions.Where(x => x.TemplateId == id && x.IsActive).ToListAsync(cancellationToken);
                foreach (var oldVersion in oldVersions)
                {
                    oldVersion.IsActive = false;
                }
            }

            var version = new DeploymentTemplateVersion
            {
                TemplateId = id,
                Version = request.Version,
                Image = request.Image,
                ContainerPort = request.ContainerPort,
                CommandJson = JsonSerializer.Serialize(request.Command),
                ConfigMountPath = request.ConfigMountPath,
                ConfigFileName = request.ConfigFileName,
                WorkspaceMountPath = request.WorkspaceMountPath,
                IsActive = request.IsActive
            };
            dbContext.TemplateVersions.Add(version);
            template.CurrentVersionId = version.Id;
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.Ok(version);
        });

        admin.MapDelete("/templates/{id:guid}", async (Guid id, OpenClawDbContext dbContext, CancellationToken cancellationToken) =>
        {
            var template = await dbContext.Templates.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
            if (template == null)
            {
                return Results.NotFound();
            }

            var inUse = await dbContext.DeploymentInstances.AnyAsync(x => x.TemplateId == id, cancellationToken);
            if (inUse)
            {
                return Results.BadRequest(new { message = "该模板仍有关联部署实例，不能删除" });
            }

            dbContext.Templates.Remove(template);
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        });
    }
}
