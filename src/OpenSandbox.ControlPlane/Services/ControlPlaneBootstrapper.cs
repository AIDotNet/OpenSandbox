using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenSandbox.ControlPlane.Contracts;
using OpenSandbox.ControlPlane.Data;
using OpenSandbox.ControlPlane.Domain;
using OpenSandbox.ControlPlane.Options;

namespace OpenSandbox.ControlPlane.Services;

public sealed class ControlPlaneBootstrapper(
    ControlPlaneDbContext dbContext,
    IOptions<ControlPlaneOptions> optionsAccessor,
    ILogger<ControlPlaneBootstrapper> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await dbContext.Database.EnsureCreatedAsync(cancellationToken);

        // Seed default tenant if none exists
        if (!await dbContext.Tenants.AnyAsync(cancellationToken))
        {
            dbContext.Tenants.Add(new Tenant
            {
                Slug = "default",
                Name = "Default Workspace Tenant",
                IsEnabled = true,
                MaxConcurrentSandboxes = 20,
                MaxTotalCpuMillis = 16000,
                MaxTotalMemoryMiB = 32768,
                MaxSandboxCpuMillis = 4000,
                MaxSandboxMemoryMiB = 8192,
                MaxTimeoutSeconds = 86400,
                AllowNeverExpires = true
            });
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        // Seed bootstrap PlatformAdmin API key if none exists
        if (!await dbContext.ApiKeys.AnyAsync(static x => x.Role == PlatformRole.PlatformAdmin && !x.IsRevoked, cancellationToken))
        {
            var configuredKey = optionsAccessor.Value.BootstrapAdminApiKey?.Trim();
            string rawKey;
            string prefix;
            string hash;

            if (!string.IsNullOrWhiteSpace(configuredKey))
            {
                rawKey = configuredKey;
                prefix = ApiKeyHelper.ExtractPrefix(configuredKey);
                hash = ApiKeyHelper.ComputeHash(configuredKey);
            }
            else
            {
                (rawKey, prefix, hash) = ApiKeyHelper.GenerateKey("admin");
                logger.LogWarning("Generated bootstrap PlatformAdmin API key (save it now, shown once): {ApiKey}", rawKey);
            }

            dbContext.ApiKeys.Add(new TenantApiKey
            {
                TenantId = null,
                Name = "bootstrap-platform-admin",
                KeyPrefix = prefix,
                KeyHash = hash,
                Role = PlatformRole.PlatformAdmin
            });
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        // Seed a generic web app template if no templates exist
        if (!await dbContext.Templates.AnyAsync(cancellationToken))
        {
            var template = new AppTemplate
            {
                TenantId = null,
                Slug = "nginx-static-web",
                Name = "Nginx Static Web App",
                Description = "Lightweight generic web workspace with templated welcome page and automatic preview routing.",
                IsEnabled = true
            };

            var version = new AppTemplateVersion
            {
                TemplateId = template.Id,
                Version = "v1",
                Image = "nginx:alpine",
                DefaultCpu = "500m",
                DefaultMemory = "256Mi",
                DefaultTimeoutSeconds = 3600,
                NetworkPolicyAction = "Allow",
                PortsJson = JsonSerializer.Serialize(new[]
                {
                    new TemplatePortSpec { Name = "web", Port = 80, Protocol = "http", PublicPreview = true }
                }, JsonOptions),
                ParametersJson = JsonSerializer.Serialize(new[]
                {
                    new TemplateParameterSpec
                    {
                        Name = "APP_TITLE",
                        Label = "Application Title",
                        Required = false,
                        DefaultValue = "OpenSandbox Hosted App"
                    }
                }, JsonOptions),
                FileTemplatesJson = JsonSerializer.Serialize(new[]
                {
                    new TemplateFileSpec
                    {
                        Path = "/usr/share/nginx/html/index.html",
                        ContentTemplate = "<!doctype html><html><body><h1>{{APP_TITLE}}</h1><p>Instance: {{INSTANCE_SLUG}}</p></body></html>"
                    }
                }, JsonOptions),
                WorkspaceMountPath = "/usr/share/nginx/html"
            };

            template.CurrentVersionId = version.Id;
            template.Versions.Add(version);
            dbContext.Templates.Add(template);
            await dbContext.SaveChangesAsync(cancellationToken);
        }
    }
}
