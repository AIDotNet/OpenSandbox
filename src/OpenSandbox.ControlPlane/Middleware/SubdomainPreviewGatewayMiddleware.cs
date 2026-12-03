using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenSandbox.Abstractions;
using OpenSandbox.ControlPlane.Data;
using OpenSandbox.ControlPlane.Domain;
using OpenSandbox.ControlPlane.Options;
using OpenSandbox.ControlPlane.Services;
using Yarp.ReverseProxy.Forwarder;

namespace OpenSandbox.ControlPlane.Middleware;

/// <summary>
/// Multi-node preview gateway that routes both wildcard subdomain requests ("{port}-{slug}.{BaseDomain}")
/// and fallback path requests ("/preview/{slug}/{port}/...") to the sandbox's hosting OpenSandbox.Server node.
/// </summary>
public sealed class SubdomainPreviewGatewayMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(
        HttpContext httpContext,
        PreviewRoutingService previewRouting,
        ControlPlaneDbContext dbContext,
        SecretProtectionService secretProtection,
        ISandboxNodeGateway nodeGateway,
        IOptions<ControlPlaneOptions> optionsAccessor,
        IHttpForwarder forwarder,
        HttpMessageInvoker httpClient,
        ForwarderRequestConfig forwarderConfig)
    {
        string instanceSlug;
        int port;
        string remainingPath;
        string cookiePath;

        if (previewRouting.TryParseSubdomainHost(httpContext.Request.Host.Host, out instanceSlug, out port))
        {
            remainingPath = httpContext.Request.Path.Value ?? "/";
            cookiePath = "/";
        }
        else if (TryParsePathPreview(httpContext.Request.Path.Value, out instanceSlug, out port, out remainingPath, out cookiePath))
        {
            if (string.IsNullOrEmpty(remainingPath)
                && (HttpMethods.IsGet(httpContext.Request.Method) || HttpMethods.IsHead(httpContext.Request.Method))
                && !(httpContext.Request.Path.Value?.EndsWith('/') ?? false))
            {
                httpContext.Response.Redirect($"{httpContext.Request.PathBase}{httpContext.Request.Path}/{httpContext.Request.QueryString}");
                return;
            }
        }
        else
        {
            await next(httpContext);
            return;
        }

        var route = await previewRouting.ResolveRouteAsync(instanceSlug, dbContext, httpContext.RequestAborted);
        if (route == null)
        {
            httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
            await httpContext.Response.WriteAsJsonAsync(new
            {
                error = new
                {
                    code = "NotFound",
                    message = $"Preview route for instance '{instanceSlug}' was not found."
                }
            });
            return;
        }

        var authorized = previewRouting.TryAuthorizePreview(httpContext, instanceSlug, port, cookiePath);
        if (!authorized)
        {
            var caller = await ApiKeyAuthMiddleware.TryAuthenticateAsync(httpContext, dbContext, optionsAccessor.Value, httpContext.RequestAborted);
            authorized = caller != null && (caller.Role == PlatformRole.PlatformAdmin || caller.TenantId == route.TenantId);
        }

        if (!authorized)
        {
            httpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await httpContext.Response.WriteAsJsonAsync(new
            {
                error = new
                {
                    code = "Unauthorized",
                    message = "Missing or invalid preview signature, cookie, or tenant API key."
                }
            });
            return;
        }

        var nodeApiToken = string.IsNullOrWhiteSpace(route.NodeApiTokenCipherText)
            ? string.Empty
            : secretProtection.UnprotectNodeToken(route.NodeApiTokenCipherText);

        // Auto-wake idle-paused or hibernated (Stopped) instances on incoming preview traffic and record activity.
        var trackedInstance = await dbContext.Instances
            .Include(static x => x.Node)
            .FirstOrDefaultAsync(x => x.Id == route.InstanceId, httpContext.RequestAborted);
        if (trackedInstance != null)
        {
            if (optionsAccessor.Value.Preview.AutoWakePausedInstances
                && string.Equals(trackedInstance.State, SandboxStateNames.Paused, StringComparison.OrdinalIgnoreCase))
            {
                var resumed = await nodeGateway.ResumeSandboxAsync(route.NodeBaseUrl, nodeApiToken, route.SandboxId, httpContext.RequestAborted);
                trackedInstance.State = resumed?.Status?.State ?? SandboxStateNames.Running;
                trackedInstance.StatusReason = "auto_woke";
                trackedInstance.StatusMessage = null;
                trackedInstance.UpdatedAt = DateTimeOffset.UtcNow;
            }
            else if (optionsAccessor.Value.Preview.AutoWakePausedInstances
                && string.Equals(trackedInstance.State, SandboxStateNames.Stopped, StringComparison.OrdinalIgnoreCase))
            {
                var node = trackedInstance.Node;
                var (cpuOvercommit, memOvercommit, _) = optionsAccessor.Value.ResolveSchedulingPolicy(trackedInstance.Pool);
                if (node == null
                    || node.HealthStatus == NodeHealthStatus.Unhealthy
                    || !NodeScheduler.HasCapacity(
                        node,
                        trackedInstance.CpuMillis,
                        trackedInstance.MemoryMiB,
                        checkSandboxSlot: true,
                        cpuOvercommit,
                        memOvercommit))
                {
                    httpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    await httpContext.Response.WriteAsJsonAsync(new
                    {
                        error = new
                        {
                            code = "InsufficientNodeCapacity",
                            message = "Hosting node does not currently have enough capacity to wake this hibernated sandbox."
                        }
                    });
                    return;
                }

                var started = await nodeGateway.StartSandboxAsync(route.NodeBaseUrl, nodeApiToken, route.SandboxId, httpContext.RequestAborted);
                trackedInstance.State = started?.Status?.State ?? SandboxStateNames.Running;
                trackedInstance.StatusReason = "auto_woke";
                trackedInstance.StatusMessage = null;
                trackedInstance.UpdatedAt = DateTimeOffset.UtcNow;

                node.ActiveSandboxes += 1;
                node.AllocatedCpuMillis += trackedInstance.CpuMillis;
                node.AllocatedMemoryMiB += trackedInstance.MemoryMiB;
            }

            trackedInstance.LastActivityAt = DateTimeOffset.UtcNow;
            await dbContext.SaveChangesAsync(httpContext.RequestAborted);
        }

        var normalizedRemaining = string.IsNullOrEmpty(remainingPath)
            ? "/"
            : remainingPath.StartsWith('/') ? remainingPath : "/" + remainingPath;

        httpContext.Request.Path = new PathString($"/v1/sandboxes/{Uri.EscapeDataString(route.SandboxId)}/proxy/{port}{normalizedRemaining}");

        var error = await forwarder.SendAsync(
            httpContext,
            route.NodeBaseUrl,
            httpClient,
            forwarderConfig,
            new NodePreviewProxyTransformer(nodeApiToken),
            httpContext.RequestAborted);

        if (error != ForwarderError.None && !httpContext.Response.HasStarted)
        {
            httpContext.Response.StatusCode = StatusCodes.Status502BadGateway;
            await httpContext.Response.WriteAsJsonAsync(new
            {
                error = new
                {
                    code = "BadGateway",
                    message = "Failed to proxy preview traffic to hosting sandbox node."
                }
            });
        }
    }

    private static bool TryParsePathPreview(
        string? rawPath,
        out string instanceSlug,
        out int port,
        out string remainingPath,
        out string cookiePath)
    {
        instanceSlug = string.Empty;
        port = 0;
        remainingPath = string.Empty;
        cookiePath = "/";

        if (string.IsNullOrWhiteSpace(rawPath) || !rawPath.StartsWith("/preview/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = rawPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 3
            || !string.Equals(segments[0], "preview", StringComparison.OrdinalIgnoreCase)
            || !int.TryParse(segments[2], out port)
            || port is < 1 or > 65535)
        {
            return false;
        }

        instanceSlug = segments[1];
        cookiePath = $"/preview/{instanceSlug}/{port}";
        remainingPath = segments.Length > 3 ? "/" + string.Join('/', segments.Skip(3)) : string.Empty;
        return true;
    }

    private sealed class NodePreviewProxyTransformer(string nodeApiToken) : HttpTransformer
    {
        public override async ValueTask TransformRequestAsync(
            HttpContext httpContext,
            HttpRequestMessage proxyRequest,
            string destinationPrefix,
            CancellationToken cancellationToken)
        {
            await base.TransformRequestAsync(httpContext, proxyRequest, destinationPrefix, cancellationToken);
            proxyRequest.Headers.Remove("OPEN-SANDBOX-API-KEY");
            proxyRequest.Headers.Remove("OPEN_SANDBOX_API_KEY");
            proxyRequest.Headers.Remove("Authorization");
            if (!string.IsNullOrWhiteSpace(nodeApiToken))
            {
                proxyRequest.Headers.TryAddWithoutValidation("OPEN-SANDBOX-API-KEY", nodeApiToken);
            }
        }
    }
}
