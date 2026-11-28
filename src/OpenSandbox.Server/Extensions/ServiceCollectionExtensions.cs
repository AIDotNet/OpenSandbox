using System.Net;
using Microsoft.Extensions.Options;
using OpenSandbox.Abstractions.Services;
using OpenSandbox.Runtime.Docker;
using OpenSandbox.Runtime.Docker.Options;
using OpenSandbox.Runtime.Docker.Storage;
using OpenSandbox.Server.Options;
using OpenSandbox.Server.Proxy;
using OpenSandbox.Server.Services;
using OpenSandbox.Store.FileSystem;
using OpenSandbox.Store.FileSystem.Options;
using Yarp.ReverseProxy.Forwarder;

namespace OpenSandbox.Server.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddOpenSandboxServer(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<OpenSandboxServerOptions>(configuration.GetSection(OpenSandboxServerOptions.SectionName));
        services.Configure<DockerRuntimeOptions>(configuration.GetSection(DockerRuntimeOptions.SectionName));
        services.Configure<FileSystemStoreOptions>(configuration.GetSection(FileSystemStoreOptions.SectionName));

        services.AddSingleton<ISandboxStore, FileSystemSandboxStore>();
        services.AddSingleton<IManagedVolumeManager, LocalManagedVolumeManager>();
        services.AddSingleton<ISandboxRuntime, DockerSandboxRuntime>();
        services.AddSingleton<SignedProxyUrlService>();
        services.AddSingleton<OpenSandboxService>();
        services.AddHostedService<SandboxExpirationBackgroundService>();
        services.AddHostedService<SandboxStateSyncBackgroundService>();

        services.AddHealthChecks();
        services.AddHttpForwarder();
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(c =>
        {
            c.SwaggerDoc("v1", new Microsoft.OpenApi.OpenApiInfo
            {
                Title = "OpenSandbox Server",
                Version = "v1"
            });
        });

        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<OpenSandboxServerOptions>>().Value;
            return new ForwarderRequestConfig
            {
                ActivityTimeout = TimeSpan.FromMinutes(Math.Max(1, options.Proxy.ActivityTimeoutMinutes)),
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
