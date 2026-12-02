using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.FileProviders;
using OpenSandbox.ControlPlane.Endpoints;
using OpenSandbox.ControlPlane.Extensions;
using OpenSandbox.ControlPlane.Middleware;
using OpenSandbox.ControlPlane.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenSandboxControlPlane(builder.Configuration, builder.Environment);

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var bootstrapper = scope.ServiceProvider.GetRequiredService<ControlPlaneBootstrapper>();
    await bootstrapper.InitializeAsync(CancellationToken.None);
}

var webDistPath = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", "..", "web", "dist"));
if (!Directory.Exists(webDistPath))
{
    webDistPath = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "wwwroot"));
}

app.UseMiddleware<ControlPlaneExceptionMiddleware>();
app.UseWebSockets();
app.UseMiddleware<SubdomainPreviewGatewayMiddleware>();

if (Directory.Exists(webDistPath))
{
    var fileProvider = new PhysicalFileProvider(webDistPath);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = fileProvider });
}

app.UseSwagger(c =>
{
    c.RouteTemplate = "openapi/{documentName}.json";
});
app.MapHealthChecks("/health", new HealthCheckOptions());
app.MapGet("/metrics", async (ControlPlaneMetricsService metricsService, CancellationToken ct) =>
    Results.Text(await metricsService.RenderPrometheusMetricsAsync(ct), "text/plain; version=0.0.4; charset=utf-8"));
app.UseMiddleware<ApiKeyAuthMiddleware>();

var v1 = app.MapGroup("/api/v1");
v1.MapNodeEndpoints();
v1.MapTenantEndpoints();
v1.MapTemplateEndpoints();
v1.MapWarmPoolEndpoints();
v1.MapVolumeEndpoints();
v1.MapInstanceEndpoints();

if (Directory.Exists(webDistPath))
{
    var fallbackProvider = new PhysicalFileProvider(webDistPath);
    app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = fallbackProvider });
}

app.Run();
