using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using OpenSandbox.OpenClaw.Data;
using OpenSandbox.OpenClaw.Domain;
using OpenSandbox.OpenClaw.Services;

namespace OpenSandbox.OpenClaw.Endpoints;

public static class ContainerStreamEndpoints
{
    public static RouteGroupBuilder MapContainerAccessLinkEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/containers/{containerId}/terminal/access-link", async (string containerId, HttpContext httpContext, ClaimsPrincipal principal, OpenClawDbContext dbContext, TerminalAccessTicketService ticketService, CancellationToken cancellationToken) =>
        {
            var (user, _, error) = await EndpointHelpers.ResolveAuthorizedContainerWithServerAsync(containerId, principal, dbContext, cancellationToken);
            if (error != null)
            {
                return error;
            }

            var scheme = EndpointHelpers.GetExternalScheme(httpContext);
            var wsScheme = string.Equals(scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                ? Uri.UriSchemeWss
                : Uri.UriSchemeWs;
            var ticket = ticketService.Issue(user!.Id, containerId, TimeSpan.FromMinutes(2));
            var baseUrl = $"{wsScheme}://{httpContext.Request.Host}{httpContext.Request.PathBase}";
            return Results.Ok(new { url = $"{baseUrl}/api/terminal/{ticket}/ws" });
        }).RequireAuthorization();

        return api;
    }

    public static IEndpointRouteBuilder MapContainerWebSocketEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.Map("/api/deployments/{id:guid}/terminal/ws", async (Guid id, HttpContext httpContext, OpenClawDbContext dbContext, OpenSandboxGateway gateway, CancellationToken cancellationToken) =>
        {
            if (!httpContext.WebSockets.IsWebSocketRequest)
            {
                return Results.BadRequest();
            }

            var (_, instance, error) = await EndpointHelpers.ResolveAuthorizedDeploymentWithServerAsync(id, httpContext.User, dbContext, cancellationToken);
            if (error != null)
            {
                return error;
            }

            return await EndpointHelpers.BridgeSandboxWebSocketAsync(
                httpContext,
                gateway,
                instance!.SandboxServer!.BaseUrl,
                instance.SandboxId!,
                instance.SandboxServer.ApiToken,
                "terminal",
                cancellationToken);
        }).RequireAuthorization();

        endpoints.Map("/api/deployments/{id:guid}/logs/ws", async (Guid id, HttpContext httpContext, OpenClawDbContext dbContext, OpenSandboxGateway gateway, CancellationToken cancellationToken) =>
        {
            if (!httpContext.WebSockets.IsWebSocketRequest)
            {
                return Results.BadRequest();
            }

            var (_, instance, error) = await EndpointHelpers.ResolveAuthorizedDeploymentWithServerAsync(id, httpContext.User, dbContext, cancellationToken);
            if (error != null)
            {
                return error;
            }

            return await EndpointHelpers.BridgeSandboxWebSocketAsync(
                httpContext,
                gateway,
                instance!.SandboxServer!.BaseUrl,
                instance.SandboxId!,
                instance.SandboxServer.ApiToken,
                "logs",
                cancellationToken);
        }).RequireAuthorization();

        endpoints.Map("/api/terminal/{ticket}/ws", async (string ticket, HttpContext httpContext, OpenClawDbContext dbContext, TerminalAccessTicketService ticketService, OpenSandboxGateway gateway, CancellationToken cancellationToken) =>
        {
            if (!httpContext.WebSockets.IsWebSocketRequest)
            {
                return Results.BadRequest();
            }

            if (!ticketService.TryConsume(ticket, out var payload))
            {
                return Results.Unauthorized();
            }

            var user = await dbContext.Users.FirstOrDefaultAsync(x => x.Id == payload.UserId && x.Status == UserStatus.Active, cancellationToken);
            if (user == null)
            {
                return Results.Unauthorized();
            }

            var instance = await dbContext.DeploymentInstances
                .Include(x => x.SandboxServer)
                .FirstOrDefaultAsync(x => x.ContainerId == payload.ContainerId, cancellationToken);
            if (instance == null || instance.SandboxServer == null || !EndpointHelpers.CanAccess(user, instance) || string.IsNullOrWhiteSpace(instance.SandboxId))
            {
                return Results.NotFound();
            }

            return await EndpointHelpers.BridgeSandboxWebSocketAsync(
                httpContext,
                gateway,
                instance.SandboxServer.BaseUrl,
                instance.SandboxId,
                instance.SandboxServer.ApiToken,
                "terminal",
                cancellationToken);
        });

        endpoints.Map("/api/containers/{containerId}/terminal/ws", async (string containerId, HttpContext httpContext, OpenClawDbContext dbContext, OpenSandboxGateway gateway, CancellationToken cancellationToken) =>
        {
            if (!httpContext.WebSockets.IsWebSocketRequest)
            {
                return Results.BadRequest();
            }

            var (_, instance, error) = await EndpointHelpers.ResolveAuthorizedContainerWithServerAsync(containerId, httpContext.User, dbContext, cancellationToken);
            if (error != null)
            {
                return error;
            }

            return await EndpointHelpers.BridgeSandboxWebSocketAsync(
                httpContext,
                gateway,
                instance!.SandboxServer!.BaseUrl,
                instance.SandboxId!,
                instance.SandboxServer.ApiToken,
                "terminal",
                cancellationToken);
        }).RequireAuthorization();

        endpoints.Map("/api/containers/{containerId}/logs/ws", async (string containerId, HttpContext httpContext, OpenClawDbContext dbContext, OpenSandboxGateway gateway, CancellationToken cancellationToken) =>
        {
            if (!httpContext.WebSockets.IsWebSocketRequest)
            {
                return Results.BadRequest();
            }

            var (_, instance, error) = await EndpointHelpers.ResolveAuthorizedContainerWithServerAsync(containerId, httpContext.User, dbContext, cancellationToken);
            if (error != null)
            {
                return error;
            }

            return await EndpointHelpers.BridgeSandboxWebSocketAsync(
                httpContext,
                gateway,
                instance!.SandboxServer!.BaseUrl,
                instance.SandboxId!,
                instance.SandboxServer.ApiToken,
                "logs",
                cancellationToken);
        }).RequireAuthorization();

        return endpoints;
    }
}
