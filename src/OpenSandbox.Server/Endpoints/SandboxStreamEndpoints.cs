using OpenSandbox.Abstractions.Services;
using OpenSandbox.Server.Proxy;
using OpenSandbox.Server.Services;
using Yarp.ReverseProxy.Forwarder;

namespace OpenSandbox.Server.Endpoints;

public static class SandboxStreamEndpoints
{
    public static IEndpointRouteBuilder MapSandboxStreamAndProxyEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.Map("/v1/sandboxes/{id}/terminal/ws", TerminalWebSocketAsync);
        endpoints.Map("/v1/sandboxes/{id}/logs/ws", LogsWebSocketAsync);
        endpoints.Map("/v1/sandboxes/{id}/proxy/{port:int}", ForwardProxyAsync);
        endpoints.Map("/v1/sandboxes/{id}/proxy/{port:int}/{**catchall}", ForwardProxyAsync);

        return endpoints;
    }

    private static async Task<IResult> TerminalWebSocketAsync(
        string id,
        HttpContext httpContext,
        OpenSandboxService sandboxService,
        ISandboxRuntime runtime,
        CancellationToken cancellationToken)
    {
        if (!httpContext.WebSockets.IsWebSocketRequest)
        {
            return Results.BadRequest(new { error = new { code = "InvalidArgument", message = "WebSocket request is required." } });
        }

        var containerName = await sandboxService.GetTerminalContainerNameAsync(id, cancellationToken);
        if (string.IsNullOrWhiteSpace(containerName))
        {
            return Results.NotFound();
        }

        using var webSocket = await httpContext.WebSockets.AcceptWebSocketAsync();
        await runtime.RunTerminalSessionAsync(containerName, webSocket, cancellationToken);
        return Results.Empty;
    }

    private static async Task<IResult> LogsWebSocketAsync(
        string id,
        HttpContext httpContext,
        OpenSandboxService sandboxService,
        ISandboxRuntime runtime,
        CancellationToken cancellationToken)
    {
        if (!httpContext.WebSockets.IsWebSocketRequest)
        {
            return Results.BadRequest(new { error = new { code = "InvalidArgument", message = "WebSocket request is required." } });
        }

        var containerName = await sandboxService.GetLogsContainerNameAsync(id, cancellationToken);
        if (string.IsNullOrWhiteSpace(containerName))
        {
            return Results.NotFound();
        }

        using var webSocket = await httpContext.WebSockets.AcceptWebSocketAsync();
        await runtime.StreamLogsAsync(containerName, webSocket, cancellationToken);
        return Results.Empty;
    }

    private static async Task<IResult> ForwardProxyAsync(
        HttpContext httpContext,
        string id,
        int port,
        string? catchall,
        OpenSandboxService sandboxService,
        IHttpForwarder forwarder,
        HttpMessageInvoker httpClient,
        ForwarderRequestConfig forwarderRequestConfig,
        CancellationToken cancellationToken)
    {
        var destinationPrefix = await sandboxService.ResolveProxyDestinationAsync(id, port, cancellationToken);
        if (string.IsNullOrWhiteSpace(destinationPrefix))
        {
            return Results.NotFound();
        }

        var path = catchall ?? string.Empty;
        var isWebSocketUpgrade = string.Equals(httpContext.Request.Headers.Upgrade, "websocket", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(path)
            && (HttpMethods.IsGet(httpContext.Request.Method) || HttpMethods.IsHead(httpContext.Request.Method))
            && !isWebSocketUpgrade
            && !(httpContext.Request.Path.Value?.EndsWith('/') ?? false))
        {
            var redirectUrl = $"{httpContext.Request.PathBase}{httpContext.Request.Path}/{httpContext.Request.QueryString}";
            return Results.Redirect(redirectUrl);
        }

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

        httpContext.Request.Path = string.IsNullOrWhiteSpace(path) ? new PathString("/") : new PathString("/" + path);
        var error = await forwarder.SendAsync(httpContext, destinationPrefix, httpClient, forwarderRequestConfig, new SandboxProxyTransformer(id, port), cancellationToken);

        return error == ForwarderError.None
            ? Results.Empty
            : Results.Problem("Sandbox proxy failed.", statusCode: StatusCodes.Status502BadGateway);
    }
}
