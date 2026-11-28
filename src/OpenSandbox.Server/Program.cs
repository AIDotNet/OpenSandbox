using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using OpenSandbox.Server.Endpoints;
using OpenSandbox.Server.Extensions;
using OpenSandbox.Server.Middleware;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenSandboxServer(builder.Configuration);

var app = builder.Build();

app.UseMiddleware<GlobalExceptionHandlingMiddleware>();
app.UseWebSockets();
app.UseMiddleware<SubdomainProxyMiddleware>();
app.UseSwagger(c =>
{
    c.RouteTemplate = "openapi/{documentName}.json";
});
app.MapHealthChecks("/health", new HealthCheckOptions());
app.MapGet("/metrics", async (OpenSandbox.Server.Services.OpenSandboxService sandboxService, CancellationToken cancellationToken) =>
    Results.Text(await sandboxService.RenderPrometheusMetricsAsync(cancellationToken), "text/plain; version=0.0.4; charset=utf-8"));
app.UseMiddleware<ApiKeyAuthenticationMiddleware>();

var v1 = app.MapGroup("/v1");
v1.MapSandboxEndpoints();
v1.MapSandboxFileEndpoints();
v1.MapVolumeEndpoints();
app.MapSandboxStreamAndProxyEndpoints();

app.Run();
