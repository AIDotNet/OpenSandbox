using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using OpenSandbox.OpenClaw.Data;
using OpenSandbox.OpenClaw.Domain;
using OpenSandbox.OpenClaw.Options;
using OpenSandbox.OpenClaw.Services;

namespace OpenSandbox.OpenClaw.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddOpenClawServices(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        services.Configure<OpenClawOptions>(configuration.GetSection(OpenClawOptions.SectionName));
        services.Configure<AdminBootstrapOptions>(configuration.GetSection(AdminBootstrapOptions.SectionName));

        var configuredDatabasePath = configuration.GetValue<string>($"{OpenClawOptions.SectionName}:DatabasePath") ?? "data/openclaw.db";
        var databasePath = Path.IsPathRooted(configuredDatabasePath)
            ? configuredDatabasePath
            : Path.Combine(environment.ContentRootPath, configuredDatabasePath);
        var databaseDirectory = Path.GetDirectoryName(databasePath)!;
        Directory.CreateDirectory(databaseDirectory);
        var dataProtectionPath = Path.Combine(databaseDirectory, "keys");
        Directory.CreateDirectory(dataProtectionPath);

        services.AddSingleton(databasePath);
        services.AddDbContext<OpenClawDbContext>((sp, options) =>
        {
            var resolvedDatabasePath = sp.GetRequiredService<string>();
            options.UseSqlite($"Data Source={resolvedDatabasePath}");
        });
        services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionPath));

        services.AddHttpClient(nameof(OpenSandboxGateway));
        services.AddScoped<PasswordService>();
        services.AddScoped<SecretProtector>();
        services.AddScoped<OpenSandboxGateway>();
        services.AddScoped<DeploymentService>();
        services.AddScoped<AdminBootstrapper>();
        services.AddSingleton<TerminalAccessTicketService>();
        services.AddHostedService<SandboxServerHealthBackgroundService>();

        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = configuration[$"{OpenClawOptions.SectionName}:CookieName"] ?? "openclaw.session";
                options.LoginPath = "/login";
                options.Events.OnRedirectToLogin = context =>
                {
                    if (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/ws"))
                    {
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        return Task.CompletedTask;
                    }

                    context.Response.Redirect(context.RedirectUri);
                    return Task.CompletedTask;
                };
            });

        services.AddAuthorization(options =>
        {
            options.AddPolicy("AdminOnly", policy => policy.RequireRole(UserRole.Admin.ToString()));
        });

        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen();
        services.AddCors(options =>
        {
            options.AddDefaultPolicy(policy => policy.AllowAnyHeader().AllowAnyMethod().AllowAnyOrigin());
        });

        return services;
    }
}
