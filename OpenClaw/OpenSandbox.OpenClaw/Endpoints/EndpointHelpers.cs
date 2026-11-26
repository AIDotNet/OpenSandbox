using System.Net.WebSockets;
using System.Reflection;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using OpenSandbox.OpenClaw.Data;
using OpenSandbox.OpenClaw.Domain;
using OpenSandbox.OpenClaw.Services;

namespace OpenSandbox.OpenClaw.Endpoints;

internal static class EndpointHelpers
{
    public static async Task<AppUser?> GetCurrentUserAsync(
        ClaimsPrincipal principal,
        OpenClawDbContext dbContext,
        CancellationToken cancellationToken)
    {
        var idValue = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(idValue, out var userId))
        {
            return null;
        }

        return await dbContext.Users.FirstOrDefaultAsync(x => x.Id == userId && x.Status == UserStatus.Active, cancellationToken);
    }

    public static bool CanAccess(AppUser user, DeploymentInstance instance)
    {
        return user.Role == UserRole.Admin || instance.UserId == user.Id;
    }

    public static async Task<(AppUser? User, DeploymentInstance? Instance, IResult? Error)> ResolveAuthorizedDeploymentWithServerAsync(
        Guid deploymentId,
        ClaimsPrincipal principal,
        OpenClawDbContext dbContext,
        CancellationToken cancellationToken)
    {
        var user = await GetCurrentUserAsync(principal, dbContext, cancellationToken);
        if (user == null)
        {
            return (null, null, Results.Unauthorized());
        }

        var instance = await dbContext.DeploymentInstances
            .Include(x => x.SandboxServer)
            .FirstOrDefaultAsync(x => x.Id == deploymentId, cancellationToken);
        if (instance == null || instance.SandboxServer == null || !CanAccess(user, instance) || string.IsNullOrWhiteSpace(instance.SandboxId))
        {
            return (user, null, Results.NotFound());
        }

        return (user, instance, null);
    }

    public static async Task<(AppUser? User, DeploymentInstance? Instance, IResult? Error)> ResolveAuthorizedContainerWithServerAsync(
        string containerId,
        ClaimsPrincipal principal,
        OpenClawDbContext dbContext,
        CancellationToken cancellationToken)
    {
        var user = await GetCurrentUserAsync(principal, dbContext, cancellationToken);
        if (user == null)
        {
            return (null, null, Results.Unauthorized());
        }

        var instance = await dbContext.DeploymentInstances
            .Include(x => x.SandboxServer)
            .FirstOrDefaultAsync(x => x.ContainerId == containerId, cancellationToken);
        if (instance == null || instance.SandboxServer == null || !CanAccess(user, instance) || string.IsNullOrWhiteSpace(instance.SandboxId))
        {
            return (user, null, Results.NotFound());
        }

        return (user, instance, null);
    }

    public static async Task<IResult> BridgeSandboxWebSocketAsync(
        HttpContext httpContext,
        OpenSandboxGateway gateway,
        string baseUrl,
        string sandboxId,
        string token,
        string streamType,
        CancellationToken cancellationToken)
    {
        try
        {
            var uri = BuildSandboxWebSocketUri(baseUrl, sandboxId, streamType);
            using var upstream = await gateway.ConnectWebSocketAsync(uri, token, cancellationToken);
            using var clientSocket = await httpContext.WebSockets.AcceptWebSocketAsync();
            await gateway.BridgeWebSocketAsync(upstream, clientSocket, cancellationToken);
            return Results.Empty;
        }
        catch (WebSocketException ex) when (ex.Message.Contains("status code '404'", StringComparison.Ordinal))
        {
            return Results.NotFound();
        }
        catch (WebSocketException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway, title: "上游 WebSocket 握手失败");
        }
    }

    public static Uri BuildSandboxWebSocketUri(string baseUrl, string sandboxId, string streamType)
    {
        var normalizedBaseUrl = baseUrl.Trim().TrimEnd('/');
        var apiBaseUrl = normalizedBaseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? normalizedBaseUrl
            : $"{normalizedBaseUrl}/v1";
        var uri = new Uri($"{apiBaseUrl}/sandboxes/{Uri.EscapeDataString(sandboxId)}/{streamType}/ws");
        var builder = new UriBuilder(uri)
        {
            Scheme = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                ? Uri.UriSchemeWss
                : Uri.UriSchemeWs
        };
        return builder.Uri;
    }

    public static string GetExternalScheme(HttpContext httpContext)
    {
        if (httpContext.Request.Headers.TryGetValue("X-Forwarded-Proto", out var values))
        {
            var forwarded = values.ToString()
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(forwarded))
            {
                return forwarded;
            }
        }

        return httpContext.Request.Scheme;
    }

    public static string GetApplicationVersion()
    {
        var assembly = typeof(PasswordService).Assembly;
        var informationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informationalVersion))
        {
            return informationalVersion.Split('+')[0];
        }

        return assembly.GetName().Version?.ToString() ?? "dev";
    }
}
