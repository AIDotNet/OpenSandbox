using Microsoft.Extensions.FileProviders;
using OpenSandbox.OpenClaw.Endpoints;
using OpenSandbox.OpenClaw.Extensions;
using OpenSandbox.OpenClaw.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenClawServices(builder.Configuration, builder.Environment);

var app = builder.Build();

var webDistPath = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", "web", "dist"));
if (Directory.Exists(webDistPath))
{
    var fileProvider = new PhysicalFileProvider(webDistPath);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = fileProvider });
}

using (var scope = app.Services.CreateScope())
{
    var bootstrapper = scope.ServiceProvider.GetRequiredService<AdminBootstrapper>();
    await bootstrapper.InitializeAsync(CancellationToken.None);
}

app.UseWebSockets();
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.UseSwagger();
app.UseSwaggerUI();

var api = app.MapGroup("/api");
api.MapAuthEndpoints();
api.MapAdminEndpoints();
api.MapDeploymentEndpoints();
api.MapContainerFileEndpoints();
api.MapContainerAccessLinkEndpoints();
app.MapContainerWebSocketEndpoints();

if (Directory.Exists(webDistPath))
{
    app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = new PhysicalFileProvider(webDistPath) });
}

app.Run();
