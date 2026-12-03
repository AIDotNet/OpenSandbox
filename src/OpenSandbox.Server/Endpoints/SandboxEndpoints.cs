using System.Text.Json;
using Microsoft.Extensions.Options;
using OpenSandbox.Abstractions.Services;
using OpenSandbox.Contracts;
using OpenSandbox.Runtime.Docker.Options;
using OpenSandbox.Server.Services;

namespace OpenSandbox.Server.Endpoints;

public static class SandboxEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public static RouteGroupBuilder MapSandboxEndpoints(this RouteGroupBuilder v1)
    {
        v1.MapGet("/ping", (IOptions<DockerRuntimeOptions> runtimeOptions) =>
            Results.Ok(new PingResponse
            {
                Host = HostTelemetryReader.TryRead(runtimeOptions.Value.Volumes.RootPath)
            }));

        v1.MapGet("/sandboxes", async (HttpContext httpContext, OpenSandboxService sandboxService, CancellationToken cancellationToken) =>
        {
            var page = RequestQueryParser.ParseInt(httpContext.Request.Query["page"].ToString(), 1);
            var pageSize = RequestQueryParser.ParseInt(httpContext.Request.Query["pageSize"].ToString(), 20);
            var states = RequestQueryParser.ParseStates(httpContext.Request.Query["states"]);
            var metadata = RequestQueryParser.ParseMetadataFilters(httpContext.Request.Query);
            var result = await sandboxService.ListAsync(page, pageSize, states, metadata, cancellationToken);
            return Results.Ok(result);
        });

        v1.MapPost("/sandboxes", async (CreateSandboxRequest request, OpenSandboxService sandboxService, CancellationToken cancellationToken) =>
        {
            var result = await sandboxService.CreateAsync(request, cancellationToken);
            return Results.Ok(result);
        });

        v1.MapGet("/sandboxes/{id}", async (string id, OpenSandboxService sandboxService, CancellationToken cancellationToken) =>
        {
            var result = await sandboxService.GetAsync(id, cancellationToken);
            return result == null ? Results.NotFound() : Results.Ok(result);
        });

        v1.MapGet("/sandboxes/{id}/stats", async (string id, OpenSandboxService sandboxService, CancellationToken cancellationToken) =>
        {
            var result = await sandboxService.GetUsageAsync(id, cancellationToken);
            return result == null ? Results.NotFound() : Results.Ok(result);
        });

        v1.MapGet("/sandboxes/{id}/logs", async (string id, HttpContext httpContext, OpenSandboxService sandboxService, CancellationToken cancellationToken) =>
        {
            var tail = RequestQueryParser.ParseInt(httpContext.Request.Query["tail"].ToString(), 200);
            var result = await sandboxService.GetLogsAsync(id, tail, cancellationToken);
            return result == null ? Results.NotFound() : Results.Ok(result);
        });

        v1.MapPost("/sandboxes/{id}/exec", async (string id, ExecuteCommandRequest request, OpenSandboxService sandboxService, CancellationToken cancellationToken) =>
        {
            var result = await sandboxService.ExecuteCommandAsync(id, request, cancellationToken);
            return result == null ? Results.NotFound() : Results.Ok(result);
        });

        v1.MapPost("/sandboxes/{id}/exec/stream", async (
            string id,
            ExecuteCommandRequest request,
            HttpContext httpContext,
            OpenSandboxService sandboxService,
            ISandboxRuntime runtime,
            CancellationToken cancellationToken) =>
        {
            var prepared = await sandboxService.PrepareCommandStreamAsync(id, request, cancellationToken);
            if (prepared == null)
            {
                httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = "text/event-stream";
            httpContext.Response.Headers.CacheControl = "no-cache";
            httpContext.Response.Headers["X-Accel-Buffering"] = "no";

            await foreach (var evt in runtime.ExecuteStreamAsync(prepared.Value.ContainerName, prepared.Value.RuntimeRequest, cancellationToken))
            {
                var payload = JsonSerializer.Serialize(new ExecuteCommandStreamEvent
                {
                    Type = evt.Type,
                    Data = evt.Data,
                    ExitCode = evt.ExitCode
                }, JsonOptions);
                await httpContext.Response.WriteAsync($"event: {evt.Type}\ndata: {payload}\n\n", cancellationToken);
                await httpContext.Response.Body.FlushAsync(cancellationToken);
            }
        });

        v1.MapDelete("/sandboxes/{id}", async (string id, OpenSandboxService sandboxService, CancellationToken cancellationToken) =>
        {
            var deleted = await sandboxService.DeleteAsync(id, cancellationToken);
            return deleted ? Results.NoContent() : Results.NotFound();
        });

        v1.MapPost("/sandboxes/{id}/pause", PauseAsync);
        v1.MapPost("/sandboxes/{id}:pause", PauseAsync);
        v1.MapPost("/sandboxes/{id}/resume", ResumeAsync);
        v1.MapPost("/sandboxes/{id}:resume", ResumeAsync);
        v1.MapPost("/sandboxes/{id}/stop", StopAsync);
        v1.MapPost("/sandboxes/{id}:stop", StopAsync);
        v1.MapPost("/sandboxes/{id}/start", StartAsync);
        v1.MapPost("/sandboxes/{id}:start", StartAsync);
        v1.MapPatch("/sandboxes/{id}/resources", UpdateResourcesAsync);
        v1.MapPost("/sandboxes/{id}/throttle", ThrottleAsync);
        v1.MapPost("/sandboxes/{id}/egress", SetEgressProxyAsync);
        v1.MapPost("/sandboxes/{id}/restart", RestartAsync);
        v1.MapPost("/sandboxes/{id}:restart", RestartAsync);
        v1.MapPost("/sandboxes/{id}/snapshot", SnapshotAsync);
        v1.MapPost("/sandboxes/{id}:snapshot", SnapshotAsync);
        v1.MapPost("/sandboxes/{id}/renew", RenewAsync);
        v1.MapPost("/sandboxes/{id}:renew", RenewAsync);
        v1.MapPost("/sandboxes/{id}/renew-expiration", RenewAsync);
        v1.MapPost("/sandboxes/{id}:renew-expiration", RenewAsync);
        v1.MapGet("/sandboxes/{id}/endpoints/{port:int}", GetEndpointAsync);
        v1.MapGet("/sandboxes/{id}/endpoint/{port:int}", GetEndpointAsync);
        v1.MapGet("/sandboxes/{id}/endpoint", GetEndpointByQueryAsync);
        v1.MapGet("/sandboxes/{id}/endpoints", GetEndpointByQueryAsync);

        return v1;
    }

    private static async Task<IResult> PauseAsync(string id, OpenSandboxService sandboxService, CancellationToken cancellationToken)
    {
        var result = await sandboxService.PauseAsync(id, cancellationToken);
        return result == null ? Results.NotFound() : Results.Ok(result);
    }

    private static async Task<IResult> ResumeAsync(string id, OpenSandboxService sandboxService, CancellationToken cancellationToken)
    {
        var result = await sandboxService.ResumeAsync(id, cancellationToken);
        return result == null ? Results.NotFound() : Results.Ok(result);
    }

    private static async Task<IResult> StopAsync(string id, HttpContext httpContext, OpenSandboxService sandboxService, CancellationToken cancellationToken)
    {
        var timeoutSeconds = RequestQueryParser.ParseInt(httpContext.Request.Query["timeoutSeconds"].ToString(), 10);
        if (httpContext.Request.ContentLength is > 0)
        {
            var body = await httpContext.Request.ReadFromJsonAsync<StopSandboxRequest>(cancellationToken);
            if (body?.TimeoutSeconds is > 0)
            {
                timeoutSeconds = body.TimeoutSeconds.Value;
            }
        }

        var result = await sandboxService.StopAsync(id, timeoutSeconds, cancellationToken);
        return result == null ? Results.NotFound() : Results.Ok(result);
    }

    private static async Task<IResult> StartAsync(string id, OpenSandboxService sandboxService, CancellationToken cancellationToken)
    {
        var result = await sandboxService.StartAsync(id, cancellationToken);
        return result == null ? Results.NotFound() : Results.Ok(result);
    }

    private static async Task<IResult> ThrottleAsync(string id, ThrottleSandboxRequest request, OpenSandboxService sandboxService, CancellationToken cancellationToken)
    {
        var result = await sandboxService.ThrottleAsync(id, request.BandwidthMbps, cancellationToken);
        return result == null ? Results.NotFound() : Results.Ok(result);
    }

    private static async Task<IResult> SetEgressProxyAsync(string id, SetEgressProxyRequest request, OpenSandboxService sandboxService, CancellationToken cancellationToken)
    {
        var result = await sandboxService.SetEgressProxyAsync(id, request.ProxyUrl, cancellationToken);
        return result == null ? Results.NotFound() : Results.Ok(result);
    }

    private static async Task<IResult> UpdateResourcesAsync(string id, UpdateSandboxResourcesRequest request, OpenSandboxService sandboxService, CancellationToken cancellationToken)
    {
        var result = await sandboxService.UpdateResourcesAsync(id, request, cancellationToken);
        return result == null ? Results.NotFound() : Results.Ok(result);
    }

    private static async Task<IResult> RestartAsync(string id, OpenSandboxService sandboxService, CancellationToken cancellationToken)
    {
        var result = await sandboxService.RestartAsync(id, cancellationToken);
        return result == null ? Results.NotFound() : Results.Ok(result);
    }

    private static async Task<IResult> SnapshotAsync(string id, CreateSandboxSnapshotRequest request, OpenSandboxService sandboxService, CancellationToken cancellationToken)
    {
        var result = await sandboxService.CreateSnapshotAsync(id, request, cancellationToken);
        return result == null ? Results.NotFound() : Results.Ok(result);
    }

    private static async Task<IResult> RenewAsync(string id, RenewSandboxExpirationRequest request, OpenSandboxService sandboxService, CancellationToken cancellationToken)
    {
        if (!DateTimeOffset.TryParse(request.ExpiresAt, out var expiresAt))
        {
            return Results.BadRequest(new { error = new { code = "InvalidArgument", message = "expiresAt is invalid." } });
        }

        var result = await sandboxService.RenewAsync(id, expiresAt, cancellationToken);
        return result == null ? Results.NotFound() : Results.Ok(result);
    }

    private static async Task<IResult> GetEndpointAsync(string id, int port, HttpContext httpContext, OpenSandboxService sandboxService, CancellationToken cancellationToken)
    {
        var useServerProxy = RequestQueryParser.GetUseServerProxy(httpContext.Request.Query);
        var result = await sandboxService.GetEndpointAsync(id, port, useServerProxy, httpContext, cancellationToken);
        return result == null ? Results.NotFound() : Results.Ok(result);
    }

    private static async Task<IResult> GetEndpointByQueryAsync(string id, HttpContext httpContext, OpenSandboxService sandboxService, CancellationToken cancellationToken)
    {
        var port = RequestQueryParser.ParseInt(httpContext.Request.Query["port"].ToString(), 0);
        if (port <= 0)
        {
            return Results.BadRequest(new { error = new { code = "InvalidArgument", message = "port must be greater than 0." } });
        }

        var useServerProxy = RequestQueryParser.GetUseServerProxy(httpContext.Request.Query);
        var result = await sandboxService.GetEndpointAsync(id, port, useServerProxy, httpContext, cancellationToken);
        return result == null ? Results.NotFound() : Results.Ok(result);
    }
}
