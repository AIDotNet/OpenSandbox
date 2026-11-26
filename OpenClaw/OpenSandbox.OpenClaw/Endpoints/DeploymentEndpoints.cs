using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using OpenSandbox.OpenClaw.Contracts;
using OpenSandbox.OpenClaw.Data;
using OpenSandbox.OpenClaw.Domain;
using OpenSandbox.OpenClaw.Services;

namespace OpenSandbox.OpenClaw.Endpoints;

public static class DeploymentEndpoints
{
    public static RouteGroupBuilder MapDeploymentEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/sandbox-servers", async (OpenClawDbContext dbContext, CancellationToken cancellationToken) =>
            Results.Ok(await dbContext.SandboxServers
                .Where(x => x.IsEnabled)
                .OrderBy(x => x.Name)
                .Select(x => new { x.Id, x.Name, HealthStatus = x.HealthStatus.ToString(), x.LastCheckedAt, x.LastHealthMessage })
                .ToListAsync(cancellationToken))
        ).RequireAuthorization();

        api.MapGet("/templates", async (OpenClawDbContext dbContext, CancellationToken cancellationToken) =>
            Results.Ok(await dbContext.Templates
                .Where(x => x.IsEnabled)
                .Select(x => new { x.Id, x.Name, x.Description, x.CurrentVersionId })
                .ToListAsync(cancellationToken))
        ).RequireAuthorization();

        api.MapGet("/deployments", async (ClaimsPrincipal principal, OpenClawDbContext dbContext, CancellationToken cancellationToken) =>
        {
            var user = await EndpointHelpers.GetCurrentUserAsync(principal, dbContext, cancellationToken);
            if (user == null)
            {
                return Results.Unauthorized();
            }

            var query = dbContext.DeploymentInstances.Include(x => x.SandboxServer).Include(x => x.User).AsQueryable();
            if (user.Role != UserRole.Admin)
            {
                query = query.Where(x => x.UserId == user.Id);
            }

            var items = await query.ToListAsync(cancellationToken);
            return Results.Ok(items
                .OrderByDescending(x => x.UpdatedAt)
                .Select(x => new
                {
                    x.Id,
                    x.SandboxId,
                    x.ContainerId,
                    x.ApiEndpoint,
                    x.ApiType,
                    x.Model,
                    x.CreatedAt,
                    x.UpdatedAt,
                    ServerName = x.SandboxServer!.Name,
                    UserName = x.User!.UserName
                }));
        }).RequireAuthorization();

        api.MapPost("/deployments", async (ClaimsPrincipal principal, DeployRequest request, OpenClawDbContext dbContext, DeploymentService deploymentService, CancellationToken cancellationToken) =>
        {
            var user = await EndpointHelpers.GetCurrentUserAsync(principal, dbContext, cancellationToken);
            if (user == null)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await deploymentService.UpsertDeploymentAsync(user.Id, request, cancellationToken));
        }).RequireAuthorization();

        api.MapGet("/deployments/{id:guid}", async (Guid id, ClaimsPrincipal principal, OpenClawDbContext dbContext, DeploymentService deploymentService, CancellationToken cancellationToken) =>
        {
            var user = await EndpointHelpers.GetCurrentUserAsync(principal, dbContext, cancellationToken);
            if (user == null)
            {
                return Results.Unauthorized();
            }

            var instance = await dbContext.DeploymentInstances.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
            if (instance == null || !EndpointHelpers.CanAccess(user, instance))
            {
                return Results.NotFound();
            }

            var detail = await deploymentService.GetDeploymentDetailAsync(id, cancellationToken);
            return detail == null ? Results.NotFound() : Results.Ok(detail);
        }).RequireAuthorization();

        api.MapGet("/containers/{containerId}", async (string containerId, ClaimsPrincipal principal, OpenClawDbContext dbContext, DeploymentService deploymentService, CancellationToken cancellationToken) =>
        {
            var user = await EndpointHelpers.GetCurrentUserAsync(principal, dbContext, cancellationToken);
            if (user == null)
            {
                return Results.Unauthorized();
            }

            var instance = await dbContext.DeploymentInstances.FirstOrDefaultAsync(x => x.ContainerId == containerId, cancellationToken);
            if (instance == null || !EndpointHelpers.CanAccess(user, instance))
            {
                return Results.NotFound();
            }

            var detail = await deploymentService.GetDeploymentDetailAsync(instance.Id, cancellationToken);
            return detail == null ? Results.NotFound() : Results.Ok(detail);
        }).RequireAuthorization();

        api.MapDelete("/deployments/{id:guid}", async (Guid id, ClaimsPrincipal principal, OpenClawDbContext dbContext, DeploymentService deploymentService, CancellationToken cancellationToken) =>
        {
            var user = await EndpointHelpers.GetCurrentUserAsync(principal, dbContext, cancellationToken);
            if (user == null)
            {
                return Results.Unauthorized();
            }

            var instance = await dbContext.DeploymentInstances.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
            if (instance == null || !EndpointHelpers.CanAccess(user, instance))
            {
                return Results.NotFound();
            }

            var deleted = await deploymentService.DeleteDeploymentAsync(id, cancellationToken);
            return deleted ? Results.NoContent() : Results.NotFound();
        }).RequireAuthorization();

        api.MapGet("/deployments/{id:guid}/logs", async (Guid id, ClaimsPrincipal principal, OpenClawDbContext dbContext, OpenSandboxGateway gateway, CancellationToken cancellationToken, int? tail) =>
        {
            var (_, instance, error) = await EndpointHelpers.ResolveAuthorizedDeploymentWithServerAsync(id, principal, dbContext, cancellationToken);
            if (error != null)
            {
                return error;
            }

            var settings = await dbContext.SystemSettings.FirstAsync(cancellationToken);
            var result = await gateway.GetLogsAsync(instance!.SandboxServer!.BaseUrl, instance.SandboxServer.ApiToken, instance.SandboxId!, tail ?? settings.DefaultLogTailLines, cancellationToken);
            return result == null ? Results.NotFound() : Results.Ok(result);
        }).RequireAuthorization();

        api.MapGet("/containers/{containerId}/logs", async (string containerId, ClaimsPrincipal principal, OpenClawDbContext dbContext, OpenSandboxGateway gateway, CancellationToken cancellationToken, int? tail) =>
        {
            var (_, instance, error) = await EndpointHelpers.ResolveAuthorizedContainerWithServerAsync(containerId, principal, dbContext, cancellationToken);
            if (error != null)
            {
                return error;
            }

            var settings = await dbContext.SystemSettings.FirstAsync(cancellationToken);
            var result = await gateway.GetLogsAsync(instance!.SandboxServer!.BaseUrl, instance.SandboxServer.ApiToken, instance.SandboxId!, tail ?? settings.DefaultLogTailLines, cancellationToken);
            return result == null ? Results.NotFound() : Results.Ok(result);
        }).RequireAuthorization();

        return api;
    }
}
