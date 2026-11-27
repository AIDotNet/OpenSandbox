using Microsoft.Extensions.Options;
using OpenSandbox.Server.Options;
using OpenSandbox.Server.Proxy;
using OpenSandbox.Server.Services;
using Yarp.ReverseProxy.Forwarder;

namespace OpenSandbox.Server.Middleware;

/// <summary>
/// Routes wildcard subdomain preview traffic ("{port}-{sandboxId}.{SubdomainBaseDomain}") directly
/// to the target sandbox port without path-prefix rewriting, so SPA and root-relative assets work seamlessly.
/// </summary>
public sealed class SubdomainProxyMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(
        HttpContext httpContext,
        SignedProxyUrlService signedProxyUrlService,
        IOptions<OpenSandboxServerOptions> optionsAccessor,
        OpenSandboxService sandboxService,
        IHttpForwarder forwarder,
        HttpMessageInvoker httpClient,
        ForwarderRequestConfig forwarderRequestConfig)
    {
        if (!signedProxyUrlService.TryParseSubdomainHost(httpContext.Request.Host.Host, out var sandboxId, out var port))
        {
            await next(httpContext);
            return;
        }

        var options = optionsAccessor.Value;
        var authorized = signedProxyUrlService.TryAuthorizeSubdomain(httpContext, sandboxId, port)
                         || ApiKeyAuthenticationMiddleware.TryAuthorizeTokenHeaders(httpContext, options);
        if (!authorized)
        {
            httpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await httpContext.Response.WriteAsJsonAsync(new
            {
                error = new
                {
                    code = "Unauthorized",
                    message = "Missing or invalid signed proxy URL, cookie, API key, or bearer token."
                }
            });
            return;
        }

        var destinationPrefix = await sandboxService.ResolveProxyDestinationAsync(sandboxId, port, httpContext.RequestAborted);
        if (string.IsNullOrWhiteSpace(destinationPrefix))
        {
            httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
            await httpContext.Response.WriteAsJsonAsync(new
            {
                error = new
                {
                    code = "NotFound",
                    message = $"Sandbox '{sandboxId}' or port {port} is not available."
                }
            });
            return;
        }

        AppendForwardedHeaders(httpContext);
        var error = await forwarder.SendAsync(
            httpContext,
            destinationPrefix,
            httpClient,
            forwarderRequestConfig,
            new SandboxProxyTransformer(sandboxId, port, rewritePathPrefix: false),
            httpContext.RequestAborted);

        if (error != ForwarderError.None && !httpContext.Response.HasStarted)
        {
            httpContext.Response.StatusCode = StatusCodes.Status502BadGateway;
            await httpContext.Response.WriteAsJsonAsync(new
            {
                error = new
                {
                    code = "BadGateway",
                    message = "Sandbox proxy failed."
                }
            });
        }
    }

    private static void AppendForwardedHeaders(HttpContext httpContext)
    {
        if (!httpContext.Request.Headers.ContainsKey("X-Forwarded-Proto"))
        {
            httpContext.Request.Headers.Append("X-Forwarded-Proto", httpContext.Request.Scheme);
        }

        if (!httpContext.Request.Headers.ContainsKey("X-Forwarded-Host") && httpContext.Request.Host.HasValue)
        {
            httpContext.Request.Headers.Append("X-Forwarded-Host", httpContext.Request.Host.Value);
        }

        if (!httpContext.Request.Headers.ContainsKey("X-Forwarded-For") && httpContext.Connection.RemoteIpAddress != null)
        {
            httpContext.Request.Headers.Append("X-Forwarded-For", httpContext.Connection.RemoteIpAddress.ToString());
        }
    }
}
