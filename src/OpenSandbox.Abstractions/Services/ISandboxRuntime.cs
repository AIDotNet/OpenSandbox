using System.Net.WebSockets;
using OpenSandbox.Abstractions.Contracts;

namespace OpenSandbox.Abstractions.Services;

public sealed record SandboxThrottleResult(
    int? BandwidthMbps,
    bool AppliedOnHost,
    string? InterfaceName,
    string? Message);

public interface ISandboxRuntime
{
    Task<string> CreateAsync(SandboxRecord record, CancellationToken cancellationToken);
    Task DeleteAsync(string containerName, CancellationToken cancellationToken);
    Task PauseAsync(string containerName, CancellationToken cancellationToken);
    Task ResumeAsync(string containerName, CancellationToken cancellationToken);
    Task StopAsync(string containerName, int timeoutSeconds, CancellationToken cancellationToken);
    Task StartAsync(string containerName, CancellationToken cancellationToken);
    Task UpdateResourcesAsync(string containerName, SandboxResourceLimits limits, CancellationToken cancellationToken);
    Task<SandboxThrottleResult?> ThrottleAsync(string containerName, int? bandwidthMbps, CancellationToken cancellationToken)
        => Task.FromResult<SandboxThrottleResult?>(new SandboxThrottleResult(
            bandwidthMbps is > 0 ? bandwidthMbps : null,
            AppliedOnHost: false,
            InterfaceName: null,
            Message: "Throttling not implemented by this runtime."));

    /// <summary>Redirects outbound TCP of a container through an upstream SOCKS5 proxy on the host (null clears the redirect).</summary>
    Task<SandboxEgressResult?> SetEgressProxyAsync(string containerName, string? proxyUrl, CancellationToken cancellationToken)
        => Task.FromResult<SandboxEgressResult?>(new SandboxEgressResult(proxyUrl, AppliedOnHost: false, Message: "Egress redirection not implemented by this runtime."));
    Task RestartAsync(string containerName, CancellationToken cancellationToken);
    Task<SandboxSnapshotResult?> SnapshotAsync(string containerName, SandboxSnapshotRequest request, CancellationToken cancellationToken);
    Task<SandboxRuntimeState?> InspectAsync(string containerName, CancellationToken cancellationToken);
    Task<int?> GetPublishedPortAsync(string containerName, int containerPort, CancellationToken cancellationToken);
    Task<SandboxProxyTarget?> ResolveProxyTargetAsync(string containerName, int containerPort, string fallbackHost, CancellationToken cancellationToken);
    Task<SandboxRuntimeUsage?> GetUsageAsync(string containerName, CancellationToken cancellationToken);
    Task<SandboxCommandResult?> ExecuteAsync(string containerName, SandboxCommandRequest request, CancellationToken cancellationToken);
    Task<SandboxCommandResult?> ExecuteAsync(string containerName, string command, CancellationToken cancellationToken)
        => ExecuteAsync(containerName, new SandboxCommandRequest { Command = command }, cancellationToken);
    IAsyncEnumerable<SandboxCommandStreamEvent> ExecuteStreamAsync(string containerName, SandboxCommandRequest request, CancellationToken cancellationToken);
    Task<IReadOnlyCollection<SandboxFileEntry>> ListFilesAsync(string containerName, string path, CancellationToken cancellationToken);
    Task<IReadOnlyList<SandboxFileSearchMatch>> SearchFilesAsync(string containerName, SandboxFileSearchRequest request, CancellationToken cancellationToken);
    Task<SandboxFileReadResult?> ReadFileAsync(string containerName, string path, CancellationToken cancellationToken);
    Task WriteFileAsync(string containerName, string path, byte[] content, CancellationToken cancellationToken);
    Task CreateDirectoryAsync(string containerName, string path, CancellationToken cancellationToken);
    Task MovePathAsync(string containerName, string sourcePath, string destinationPath, CancellationToken cancellationToken);
    Task CopyPathAsync(string containerName, string sourcePath, string destinationPath, CancellationToken cancellationToken);
    Task DeletePathAsync(string containerName, string path, bool recursive, CancellationToken cancellationToken);
    Task RunTerminalSessionAsync(string containerName, WebSocket webSocket, CancellationToken cancellationToken);
    Task<IReadOnlyList<string>?> GetLogsAsync(string containerName, int tail, CancellationToken cancellationToken);
    Task StreamLogsAsync(string containerName, WebSocket webSocket, CancellationToken cancellationToken);
    Task<IReadOnlyList<SandboxManagedContainer>> ListManagedContainersAsync(CancellationToken cancellationToken);
    IAsyncEnumerable<SandboxRuntimeEvent> WatchEventsAsync(CancellationToken cancellationToken);
}


/// <summary>Result of applying or clearing a host-level egress proxy redirect for a container.</summary>
public sealed record SandboxEgressResult(
    string? ProxyUrl,
    bool AppliedOnHost,
    string? Message);
