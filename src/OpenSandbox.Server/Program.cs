using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using OpenSandbox.Server.Endpoints;
using OpenSandbox.Server.Extensions;
using OpenSandbox.Server.Middleware;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenSandboxServer(builder.Configuration);

var app = builder.Build();

app.UseWebSockets();
app.UseSwagger(c =>
{
    c.RouteTemplate = "openapi/{documentName}.json";
});
app.MapHealthChecks("/health", new HealthCheckOptions());
app.UseMiddleware<ApiKeyAuthenticationMiddleware>();

var v1 = app.MapGroup("/v1");
v1.MapSandboxEndpoints();
v1.MapSandboxFileEndpoints();
app.MapSandboxStreamAndProxyEndpoints();

app.Run();
