using System.Net;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenSandbox.ControlPlane.Data;
using OpenSandbox.ControlPlane.Options;
using OpenSandbox.ControlPlane.Services;
using Yarp.ReverseProxy.Forwarder;

namespace OpenSandbox.ControlPlane.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddOpenSandboxControlPlane(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        var section = configuration.GetSection(ControlPlaneOptions.SectionName);
        services.Configure<ControlPlaneOptions>(section);

        var options = section.Get<ControlPlaneOptions>() ?? new ControlPlaneOptions();
        var provider = (options.DatabaseProvider ?? "Sqlite").Trim();

        string keysDir;
        if (string.Equals(provider, "PostgreSQL", StringComparison.OrdinalIgnoreCase)
            || string.Equals(provider, "Postgres", StringComparison.OrdinalIgnoreCase)
            || string.Equals(provider, "Npgsql", StringComparison.OrdinalIgnoreCase))
        {
            var connString = options.ConnectionString
                ?? throw new InvalidOperationException("ControlPlane:ConnectionString is required when DatabaseProvider is PostgreSQL.");
            services.AddDbContext<ControlPlaneDbContext>(db => db.UseNpgsql(connString));
            keysDir = Path.Combine(environment.ContentRootPath, "data", "keys");
        }
        else
        {
            var configuredDbPath = string.IsNullOrWhiteSpace(options.DatabasePath) ? "data/controlplane.db" : options.DatabasePath;
            var dbPath = Path.IsPathRooted(configuredDbPath)
                ? configuredDbPath
                : Path.Combine(environment.ContentRootPath, configuredDbPath);
            var dbDir = Path.GetDirectoryName(dbPath);
            if (!string.IsNullOrWhiteSpace(dbDir))
            {
                Directory.CreateDirectory(dbDir);
            }

            var connString = string.IsNullOrWhiteSpace(options.ConnectionString)
                ? $"Data Source={dbPath}"
                : options.ConnectionString;
            services.AddDbContext<ControlPlaneDbContext>(db => db.UseSqlite(connString));
            keysDir = Path.Combine(dbDir ?? environment.ContentRootPath, "keys");
        }

        Directory.CreateDirectory(keysDir);
        services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(keysDir));

        if (options.Oidc.Enabled)
        {
            services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(jwt =>
                {
                    jwt.RequireHttpsMetadata = options.Oidc.RequireHttpsMetadata;
                    if (!string.IsNullOrWhiteSpace(options.Oidc.Authority))
                    {
                        jwt.Authority = options.Oidc.Authority;
                    }

                    if (!string.IsNullOrWhiteSpace(options.Oidc.Audience))
                    {
                        jwt.Audience = options.Oidc.Audience;
                    }

                    if (!string.IsNullOrWhiteSpace(options.Oidc.SymmetricSigningKey))
                    {
                        var keyBytes = Encoding.UTF8.GetBytes(options.Oidc.SymmetricSigningKey);
                        jwt.TokenValidationParameters = new TokenValidationParameters
                        {
                            ValidateIssuerSigningKey = true,
                            IssuerSigningKey = new SymmetricSecurityKey(keyBytes),
                            ValidateIssuer = !string.IsNullOrWhiteSpace(options.Oidc.ValidIssuer),
                            ValidIssuer = options.Oidc.ValidIssuer,
                            ValidateAudience = !string.IsNullOrWhiteSpace(options.Oidc.Audience),
                            ValidAudience = options.Oidc.Audience,
                            ValidateLifetime = true
                        };
                    }

                    jwt.Events = new JwtBearerEvents
                    {
                        OnMessageReceived = ctx =>
                        {
                            if (ctx.HttpContext.WebSockets.IsWebSocketRequest
                                && string.IsNullOrEmpty(ctx.Token)
                                && ctx.Request.Query.TryGetValue("access_token", out var accessToken))
                            {
                                ctx.Token = accessToken.ToString().Trim();
                            }

                            return Task.CompletedTask;
                        }
                    };
                });
        }

        services.AddHttpClient(HttpSandboxNodeGateway.HttpClientName, client =>
        {
            // Volume S3 push/pull during hibernate, cold-wake, or resize-migration can transfer multi-GB snapshots over bandwidth-limited nodes.
            client.Timeout = TimeSpan.FromMinutes(15);
        });
        services.AddSingleton<SecretProtectionService>();
        services.AddSingleton<NodeTelemetryRegistry>();
        services.AddSingleton<NodeScheduler>();
        services.AddSingleton<PreviewRoutingService>();
        services.AddScoped<ISandboxNodeGateway, HttpSandboxNodeGateway>();
        services.AddScoped<AuditLogService>();
        services.AddScoped<ControlPlaneMetricsService>();
        services.AddScoped<WarmPoolService>();
        services.AddScoped<InstanceOrchestrationService>();
        services.AddScoped<ControlPlaneBootstrapper>();
        services.AddHostedService<NodeHealthBackgroundService>();
        services.AddHostedService<InstanceLifecycleBackgroundService>();
        services.AddHostedService<WarmPoolBackgroundService>();

        services.AddHealthChecks();
        services.AddHttpForwarder();
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(c =>
        {
            c.SwaggerDoc("v1", new Microsoft.OpenApi.OpenApiInfo
            {
                Title = "OpenSandbox Control Plane",
                Version = "v1"
            });
        });

        services.AddSingleton(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<ControlPlaneOptions>>().Value;
            return new ForwarderRequestConfig
            {
                ActivityTimeout = TimeSpan.FromMinutes(Math.Max(1, opts.Preview.ActivityTimeoutMinutes)),
                AllowResponseBuffering = false
            };
        });

        services.AddSingleton<HttpMessageInvoker>(_ =>
        {
            var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                UseCookies = false,
                EnableMultipleHttp2Connections = true
            };
            return new HttpMessageInvoker(handler, disposeHandler: true);
        });

        return services;
    }
}
