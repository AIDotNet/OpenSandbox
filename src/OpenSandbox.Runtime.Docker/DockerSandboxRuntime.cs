using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenSandbox.Abstractions;
using OpenSandbox.Abstractions.Contracts;
using OpenSandbox.Abstractions.Services;
using OpenSandbox.Runtime.Docker.Engine;
using OpenSandbox.Runtime.Docker.Options;

namespace OpenSandbox.Runtime.Docker;

public sealed class DockerSandboxRuntime : ISandboxRuntime, IDisposable
{
    private const string ManagedLabelKey = "opensandbox.managed";
    private const string ManagedLabelFilter = "opensandbox.managed=true";
    private const string SandboxIdLabelKey = "opensandbox.id";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly DockerRuntimeOptions _options;
    private readonly ILogger<DockerSandboxRuntime> _logger;
    private readonly DockerEngineClient _client;
    private readonly IManagedVolumeManager? _managedVolumeManager;
    private readonly bool _ownsClient;

    public DockerSandboxRuntime(
        IOptions<DockerRuntimeOptions> options,
        ILogger<DockerSandboxRuntime> logger,
        IManagedVolumeManager? managedVolumeManager = null)
    {
        _options = options.Value;
        _logger = logger;
        _client = new DockerEngineClient(_options);
        _managedVolumeManager = managedVolumeManager;
        _ownsClient = true;
    }

    internal DockerSandboxRuntime(
        DockerRuntimeOptions options,
        ILogger<DockerSandboxRuntime> logger,
        DockerEngineClient client,
        IManagedVolumeManager? managedVolumeManager = null)
    {
        _options = options;
        _logger = logger;
        _client = client;
        _managedVolumeManager = managedVolumeManager;
        _ownsClient = false;
    }

    public async Task<string> CreateAsync(SandboxRecord record, CancellationToken cancellationToken)
    {
        var networkMode = ResolveNetworkMode(record.NetworkPolicy);
        EgressPolicyEvaluator.Validate(record.NetworkPolicy);

        var hostNetworkMode = "bridge";
        string? dedicatedInternalNetwork = null;
        if (networkMode == SandboxNetworkMode.None)
        {
            hostNetworkMode = "none";
        }
        else if (networkMode == SandboxNetworkMode.Internal)
        {
            if (_options.IsolateInternalNetworkPerSandbox)
            {
                dedicatedInternalNetwork = $"opensandbox-net-{record.Id}";
                await _client.EnsureInternalNetworkAsync(dedicatedInternalNetwork, cancellationToken);
                hostNetworkMode = dedicatedInternalNetwork;
            }
            else
            {
                await _client.EnsureInternalNetworkAsync(_options.InternalNetworkName, cancellationToken);
                hostNetworkMode = _options.InternalNetworkName;
            }
        }
        else if (networkMode == SandboxNetworkMode.Egress)
        {
            var egressNetwork = string.IsNullOrWhiteSpace(_options.EgressNetworkName) ? "osb-cloud" : _options.EgressNetworkName.Trim();
            await _client.EnsureBridgeNetworkAsync(egressNetwork, internalOnly: false, cancellationToken);
            hostNetworkMode = egressNetwork;
        }

        var exposedPorts = new Dictionary<string, object>();
        var portBindings = new Dictionary<string, List<Dictionary<string, string>>>();
        if (networkMode is not (SandboxNetworkMode.None or SandboxNetworkMode.Egress))
        {
            foreach (var port in _options.PublishedPorts.Where(static p => p > 0).Distinct())
            {
                var key = $"{port}/tcp";
                exposedPorts[key] = new { };
                portBindings[key] = [new Dictionary<string, string> { ["HostPort"] = string.Empty }];
            }
        }

        var nanoCpus = ConvertCpuToNanoCpus(record.ResourceLimits?.Cpu);
        var memoryBytes = ConvertMemoryToBytes(record.ResourceLimits?.Memory);
        var poolTier = ResolvePoolTier(record.Metadata);
        var qos = ResolveContainerQoS(poolTier, memoryBytes);
        var memorySwap = qos.MemorySwap;

        var binds = await BuildValidatedBindsAsync(record.Volumes, cancellationToken);
        AppendLxcfsBinds(binds);
        var hostInfoMaskMounts = BuildHostHardwareMaskMounts();

        var labels = new Dictionary<string, string>
        {
            [ManagedLabelKey] = "true",
            [SandboxIdLabelKey] = record.Id
        };
        if (dedicatedInternalNetwork != null)
        {
            labels["opensandbox.internal_network"] = dedicatedInternalNetwork;
        }

        if (record.NetworkPolicy?.EgressRules is { Count: > 0 })
        {
            labels["opensandbox.egress.rules"] = JsonSerializer.Serialize(record.NetworkPolicy.EgressRules, JsonOptions);
        }

        if (record.Metadata != null)
        {
            foreach (var item in record.Metadata)
            {
                labels[$"opensandbox.meta.{item.Key}"] = item.Value;
            }
        }

        var envMap = record.Env != null
            ? new Dictionary<string, string>(record.Env, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(_options.Security.EgressProxyEndpoint)
            && record.NetworkPolicy?.EgressRules is { Count: > 0 })
        {
            var proxyUrl = _options.Security.EgressProxyEndpoint.Trim();
            envMap.TryAdd("HTTP_PROXY", proxyUrl);
            envMap.TryAdd("HTTPS_PROXY", proxyUrl);
            envMap.TryAdd("http_proxy", proxyUrl);
            envMap.TryAdd("https_proxy", proxyUrl);
        }

        var env = envMap.Count > 0 ? envMap.Select(static item => $"{item.Key}={item.Value}").ToList() : null;
        var entrypoint = record.Entrypoint.Count > 0 ? new List<string> { record.Entrypoint[0] } : null;
        var cmd = record.Entrypoint.Count > 1 ? record.Entrypoint.Skip(1).ToList() : null;

        var securityOpts = _options.Security.NoNewPrivileges
            ? new List<string> { "no-new-privileges:true" }
            : null;
        var capDrop = _options.Security.DropAllCapabilities
            ? new List<string> { "ALL" }
            : null;

        var blockMetadata = record.NetworkPolicy?.BlockCloudMetadata ?? _options.Security.BlockCloudMetadata;
        var extraHosts = blockMetadata && networkMode != SandboxNetworkMode.None
            ? new List<string>
            {
                "metadata.google.internal:127.0.0.1",
                "metadata.goog:127.0.0.1",
                "metadata.azure.internal:127.0.0.1"
            }
            : null;

        var effectivePidsLimit = record.ResourceLimits?.PidsLimit is > 0
            ? record.ResourceLimits.PidsLimit
            : (_options.Security.PidsLimit is > 0 ? _options.Security.PidsLimit : null);
        var effectiveRuntime = !string.IsNullOrWhiteSpace(record.Runtime)
            ? record.Runtime.Trim()
            : (string.IsNullOrWhiteSpace(_options.Security.Runtime) ? null : _options.Security.Runtime);
        var storageOpt = !string.IsNullOrWhiteSpace(record.ResourceLimits?.StorageSize)
            ? new Dictionary<string, string> { ["size"] = record.ResourceLimits.StorageSize.Trim() }
            : null;
        var restartPolicy = BuildRestartPolicy(record.RestartPolicy);

        var createPayload = new Dictionary<string, object?>
        {
            ["Image"] = record.Image,
            ["Hostname"] = string.IsNullOrWhiteSpace(record.Hostname) ? null : record.Hostname,
            ["User"] = string.IsNullOrWhiteSpace(_options.Security.DefaultUser) ? null : _options.Security.DefaultUser,
            ["Env"] = env,
            ["Labels"] = labels,
            ["Entrypoint"] = entrypoint,
            ["Cmd"] = cmd,
            ["ExposedPorts"] = exposedPorts.Count > 0 ? exposedPorts : null,
            ["HostConfig"] = new Dictionary<string, object?>
            {
                ["NetworkMode"] = hostNetworkMode,
                ["PortBindings"] = portBindings.Count > 0 ? portBindings : null,
                ["NanoCpus"] = nanoCpus,
                ["CpuShares"] = qos.CpuShares,
                ["Memory"] = memoryBytes,
                ["MemoryReservation"] = qos.MemoryReservation,
                ["MemorySwap"] = memorySwap,
                ["OomScoreAdj"] = qos.OomScoreAdj,
                ["Binds"] = binds.Count > 0 ? binds : null,
                ["Mounts"] = hostInfoMaskMounts.Count > 0 ? hostInfoMaskMounts : null,
                ["CapDrop"] = capDrop,
                ["SecurityOpt"] = securityOpts,
                ["PidsLimit"] = effectivePidsLimit,
                ["ReadonlyRootfs"] = _options.Security.ReadonlyRootfs ? true : null,
                ["Runtime"] = effectiveRuntime,
                ["StorageOpt"] = storageOpt,
                ["RestartPolicy"] = restartPolicy,
                ["ExtraHosts"] = extraHosts
            }
        };

        DockerContainerCreateResponse created;
        try
        {
            created = await CreateContainerWithOptionalPullAsync(record, createPayload, cancellationToken);
        }
        catch (DockerEngineException ex) when (storageOpt != null
            && !_options.Volumes.RequireXfsQuota
            && ex.Message.Contains("storage-opt", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "Docker host does not support overlay2 StorageOpt ({StorageSize}); retrying container creation without StorageOpt because Volumes:RequireXfsQuota is false.",
                record.ResourceLimits?.StorageSize);
            ((Dictionary<string, object?>)createPayload["HostConfig"]!)["StorageOpt"] = null;
            created = await CreateContainerWithOptionalPullAsync(record, createPayload, cancellationToken);
        }

        try
        {
            await _client.StartContainerAsync(created.Id, cancellationToken);
        }
        catch
        {
            try
            {
                await _client.DeleteContainerAsync(created.Id, CancellationToken.None);
            }
            catch
            {
            }

            throw;
        }

        return created.Id;
    }

    private async Task<DockerContainerCreateResponse> CreateContainerWithOptionalPullAsync(
        SandboxRecord record,
        Dictionary<string, object?> createPayload,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _client.CreateContainerAsync(record.ContainerName, createPayload, cancellationToken);
        }
        catch (DockerEngineException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogInformation("Image {Image} not found locally; pulling from registry via Docker Engine API.", record.Image);
            await _client.PullImageAsync(record.Image, cancellationToken);
            return await _client.CreateContainerAsync(record.ContainerName, createPayload, cancellationToken);
        }
    }

    public async Task DeleteAsync(string containerName, CancellationToken cancellationToken)
    {
        string? dedicatedNetwork = null;
        if (_options.IsolateInternalNetworkPerSandbox)
        {
            try
            {
                var inspected = await _client.InspectContainerAsync(containerName, cancellationToken);
                if (inspected?.Config?.Labels != null
                    && inspected.Config.Labels.TryGetValue("opensandbox.internal_network", out var netName))
                {
                    dedicatedNetwork = netName;
                }
            }
            catch
            {
            }
        }

        await _client.DeleteContainerAsync(containerName, cancellationToken);

        if (!string.IsNullOrWhiteSpace(dedicatedNetwork))
        {
            try
            {
                await _client.DeleteNetworkAsync(dedicatedNetwork, cancellationToken);
            }
            catch
            {
            }
        }
    }

    public Task PauseAsync(string containerName, CancellationToken cancellationToken)
    {
        return _client.PauseContainerAsync(containerName, cancellationToken);
    }

    public Task ResumeAsync(string containerName, CancellationToken cancellationToken)
    {
        return _client.UnpauseContainerAsync(containerName, cancellationToken);
    }

    public async Task StopAsync(string containerName, int timeoutSeconds, CancellationToken cancellationToken)
    {
        try
        {
            await _client.StopContainerAsync(containerName, timeoutSeconds, cancellationToken);
        }
        catch (DockerEngineException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new SandboxNotFoundException("Docker container not found.", innerException: ex);
        }
    }

    public async Task StartAsync(string containerName, CancellationToken cancellationToken)
    {
        try
        {
            await _client.StartContainerAsync(containerName, cancellationToken);
        }
        catch (DockerEngineException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new SandboxNotFoundException("Docker container not found.", innerException: ex);
        }
    }

    public async Task UpdateResourcesAsync(string containerName, SandboxResourceLimits limits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(limits);

        var nanoCpus = ConvertCpuToNanoCpus(limits.Cpu);
        var memoryBytes = ConvertMemoryToBytes(limits.Memory);
        long? memorySwap = memoryBytes.HasValue && _options.Security.DisableSwap
            ? memoryBytes.Value
            : null;
        long? pidsLimit = limits.PidsLimit is > 0 ? limits.PidsLimit : null;

        if (!nanoCpus.HasValue && !memoryBytes.HasValue && !pidsLimit.HasValue)
        {
            throw new SandboxValidationException("At least one resource limit (cpu, memory, pidsLimit) must be specified.");
        }

        var payload = new Dictionary<string, object?>
        {
            ["NanoCpus"] = nanoCpus,
            ["Memory"] = memoryBytes,
            ["MemorySwap"] = memorySwap,
            ["PidsLimit"] = pidsLimit
        };

        try
        {
            await _client.UpdateContainerAsync(containerName, payload, cancellationToken);
        }
        catch (DockerEngineException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new SandboxNotFoundException("Docker container not found.", innerException: ex);
        }
    }

    public async Task<SandboxThrottleResult?> ThrottleAsync(string containerName, int? bandwidthMbps, CancellationToken cancellationToken)
    {
        var inspected = await _client.InspectContainerAsync(containerName, cancellationToken);
        if (inspected == null)
        {
            return null;
        }

        int? effectiveMbps = bandwidthMbps is > 0 ? bandwidthMbps.Value : null;
        if (!OperatingSystem.IsLinux())
        {
            return new SandboxThrottleResult(
                effectiveMbps,
                AppliedOnHost: false,
                InterfaceName: null,
                Message: "Host tc bandwidth throttling requires Linux; recorded target limit only.");
        }

        var pid = inspected.State?.Pid ?? 0;
        if (inspected.State?.Running != true || pid <= 0)
        {
            return new SandboxThrottleResult(
                effectiveMbps,
                AppliedOnHost: false,
                InterfaceName: null,
                Message: "Container is not running; host tc rule skipped.");
        }

        var veth = await ResolveHostVethInterfaceAsync(pid, cancellationToken);
        if (string.IsNullOrWhiteSpace(veth))
        {
            return new SandboxThrottleResult(
                effectiveMbps,
                AppliedOnHost: false,
                InterfaceName: null,
                Message: "Unable to resolve host veth interface for container; tc rule skipped.");
        }

        string[] tcArgs = effectiveMbps.HasValue
            ? ["qdisc", "replace", "dev", veth, "root", "tbf", "rate", $"{effectiveMbps.Value}mbit", "burst", "256kbit", "latency", "50ms"]
            : ["qdisc", "del", "dev", veth, "root"];

        var (exitCode, stderr) = await RunHostCommandAsync("tc", tcArgs, cancellationToken);
        if (exitCode != 0 && !(!effectiveMbps.HasValue && stderr.Contains("No such file", StringComparison.OrdinalIgnoreCase)))
        {
            _logger.LogWarning("tc command failed for container {ContainerName} ({Veth}): {StdErr}", containerName, veth, stderr.Trim());
            return new SandboxThrottleResult(
                effectiveMbps,
                AppliedOnHost: false,
                InterfaceName: veth,
                Message: $"tc failed (exit {exitCode}): {stderr.Trim()}");
        }

        return new SandboxThrottleResult(
            effectiveMbps,
            AppliedOnHost: true,
            InterfaceName: veth,
            Message: effectiveMbps.HasValue ? $"Applied {effectiveMbps.Value} Mbps egress limit on {veth}." : $"Removed egress limit on {veth}.");
    }

    public async Task<SandboxEgressResult?> SetEgressProxyAsync(string containerName, string? proxyUrl, CancellationToken cancellationToken)
    {
        var inspected = await _client.InspectContainerAsync(containerName, cancellationToken);
        if (inspected == null)
        {
            return null;
        }

        if (!OperatingSystem.IsLinux())
        {
            return new SandboxEgressResult(proxyUrl, AppliedOnHost: false, Message: "Host egress redirection requires Linux.");
        }

        var ip = ExtractContainerIp(inspected.NetworkSettings);
        if (string.IsNullOrWhiteSpace(ip) && inspected.State?.Running == true)
        {
            return new SandboxEgressResult(proxyUrl, AppliedOnHost: false, Message: "Container has no IP address; redirect skipped.");
        }

        // The host-side script manages the per-container redsocks instance and nftables redirect rules.
        // It is installed by setup-node.sh and must be idempotent.
        IReadOnlyList<string> args = string.IsNullOrWhiteSpace(proxyUrl)
            ? new[] { "remove", containerName, ip ?? "" }
            : new[] { "apply", containerName, ip ?? "", proxyUrl };
        var (exitCode, stderr) = await RunHostCommandAsync("osb-egress", args, cancellationToken);
        if (exitCode != 0)
        {
            _logger.LogWarning("osb-egress failed for container {ContainerName}: {StdErr}", containerName, stderr.Trim());
            return new SandboxEgressResult(proxyUrl, AppliedOnHost: false, Message: $"osb-egress failed (exit {exitCode}): {stderr.Trim()}");
        }

        return new SandboxEgressResult(proxyUrl, AppliedOnHost: true, Message: string.IsNullOrWhiteSpace(proxyUrl) ? "Egress redirect removed." : "Egress redirect applied.");
    }

    private static async Task<string?> ResolveHostVethInterfaceAsync(int containerPid, CancellationToken cancellationToken)
    {
        var (exitCode, stdout) = await RunHostCommandAsync(
            "nsenter",
            ["-t", containerPid.ToString(CultureInfo.InvariantCulture), "-n", "cat", "/sys/class/net/eth0/iflink"],
            cancellationToken);
        if (exitCode != 0 || !int.TryParse(stdout.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var iflink) || iflink <= 0)
        {
            return null;
        }

        if (!Directory.Exists("/sys/class/net"))
        {
            return null;
        }

        foreach (var ifaceDir in Directory.EnumerateDirectories("/sys/class/net"))
        {
            var ifindexPath = Path.Combine(ifaceDir, "ifindex");
            if (!File.Exists(ifindexPath))
            {
                continue;
            }

            try
            {
                var idxText = (await File.ReadAllTextAsync(ifindexPath, cancellationToken)).Trim();
                if (int.TryParse(idxText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) && idx == iflink)
                {
                    return Path.GetFileName(ifaceDir);
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static async Task<(int ExitCode, string Output)> RunHostCommandAsync(
        string fileName,
        IReadOnlyList<string> args,
        CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return (-1, $"Failed to start {fileName}");
            }

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
            await proc.WaitForExitAsync(cancellationToken);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            return (proc.ExitCode, proc.ExitCode == 0 ? stdout : stderr);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (-1, ex.Message);
        }
    }

    public async Task RestartAsync(string containerName, CancellationToken cancellationToken)
    {
        try
        {
            await _client.RestartContainerAsync(containerName, cancellationToken);
        }
        catch (DockerEngineException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new SandboxNotFoundException("Docker container not found.", innerException: ex);
        }
    }

    public async Task<SandboxSnapshotResult?> SnapshotAsync(
        string containerName,
        SandboxSnapshotRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Repository))
        {
            throw new SandboxValidationException("snapshot repository is required.");
        }

        var repo = request.Repository.Trim().ToLowerInvariant();
        var tag = string.IsNullOrWhiteSpace(request.Tag) ? "latest" : request.Tag.Trim();
        var imageId = await _client.CommitContainerAsync(
            containerName,
            repo,
            tag,
            request.Comment,
            request.PauseContainer,
            cancellationToken);
        if (string.IsNullOrWhiteSpace(imageId))
        {
            return null;
        }

        return new SandboxSnapshotResult
        {
            ImageId = imageId,
            ImageUri = $"{repo}:{tag}",
            CreatedAt = DateTimeOffset.UtcNow
        };
    }

    public async Task<SandboxRuntimeState?> InspectAsync(string containerName, CancellationToken cancellationToken)
    {
        var inspect = await _client.InspectContainerAsync(containerName, cancellationToken);
        if (inspect == null)
        {
            return null;
        }

        var state = MapState(inspect.State);
        state.ContainerId = inspect.Id;
        state.IpAddress = ExtractContainerIp(inspect.NetworkSettings);
        return state;
    }

    public async Task<int?> GetPublishedPortAsync(string containerName, int containerPort, CancellationToken cancellationToken)
    {
        var inspect = await _client.InspectContainerAsync(containerName, cancellationToken);
        return inspect == null ? null : ExtractPublishedPort(inspect.NetworkSettings, containerPort);
    }

    public async Task<SandboxProxyTarget?> ResolveProxyTargetAsync(
        string containerName,
        int containerPort,
        string fallbackHost,
        CancellationToken cancellationToken)
    {
        var inspect = await _client.InspectContainerAsync(containerName, cancellationToken);
        if (inspect == null)
        {
            return null;
        }

        var state = MapState(inspect.State);
        if (!string.Equals(state.State, SandboxStateNames.Running, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var mode = (_options.ProxyResolutionMode ?? "Auto").Trim();
        var publishedPort = ExtractPublishedPort(inspect.NetworkSettings, containerPort);
        var containerIp = ExtractContainerIp(inspect.NetworkSettings);

        if (string.Equals(mode, "ContainerIp", StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(containerIp)
                ? null
                : new SandboxProxyTarget
                {
                    BaseUri = $"http://{containerIp}:{containerPort}",
                    Port = containerPort,
                    IsContainerIp = true
                };
        }

        if (string.Equals(mode, "PublishedPort", StringComparison.OrdinalIgnoreCase))
        {
            return publishedPort == null
                ? null
                : new SandboxProxyTarget
                {
                    BaseUri = $"http://{fallbackHost}:{publishedPort.Value}",
                    Port = publishedPort.Value,
                    IsContainerIp = false
                };
        }

        // Auto mode: prefer published host port when available, otherwise route directly to container IP for dynamic ports.
        if (publishedPort != null)
        {
            return new SandboxProxyTarget
            {
                BaseUri = $"http://{fallbackHost}:{publishedPort.Value}",
                Port = publishedPort.Value,
                IsContainerIp = false
            };
        }

        if (!string.IsNullOrWhiteSpace(containerIp))
        {
            return new SandboxProxyTarget
            {
                BaseUri = $"http://{containerIp}:{containerPort}",
                Port = containerPort,
                IsContainerIp = true
            };
        }

        return null;
    }

    public async Task<SandboxRuntimeUsage?> GetUsageAsync(string containerName, CancellationToken cancellationToken)
    {
        var stats = await _client.GetContainerStatsAsync(containerName, cancellationToken);
        if (stats == null)
        {
            return null;
        }

        var cpuPercent = ComputeCpuPercent(stats);
        var (memUsageBytes, memLimitBytes, memPercent) = ComputeMemoryStats(stats);

        return new SandboxRuntimeUsage
        {
            CpuPercent = cpuPercent,
            MemoryPercent = memPercent,
            MemoryUsage = memUsageBytes.HasValue ? FormatBytes(memUsageBytes.Value) : null,
            MemoryLimit = memLimitBytes.HasValue ? FormatBytes(memLimitBytes.Value) : null,
            CollectedAt = DateTimeOffset.UtcNow
        };
    }

    public async Task<SandboxCommandResult?> ExecuteAsync(
        string containerName,
        SandboxCommandRequest request,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = request.TimeoutSeconds is > 0
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        if (timeoutCts != null)
        {
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(request.TimeoutSeconds!.Value));
        }

        var effectiveToken = timeoutCts?.Token ?? cancellationToken;
        var execPayload = new Dictionary<string, object?>
        {
            ["AttachStdin"] = false,
            ["AttachStdout"] = true,
            ["AttachStderr"] = true,
            ["Tty"] = false,
            ["Cmd"] = new[] { "sh", "-lc", request.Command },
            ["WorkingDir"] = string.IsNullOrWhiteSpace(request.WorkingDirectory) ? null : request.WorkingDirectory,
            ["Env"] = request.Env?.Select(static kv => $"{kv.Key}={kv.Value}").ToList(),
            ["User"] = string.IsNullOrWhiteSpace(request.User) ? null : request.User
        };

        try
        {
            var execId = await _client.CreateExecAsync(containerName, execPayload, effectiveToken);
            if (string.IsNullOrWhiteSpace(execId))
            {
                return null;
            }

            var (stdOut, stdErr) = await _client.StartExecAndReadAsync(execId, effectiveToken);
            var inspected = await _client.InspectExecAsync(execId, effectiveToken);
            return new SandboxCommandResult
            {
                ExitCode = inspected?.ExitCode ?? 0,
                StdOut = stdOut,
                StdErr = stdErr
            };
        }
        catch (OperationCanceledException) when (timeoutCts != null && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Command execution timed out after {request.TimeoutSeconds} seconds.");
        }
    }

    public async IAsyncEnumerable<SandboxCommandStreamEvent> ExecuteStreamAsync(
        string containerName,
        SandboxCommandRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var timeoutCts = request.TimeoutSeconds is > 0
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        timeoutCts?.CancelAfter(TimeSpan.FromSeconds(request.TimeoutSeconds!.Value));
        var effectiveToken = timeoutCts?.Token ?? cancellationToken;

        var execPayload = new Dictionary<string, object?>
        {
            ["AttachStdin"] = false,
            ["AttachStdout"] = true,
            ["AttachStderr"] = true,
            ["Tty"] = false,
            ["Cmd"] = new[] { "sh", "-lc", request.Command },
            ["WorkingDir"] = string.IsNullOrWhiteSpace(request.WorkingDirectory) ? null : request.WorkingDirectory,
            ["Env"] = request.Env?.Select(static kv => $"{kv.Key}={kv.Value}").ToList(),
            ["User"] = string.IsNullOrWhiteSpace(request.User) ? null : request.User
        };

        var execId = await _client.CreateExecAsync(containerName, execPayload, effectiveToken);
        if (string.IsNullOrWhiteSpace(execId))
        {
            throw new SandboxNotFoundException("Docker container not found.");
        }

        using var response = await _client.StartExecStreamResponseAsync(execId, effectiveToken);
        await using var stream = await response.Content.ReadAsStreamAsync(effectiveToken);
        await foreach (var (streamType, data) in DockerStreamDemuxer.StreamDemuxedChunksAsync(stream, effectiveToken))
        {
            yield return new SandboxCommandStreamEvent
            {
                Type = streamType,
                Data = data
            };
        }

        var inspected = await _client.InspectExecAsync(execId, effectiveToken);
        yield return new SandboxCommandStreamEvent
        {
            Type = "exit",
            ExitCode = inspected?.ExitCode ?? 0
        };
    }

    public async Task<IReadOnlyList<SandboxFileSearchMatch>> SearchFilesAsync(
        string containerName,
        SandboxFileSearchRequest request,
        CancellationToken cancellationToken)
    {
        var rootPath = NormalizeContainerPath(request.RootPath);
        var maxResults = Math.Clamp(request.MaxResults <= 0 ? 100 : request.MaxResults, 1, 1000);

        if (string.IsNullOrWhiteSpace(request.NamePattern) && string.IsNullOrWhiteSpace(request.ContentPattern))
        {
            throw new SandboxValidationException("Either namePattern or contentPattern must be provided.");
        }

        string command;
        var isContentSearch = !string.IsNullOrWhiteSpace(request.ContentPattern);
        if (isContentSearch)
        {
            var includeArg = !string.IsNullOrWhiteSpace(request.NamePattern)
                ? $" --include={EscapeShellArgument(request.NamePattern)}"
                : string.Empty;
            command = $"if [ ! -e {EscapeShellArgument(rootPath)} ]; then exit 2; fi; grep -rnF{includeArg} -- {EscapeShellArgument(request.ContentPattern!)} {EscapeShellArgument(rootPath)} 2>/dev/null | head -n {maxResults}; true";
        }
        else
        {
            command = $"if [ ! -e {EscapeShellArgument(rootPath)} ]; then exit 2; fi; find {EscapeShellArgument(rootPath)} -name {EscapeShellArgument(request.NamePattern!)} 2>/dev/null | head -n {maxResults}; true";
        }

        var result = await ExecuteAsync(containerName, new SandboxCommandRequest { Command = command }, cancellationToken);
        if (result == null)
        {
            throw new SandboxNotFoundException("Docker container not found.");
        }

        if (result.ExitCode == 2)
        {
            throw new DirectoryNotFoundException($"Path not found: {rootPath}");
        }

        var matches = new List<SandboxFileSearchMatch>();
        var lines = result.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines)
        {
            if (isContentSearch)
            {
                var firstColon = line.IndexOf(':');
                var secondColon = firstColon >= 0 ? line.IndexOf(':', firstColon + 1) : -1;
                if (firstColon > 0 && secondColon > firstColon
                    && int.TryParse(line[(firstColon + 1)..secondColon], NumberStyles.Integer, CultureInfo.InvariantCulture, out var lineNo))
                {
                    matches.Add(new SandboxFileSearchMatch
                    {
                        Path = line[..firstColon],
                        LineNumber = lineNo,
                        LineText = line[(secondColon + 1)..]
                    });
                }
            }
            else
            {
                matches.Add(new SandboxFileSearchMatch { Path = line });
            }
        }

        return matches;
    }

    public async Task<IReadOnlyCollection<SandboxFileEntry>> ListFilesAsync(
        string containerName,
        string path,
        CancellationToken cancellationToken)
    {
        var normalizedPath = NormalizeContainerPath(path);
        var command = $"target={EscapeShellArgument(normalizedPath)}; if [ ! -d \"$target\" ]; then exit 2; fi; for entry in \"$target\"/* \"$target\"/.[!.]*; do [ -e \"$entry\" ] || continue; name=$(basename \"$entry\"); if [ -d \"$entry\" ]; then modified=$(stat -c %Y \"$entry\" 2>/dev/null || echo 0); printf 'D\\t%s\\t%s\\n' \"$name\" \"$modified\"; else size=$(wc -c < \"$entry\" 2>/dev/null || echo 0); modified=$(stat -c %Y \"$entry\" 2>/dev/null || echo 0); printf 'F\\t%s\\t%s\\t%s\\n' \"$name\" \"$size\" \"$modified\"; fi; done";

        var result = await ExecuteAsync(containerName, new SandboxCommandRequest { Command = command }, cancellationToken);
        if (result == null)
        {
            return [];
        }

        if (result.ExitCode != 0)
        {
            if (result.ExitCode == 2 || ContainsNoSuchPath(result.StdErr))
            {
                throw new DirectoryNotFoundException($"Directory not found: {normalizedPath}");
            }

            throw new InvalidOperationException($"Failed to list files: {result.StdErr}");
        }

        var items = new List<SandboxFileEntry>();
        var lines = result.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines)
        {
            var parts = line.Split('\t');
            if (parts.Length < 3)
            {
                continue;
            }

            var isDirectory = string.Equals(parts[0], "D", StringComparison.OrdinalIgnoreCase);
            var name = parts[1];
            if (name is "." or "..")
            {
                continue;
            }

            long? size = !isDirectory && parts.Length >= 4 && long.TryParse(parts[2], out var parsedSize) ? parsedSize : null;
            var modifiedRaw = isDirectory ? parts[2] : parts[3];
            DateTimeOffset? modifiedAt = long.TryParse(modifiedRaw, out var unixSeconds) && unixSeconds > 0
                ? DateTimeOffset.FromUnixTimeSeconds(unixSeconds)
                : null;

            items.Add(new SandboxFileEntry
            {
                Name = name,
                Path = CombineContainerPath(normalizedPath, name),
                IsDirectory = isDirectory,
                SizeBytes = size,
                LastModifiedAt = modifiedAt
            });
        }

        return items
            .OrderByDescending(static item => item.IsDirectory)
            .ThenBy(static item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<SandboxFileReadResult?> ReadFileAsync(
        string containerName,
        string path,
        CancellationToken cancellationToken)
    {
        var normalizedPath = NormalizeContainerPath(path);
        using var response = await _client.GetArchiveAsync(containerName, normalizedPath, cancellationToken);
        if (response == null)
        {
            return null;
        }

        await using var archiveStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var tarReader = new TarReader(archiveStream);

        while (await tarReader.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry)
        {
            if (entry.EntryType is TarEntryType.Directory)
            {
                throw new SandboxValidationException($"Path '{normalizedPath}' is a directory, not a file.");
            }

            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
            {
                continue;
            }

            if (_options.MaxFileSizeBytes > 0 && entry.Length > _options.MaxFileSizeBytes)
            {
                throw new SandboxValidationException(
                    $"File '{normalizedPath}' exceeds the maximum allowed size of {_options.MaxFileSizeBytes} bytes.");
            }

            using var contentStream = new MemoryStream(entry.Length > 0 && entry.Length <= int.MaxValue ? (int)entry.Length : 0);
            if (entry.DataStream != null)
            {
                await CopyWithLimitAsync(entry.DataStream, contentStream, _options.MaxFileSizeBytes, cancellationToken);
            }

            var fileName = Path.GetFileName(normalizedPath.TrimEnd('/'));
            if (string.IsNullOrWhiteSpace(fileName))
            {
                fileName = Path.GetFileName(entry.Name.TrimEnd('/'));
            }

            return new SandboxFileReadResult
            {
                Path = normalizedPath,
                FileName = fileName,
                Content = contentStream.ToArray()
            };
        }

        return null;
    }

    public async Task WriteFileAsync(
        string containerName,
        string path,
        byte[] content,
        CancellationToken cancellationToken)
    {
        if (_options.MaxFileSizeBytes > 0 && content.LongLength > _options.MaxFileSizeBytes)
        {
            throw new SandboxValidationException(
                $"File content exceeds the maximum allowed size of {_options.MaxFileSizeBytes} bytes.");
        }

        var normalizedPath = NormalizeContainerPath(path);
        var lastSlash = normalizedPath.LastIndexOf('/');
        var parentDirectory = lastSlash <= 0 ? "/" : normalizedPath[..lastSlash];
        var fileName = lastSlash >= 0 ? normalizedPath[(lastSlash + 1)..] : normalizedPath;
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new SandboxValidationException("File path must include a file name.");
        }

        var mkdirResult = await ExecuteAsync(
            containerName,
            new SandboxCommandRequest { Command = $"mkdir -p {EscapeShellArgument(parentDirectory)}" },
            cancellationToken);
        if (mkdirResult == null)
        {
            throw new SandboxNotFoundException("Docker container not found.");
        }

        if (mkdirResult.ExitCode != 0)
        {
            throw new InvalidOperationException($"Failed to create parent directory '{parentDirectory}': {mkdirResult.StdErr}");
        }

        using var tarBuffer = new MemoryStream();
        await using (var tarWriter = new TarWriter(tarBuffer, TarEntryFormat.Pax, leaveOpen: true))
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, fileName)
            {
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
                ModificationTime = DateTimeOffset.UtcNow,
                DataStream = new MemoryStream(content, writable: false)
            };
            await tarWriter.WriteEntryAsync(entry, cancellationToken);
        }

        tarBuffer.Position = 0;
        await _client.PutArchiveAsync(containerName, parentDirectory, tarBuffer, cancellationToken);
    }

    public async Task CreateDirectoryAsync(string containerName, string path, CancellationToken cancellationToken)
    {
        var normalizedPath = NormalizeContainerPath(path);
        var result = await ExecuteAsync(
            containerName,
            new SandboxCommandRequest { Command = $"mkdir -p {EscapeShellArgument(normalizedPath)}" },
            cancellationToken);
        if (result == null)
        {
            throw new SandboxNotFoundException("Docker container not found.");
        }

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Failed to create directory: {result.StdErr}");
        }
    }

    public async Task MovePathAsync(string containerName, string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        var normalizedSourcePath = NormalizeContainerPath(sourcePath);
        var normalizedDestinationPath = NormalizeContainerPath(destinationPath);
        var destinationDirectory = GetParentContainerDirectory(normalizedDestinationPath);
        var command = $"mkdir -p {EscapeShellArgument(destinationDirectory)} && mv {EscapeShellArgument(normalizedSourcePath)} {EscapeShellArgument(normalizedDestinationPath)}";

        var result = await ExecuteAsync(containerName, new SandboxCommandRequest { Command = command }, cancellationToken);
        if (result != null && result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Failed to move path: {result.StdErr}");
        }
    }

    public async Task CopyPathAsync(string containerName, string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        var normalizedSourcePath = NormalizeContainerPath(sourcePath);
        var normalizedDestinationPath = NormalizeContainerPath(destinationPath);
        var destinationDirectory = GetParentContainerDirectory(normalizedDestinationPath);
        var command = $"mkdir -p {EscapeShellArgument(destinationDirectory)} && if [ -d {EscapeShellArgument(normalizedSourcePath)} ]; then cp -R {EscapeShellArgument(normalizedSourcePath)} {EscapeShellArgument(normalizedDestinationPath)}; else cp {EscapeShellArgument(normalizedSourcePath)} {EscapeShellArgument(normalizedDestinationPath)}; fi";

        var result = await ExecuteAsync(containerName, new SandboxCommandRequest { Command = command }, cancellationToken);
        if (result != null && result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Failed to copy path: {result.StdErr}");
        }
    }

    public async Task DeletePathAsync(string containerName, string path, bool recursive, CancellationToken cancellationToken)
    {
        var normalizedPath = NormalizeContainerPath(path);
        var flag = recursive ? "-rf" : "-f";
        var result = await ExecuteAsync(
            containerName,
            new SandboxCommandRequest { Command = $"rm {flag} {EscapeShellArgument(normalizedPath)}" },
            cancellationToken);
        if (result != null && result.ExitCode != 0 && !ContainsNoSuchPath(result.StdErr))
        {
            throw new InvalidOperationException($"Failed to delete path: {result.StdErr}");
        }
    }

    public async Task RunTerminalSessionAsync(string containerName, WebSocket webSocket, CancellationToken cancellationToken)
    {
        var execPayload = new Dictionary<string, object?>
        {
            ["AttachStdin"] = true,
            ["AttachStdout"] = true,
            ["AttachStderr"] = true,
            ["Tty"] = true,
            ["Env"] = new[] { "TERM=xterm-256color" },
            ["Cmd"] = new[]
            {
                "sh",
                "-lc",
                "if command -v bash >/dev/null 2>&1; then exec bash -i; else exec sh -i; fi"
            }
        };

        var execId = await _client.CreateExecAsync(containerName, execPayload, cancellationToken);
        if (string.IsNullOrWhiteSpace(execId))
        {
            await CloseWebSocketQuietlyAsync(webSocket, "container not found");
            return;
        }

        await using var hijacked = await _client.OpenHijackedExecStreamAsync(execId, cancellationToken);
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Set a sensible initial PTY size; subsequent resize frames from the client update it dynamically.
        _ = TryResizeExecAsync(execId, 30, 120, sessionCts.Token);

        var outputTask = PumpRawStreamToWebSocketAsync(hijacked.Stream, webSocket, sessionCts.Token);
        var inputTask = PumpWebSocketToPtyStreamAsync(
            webSocket,
            hijacked.Stream,
            (cols, rows) => TryResizeExecAsync(execId, rows, cols, sessionCts.Token),
            sessionCts.Token);

        await Task.WhenAny(outputTask, inputTask);
        await sessionCts.CancelAsync();

        await CloseWebSocketQuietlyAsync(webSocket, "terminal closed");
    }

    public async Task<IReadOnlyList<string>?> GetLogsAsync(string containerName, int tail, CancellationToken cancellationToken)
    {
        var normalizedTail = Math.Clamp(tail, 1, 2000);
        var inspect = await _client.InspectContainerAsync(containerName, cancellationToken);
        if (inspect == null)
        {
            return null;
        }

        using var response = await _client.GetLogsResponseAsync(containerName, normalizedTail, follow: false, cancellationToken);
        if (response == null)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await DockerStreamDemuxer.DemuxLogsToLinesAsync(stream, inspect.Config?.Tty == true, cancellationToken);
    }

    public async Task StreamLogsAsync(string containerName, WebSocket webSocket, CancellationToken cancellationToken)
    {
        var inspect = await _client.InspectContainerAsync(containerName, cancellationToken);
        if (inspect == null)
        {
            await CloseWebSocketQuietlyAsync(webSocket, "container not found");
            return;
        }

        using var response = await _client.GetLogsResponseAsync(containerName, tail: 200, follow: true, cancellationToken);
        if (response == null)
        {
            await CloseWebSocketQuietlyAsync(webSocket, "container not found");
            return;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await DockerStreamDemuxer.PumpLogsToWebSocketAsync(stream, inspect.Config?.Tty == true, webSocket, cancellationToken);
        await CloseWebSocketQuietlyAsync(webSocket, "logs closed");
    }

    public async Task<IReadOnlyList<SandboxManagedContainer>> ListManagedContainersAsync(CancellationToken cancellationToken)
    {
        var containers = await _client.ListContainersByLabelAsync(ManagedLabelFilter, cancellationToken);
        var result = new List<SandboxManagedContainer>(containers.Count);
        foreach (var item in containers)
        {
            var sandboxId = item.Labels != null && item.Labels.TryGetValue(SandboxIdLabelKey, out var id)
                ? id
                : string.Empty;
            var containerName = item.Names?.FirstOrDefault()?.TrimStart('/') ?? item.Id;
            var mappedState = MapListState(item.State);

            result.Add(new SandboxManagedContainer
            {
                SandboxId = sandboxId,
                ContainerId = item.Id,
                ContainerName = containerName,
                State = mappedState,
                Reason = item.State,
                Message = item.Status
            });
        }

        return result;
    }

    public async IAsyncEnumerable<SandboxRuntimeEvent> WatchEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var dockerEvent in _client.WatchContainerEventsAsync(ManagedLabelFilter, cancellationToken))
        {
            var action = dockerEvent.Action ?? string.Empty;
            var attributes = dockerEvent.Actor?.Attributes;
            string? sandboxId = null;
            string? containerName = null;
            string? exitCode = null;
            if (attributes != null)
            {
                attributes.TryGetValue(SandboxIdLabelKey, out sandboxId);
                attributes.TryGetValue("name", out containerName);
                attributes.TryGetValue("exitCode", out exitCode);
            }

            var mapped = MapEventAction(action, exitCode);
            if (mapped == null)
            {
                continue;
            }

            var timestamp = dockerEvent.Time.HasValue
                ? DateTimeOffset.FromUnixTimeSeconds(dockerEvent.Time.Value)
                : DateTimeOffset.UtcNow;

            yield return new SandboxRuntimeEvent
            {
                SandboxId = sandboxId,
                ContainerId = dockerEvent.Id ?? dockerEvent.Actor?.Id,
                ContainerName = containerName,
                Action = action,
                State = mapped.Value.State,
                Reason = mapped.Value.Reason,
                Message = mapped.Value.Message,
                Timestamp = timestamp
            };
        }
    }

    internal static SandboxNetworkMode ResolveNetworkMode(SandboxNetworkPolicy? policy)
    {
        var action = policy?.DefaultAction?.Trim();
        if (string.IsNullOrWhiteSpace(action)
            || string.Equals(action, "Allow", StringComparison.OrdinalIgnoreCase)
            || string.Equals(action, "Default", StringComparison.OrdinalIgnoreCase))
        {
            return SandboxNetworkMode.Bridge;
        }

        if (string.Equals(action, "Deny", StringComparison.OrdinalIgnoreCase)
            || string.Equals(action, "None", StringComparison.OrdinalIgnoreCase))
        {
            return SandboxNetworkMode.None;
        }

        if (string.Equals(action, "Internal", StringComparison.OrdinalIgnoreCase))
        {
            return SandboxNetworkMode.Internal;
        }

        if (string.Equals(action, "Egress", StringComparison.OrdinalIgnoreCase))
        {
            return SandboxNetworkMode.Egress;
        }

        throw new SandboxValidationException(
            $"Unsupported networkPolicy.defaultAction '{action}'. Supported values: Allow, Deny, Internal, Egress.");
    }

    private void AppendLxcfsBinds(List<string> binds)
    {
        if (!_options.Security.EnableLxcfs)
        {
            return;
        }

        var root = string.IsNullOrWhiteSpace(_options.Security.LxcfsRootPath)
            ? "/var/lib/lxcfs"
            : _options.Security.LxcfsRootPath.Trim().TrimEnd('/');

        // Bind LXCFS virtualized /proc & /sys views so tools inside the container (free, top, lscpu,
        // /proc/cpuinfo, /proc/meminfo, /proc/uptime, /proc/loadavg) see cgroup limits rather than host hardware.
        ReadOnlySpan<(string RelativeHostPath, string ContainerTarget)> entries =
        [
            ("proc/cpuinfo", "/proc/cpuinfo"),
            ("proc/diskstats", "/proc/diskstats"),
            ("proc/loadavg", "/proc/loadavg"),
            ("proc/meminfo", "/proc/meminfo"),
            ("proc/stat", "/proc/stat"),
            ("proc/swaps", "/proc/swaps"),
            ("proc/uptime", "/proc/uptime"),
            ("sys/devices/system/cpu/online", "/sys/devices/system/cpu/online")
        ];

        foreach (var (relativeHostPath, containerTarget) in entries)
        {
            binds.Add($"{root}/{relativeHostPath}:{containerTarget}:ro");
        }
    }

    private List<Dictionary<string, object>> BuildHostHardwareMaskMounts()
    {
        var mounts = new List<Dictionary<string, object>>();
        if (!_options.Security.MaskHostHardwarePaths)
        {
            return mounts;
        }

        ReadOnlySpan<string> maskedSysfsDirs =
        [
            "/sys/devices/virtual/dmi",
            "/sys/devices/system/node",
            "/sys/bus/pci",
            "/sys/class/pci_bus",
            "/sys/block",
            "/sys/class/block",
            "/sys/firmware"
        ];

        foreach (var target in maskedSysfsDirs)
        {
            mounts.Add(new Dictionary<string, object>
            {
                ["Type"] = "tmpfs",
                ["Target"] = target,
                ["ReadOnly"] = true,
                ["TmpfsOptions"] = new Dictionary<string, object>
                {
                    ["SizeBytes"] = 4096
                }
            });
        }

        return mounts;
    }

    private static Dictionary<string, object>? BuildRestartPolicy(string? policy)
    {
        if (string.IsNullOrWhiteSpace(policy))
        {
            return null;
        }

        var normalized = policy.Trim().ToLowerInvariant();
        return normalized switch
        {
            "no" or "always" or "unless-stopped" or "on-failure" => new Dictionary<string, object> { ["Name"] = normalized },
            _ => throw new SandboxValidationException($"Unsupported restartPolicy '{policy}'. Supported values: no, always, unless-stopped, on-failure.")
        };
    }

    internal List<string> BuildValidatedBinds(List<SandboxVolumeSpec>? volumes)
        => BuildValidatedBindsAsync(volumes, CancellationToken.None).GetAwaiter().GetResult();

    internal async Task<List<string>> BuildValidatedBindsAsync(List<SandboxVolumeSpec>? volumes, CancellationToken cancellationToken)
    {
        var binds = new List<string>();
        if (volumes == null || volumes.Count == 0)
        {
            return binds;
        }

        var allowedRoots = _options.AllowedHostVolumeRoots
            .Where(static root => !string.IsNullOrWhiteSpace(root))
            .Select(static root => EnsureTrailingSeparator(Path.GetFullPath(root.Trim())))
            .ToList();

        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        foreach (var volume in volumes)
        {
            if (string.IsNullOrWhiteSpace(volume.MountPath))
            {
                continue;
            }

            if (volume.Managed != null)
            {
                if (_managedVolumeManager == null)
                {
                    throw new SandboxConflictException(
                        "Managed volumes are not configured on this node.",
                        "ManagedVolumesDisabled");
                }

                var managedName = string.IsNullOrWhiteSpace(volume.Managed.Name) ? volume.Name : volume.Managed.Name;
                var info = await _managedVolumeManager.EnsureVolumeAsync(managedName, volume.Managed.SizeGb, cancellationToken);
                var managedMountPath = NormalizeContainerPath(volume.MountPath);
                var managedBind = $"{info.HostPath}:{managedMountPath}";
                if (volume.ReadOnly == true)
                {
                    managedBind += ":ro";
                }

                binds.Add(managedBind);
                continue;
            }

            if (string.IsNullOrWhiteSpace(volume.Host?.Path))
            {
                continue;
            }

            if (!_options.AllowUnrestrictedHostVolumes && allowedRoots.Count == 0)
            {
                throw new SandboxForbiddenException(
                    "Host volume mounts are disabled. Configure DockerRuntime:AllowedHostVolumeRoots to allow specific host directories.");
            }

            var hostRoot = Path.GetFullPath(volume.Host.Path.Trim());
            var resolvedHostPath = hostRoot;

            if (!string.IsNullOrWhiteSpace(volume.SubPath))
            {
                var subPath = volume.SubPath.Trim();
                if (Path.IsPathRooted(subPath))
                {
                    throw new SandboxValidationException($"Volume subPath '{volume.SubPath}' must be a relative path.");
                }

                resolvedHostPath = Path.GetFullPath(Path.Combine(hostRoot, subPath));
                if (!IsPathWithinRoot(resolvedHostPath, hostRoot, pathComparison))
                {
                    throw new SandboxForbiddenException($"Volume subPath '{volume.SubPath}' escapes host volume path.");
                }
            }

            if (!_options.AllowUnrestrictedHostVolumes)
            {
                var permitted = allowedRoots.Any(root => IsPathWithinRootWithSeparator(resolvedHostPath, root, pathComparison));
                if (!permitted)
                {
                    throw new SandboxForbiddenException(
                        $"Host volume path '{resolvedHostPath}' is outside DockerRuntime:AllowedHostVolumeRoots.");
                }
            }

            var mountPath = NormalizeContainerPath(volume.MountPath);
            var bind = $"{resolvedHostPath}:{mountPath}";
            if (volume.ReadOnly == true)
            {
                bind += ":ro";
            }

            binds.Add(bind);
        }

        return binds;
    }

    internal static long? ConvertCpuToNanoCpus(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        value = value.Trim();
        decimal cores;
        if (value.EndsWith('m') || value.EndsWith('M'))
        {
            if (!decimal.TryParse(value[..^1], CultureInfo.InvariantCulture, out var milli) || milli <= 0)
            {
                throw new SandboxValidationException($"Invalid CPU limit '{value}'.");
            }

            cores = milli / 1000m;
        }
        else if (decimal.TryParse(value, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
        {
            cores = parsed;
        }
        else
        {
            throw new SandboxValidationException($"Invalid CPU limit '{value}'.");
        }

        return (long)Math.Round(cores * 1_000_000_000m, MidpointRounding.AwayFromZero);
    }

    internal static long? ConvertMemoryToBytes(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        value = value.Trim();
        var (numberPart, multiplier) = value switch
        {
            _ when value.EndsWith("Ti", StringComparison.OrdinalIgnoreCase) => (value[..^2], 1024L * 1024L * 1024L * 1024L),
            _ when value.EndsWith("Gi", StringComparison.OrdinalIgnoreCase) => (value[..^2], 1024L * 1024L * 1024L),
            _ when value.EndsWith("Mi", StringComparison.OrdinalIgnoreCase) => (value[..^2], 1024L * 1024L),
            _ when value.EndsWith("Ki", StringComparison.OrdinalIgnoreCase) => (value[..^2], 1024L),
            _ when value.EndsWith('T') || value.EndsWith('t') => (value[..^1], 1024L * 1024L * 1024L * 1024L),
            _ when value.EndsWith('G') || value.EndsWith('g') => (value[..^1], 1024L * 1024L * 1024L),
            _ when value.EndsWith('M') || value.EndsWith('m') => (value[..^1], 1024L * 1024L),
            _ when value.EndsWith('K') || value.EndsWith('k') => (value[..^1], 1024L),
            _ when value.EndsWith('B') || value.EndsWith('b') => (value[..^1], 1L),
            _ => (value, 1L)
        };

        if (!decimal.TryParse(numberPart, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
        {
            throw new SandboxValidationException($"Invalid memory limit '{value}'.");
        }

        return (long)Math.Round(amount * multiplier, MidpointRounding.AwayFromZero);
    }

    private static int? ExtractPublishedPort(DockerNetworkSettings? networkSettings, int containerPort)
    {
        var ports = networkSettings?.Ports;
        if (ports == null || !ports.TryGetValue($"{containerPort}/tcp", out var bindings) || bindings == null)
        {
            return null;
        }

        foreach (var binding in bindings)
        {
            if (int.TryParse(binding.HostPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hostPort) && hostPort > 0)
            {
                return hostPort;
            }
        }

        return null;
    }

    private static string? ExtractContainerIp(DockerNetworkSettings? networkSettings)
    {
        if (!string.IsNullOrWhiteSpace(networkSettings?.IpAddress))
        {
            return networkSettings.IpAddress;
        }

        if (networkSettings?.Networks != null)
        {
            foreach (var network in networkSettings.Networks.Values)
            {
                if (!string.IsNullOrWhiteSpace(network.IpAddress))
                {
                    return network.IpAddress;
                }
            }
        }

        return null;
    }

    private static SandboxRuntimeState MapState(DockerContainerState? state)
    {
        var status = state?.Status?.ToLowerInvariant();
        var isCleanStop = string.Equals(status, "exited", StringComparison.OrdinalIgnoreCase)
            && state?.OomKilled != true
            && state?.ExitCode is 0 or 143;

        var mappedState = status switch
        {
            "created" => SandboxStateNames.Creating,
            "running" => state?.Paused == true ? SandboxStateNames.Paused : SandboxStateNames.Running,
            "paused" => SandboxStateNames.Paused,
            "restarting" => SandboxStateNames.Resuming,
            "removing" => SandboxStateNames.Deleting,
            "dead" => SandboxStateNames.Error,
            "exited" => isCleanStop ? SandboxStateNames.Stopped : SandboxStateNames.Error,
            _ => SandboxStateNames.Error
        };

        var message = state?.Error;
        if (string.IsNullOrWhiteSpace(message))
        {
            if (state?.OomKilled == true)
            {
                message = "Container was killed due to out-of-memory (OOM).";
            }
            else if (isCleanStop)
            {
                message = "Container stopped.";
            }
            else if (string.Equals(status, "exited", StringComparison.OrdinalIgnoreCase))
            {
                message = $"Container exited with code {state?.ExitCode}";
            }
        }

        return new SandboxRuntimeState
        {
            State = mappedState,
            Reason = state?.OomKilled == true ? "oom" : (isCleanStop ? "stopped" : status),
            Message = message
        };
    }

    private static string MapListState(string? state)
    {
        return state?.ToLowerInvariant() switch
        {
            "created" => SandboxStateNames.Creating,
            "running" => SandboxStateNames.Running,
            "paused" => SandboxStateNames.Paused,
            "restarting" => SandboxStateNames.Resuming,
            "removing" => SandboxStateNames.Deleting,
            "exited" => SandboxStateNames.Stopped,
            "dead" => SandboxStateNames.Error,
            _ => SandboxStateNames.Error
        };
    }

    private static (string State, string Reason, string? Message)? MapEventAction(string action, string? exitCode)
    {
        return action.ToLowerInvariant() switch
        {
            "create" => (SandboxStateNames.Creating, "created", null),
            "start" => (SandboxStateNames.Running, "running", null),
            "unpause" => (SandboxStateNames.Running, "running", null),
            "pause" => (SandboxStateNames.Paused, "paused", null),
            "stop" => (SandboxStateNames.Stopped, "stopped", "Container stopped"),
            "restart" => (SandboxStateNames.Running, "running", null),
            "oom" => (SandboxStateNames.Error, "oom", "Container was killed due to out-of-memory (OOM)."),
            "die" when exitCode is "0" or "143" => (SandboxStateNames.Stopped, "stopped", $"Container stopped with code {exitCode}"),
            "die" => (SandboxStateNames.Error, "exited", string.IsNullOrWhiteSpace(exitCode) ? "Container exited." : $"Container exited with code {exitCode}"),
            "destroy" => (SandboxStateNames.Deleted, "deleted", "Container removed"),
            _ => null
        };
    }

    private static decimal? ComputeCpuPercent(DockerStatsApiResponse stats)
    {
        var currentTotal = stats.CpuStats?.CpuUsage?.TotalUsage;
        var previousTotal = stats.PreCpuStats?.CpuUsage?.TotalUsage;
        var currentSystem = stats.CpuStats?.SystemCpuUsage;
        var previousSystem = stats.PreCpuStats?.SystemCpuUsage;

        if (!currentTotal.HasValue || !previousTotal.HasValue || !currentSystem.HasValue || !previousSystem.HasValue)
        {
            return null;
        }

        if (currentTotal.Value < previousTotal.Value || currentSystem.Value <= previousSystem.Value)
        {
            return 0m;
        }

        var cpuDelta = currentTotal.Value - previousTotal.Value;
        var systemDelta = currentSystem.Value - previousSystem.Value;
        var onlineCpus = stats.CpuStats?.OnlineCpus
            ?? (uint?)stats.CpuStats?.CpuUsage?.PerCpuUsage?.Count
            ?? 1u;

        var percent = (decimal)cpuDelta / systemDelta * Math.Max(1u, onlineCpus) * 100m;
        return Math.Round(percent, 2);
    }

    private static (ulong? Usage, ulong? Limit, decimal? Percent) ComputeMemoryStats(DockerStatsApiResponse stats)
    {
        var mem = stats.MemoryStats;
        if (mem?.Usage == null)
        {
            return (null, null, null);
        }

        var rawUsage = mem.Usage.Value;
        ulong cache = 0;
        if (mem.Stats != null)
        {
            if (mem.Stats.TryGetValue("inactive_file", out var inactiveFile))
            {
                cache = inactiveFile;
            }
            else if (mem.Stats.TryGetValue("cache", out var legacyCache))
            {
                cache = legacyCache;
            }
        }

        var effectiveUsage = rawUsage > cache ? rawUsage - cache : rawUsage;
        var limit = mem.Limit is > 0 ? mem.Limit : null;
        decimal? percent = limit.HasValue && limit.Value > 0
            ? Math.Round((decimal)effectiveUsage / limit.Value * 100m, 2)
            : null;

        return (effectiveUsage, limit, percent);
    }

    private static string FormatBytes(ulong bytes)
    {
        const double kib = 1024d;
        const double mib = kib * 1024d;
        const double gib = mib * 1024d;

        if (bytes >= gib)
        {
            return $"{bytes / gib:0.##}GiB";
        }

        if (bytes >= mib)
        {
            return $"{bytes / mib:0.##}MiB";
        }

        if (bytes >= kib)
        {
            return $"{bytes / kib:0.##}KiB";
        }

        return $"{bytes}B";
    }

    private async Task TryResizeExecAsync(string execId, int rows, int cols, CancellationToken cancellationToken)
    {
        try
        {
            await _client.ResizeExecAsync(execId, rows, cols, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Failed to resize exec {ExecId} to {Cols}x{Rows}.", execId, cols, rows);
        }
    }

    private static async Task PumpRawStreamToWebSocketAsync(Stream stream, WebSocket webSocket, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        while (!cancellationToken.IsCancellationRequested && webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
            if (read <= 0)
            {
                break;
            }

            await webSocket.SendAsync(buffer.AsMemory(0, read), WebSocketMessageType.Text, true, cancellationToken);
        }
    }

    private static async Task PumpWebSocketToPtyStreamAsync(
        WebSocket webSocket,
        Stream ptyStream,
        Func<int, int, Task> resizeCallback,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        while (!cancellationToken.IsCancellationRequested && webSocket.State == WebSocketState.Open)
        {
            using var messageBuffer = new MemoryStream();
            bool endOfMessage;
            do
            {
                var result = await webSocket.ReceiveAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                messageBuffer.Write(buffer, 0, result.Count);
                endOfMessage = result.EndOfMessage;
            }
            while (!endOfMessage);

            var text = Encoding.UTF8.GetString(messageBuffer.GetBuffer(), 0, (int)messageBuffer.Length);
            if (await TryHandleTerminalClientMessageAsync(text, ptyStream, resizeCallback, cancellationToken))
            {
                continue;
            }

            var bytes = Encoding.UTF8.GetBytes(text);
            await ptyStream.WriteAsync(bytes, cancellationToken);
            await ptyStream.FlushAsync(cancellationToken);
        }
    }

    private static async Task<bool> TryHandleTerminalClientMessageAsync(
        string payload,
        Stream ptyStream,
        Func<int, int, Task> resizeCallback,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payload) || payload[0] != '{')
        {
            return false;
        }

        TerminalClientMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<TerminalClientMessage>(payload, JsonOptions);
        }
        catch (JsonException)
        {
            return false;
        }

        if (message == null)
        {
            return false;
        }

        if (string.Equals(message.Type, "input", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(message.Data))
            {
                var bytes = Encoding.UTF8.GetBytes(message.Data);
                await ptyStream.WriteAsync(bytes, cancellationToken);
                await ptyStream.FlushAsync(cancellationToken);
            }

            return true;
        }

        if (string.Equals(message.Type, "resize", StringComparison.OrdinalIgnoreCase))
        {
            if (message.Cols is > 0 && message.Rows is > 0)
            {
                await resizeCallback(message.Cols.Value, message.Rows.Value);
            }

            return true;
        }

        return false;
    }

    private static async Task CloseWebSocketQuietlyAsync(WebSocket webSocket, string reason)
    {
        if (webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                await webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, reason, CancellationToken.None);
            }
            catch
            {
            }
        }
    }

    private static async Task CopyWithLimitAsync(Stream source, Stream destination, long maxBytes, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            total += read;
            if (maxBytes > 0 && total > maxBytes)
            {
                throw new SandboxValidationException($"File exceeds maximum allowed size of {maxBytes} bytes.");
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private static bool IsPathWithinRoot(string candidatePath, string rootPath, StringComparison comparison)
    {
        var normalizedRoot = EnsureTrailingSeparator(rootPath);
        return IsPathWithinRootWithSeparator(candidatePath, normalizedRoot, comparison);
    }

    private static bool IsPathWithinRootWithSeparator(string candidatePath, string rootWithTrailingSep, StringComparison comparison)
    {
        var trimmedRoot = rootWithTrailingSep.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(candidatePath, trimmedRoot, comparison)
               || candidatePath.StartsWith(rootWithTrailingSep, comparison);
    }

    private static string EnsureTrailingSeparator(string path)
    {
        return path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;
    }

    private static bool ContainsNoSuchPath(string message)
    {
        return message.Contains("Could not find the file", StringComparison.OrdinalIgnoreCase)
               || message.Contains("No such file or directory", StringComparison.OrdinalIgnoreCase)
               || message.Contains("file does not exist", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeContainerPath(string path)
    {
        var normalized = string.IsNullOrWhiteSpace(path) ? "/" : path.Trim();
        normalized = normalized.Replace('\\', '/');
        if (!normalized.StartsWith('/'))
        {
            normalized = "/" + normalized;
        }

        return normalized.Length > 1 ? normalized.TrimEnd('/') : normalized;
    }

    private static string GetParentContainerDirectory(string normalizedPath)
    {
        var index = normalizedPath.LastIndexOf('/');
        return index <= 0 ? "/" : normalizedPath[..index];
    }

    private static string CombineContainerPath(string parent, string child)
    {
        var normalizedParent = NormalizeContainerPath(parent);
        return normalizedParent == "/"
            ? "/" + child.TrimStart('/')
            : normalizedParent + "/" + child.TrimStart('/');
    }

    private static string EscapeShellArgument(string value)
    {
        return $"'{value.Replace("'", "'\\''")}'";
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _client.Dispose();
        }
    }

    private readonly record struct ContainerQoSValues(
        long? CpuShares,
        long? MemoryReservation,
        long? MemorySwap,
        int? OomScoreAdj);

    private static string? ResolvePoolTier(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata == null)
        {
            return null;
        }

        if (metadata.TryGetValue("pool", out var pool) && !string.IsNullOrWhiteSpace(pool))
        {
            return pool.Trim();
        }

        foreach (var (key, value) in metadata)
        {
            if (string.Equals(key, "pool", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private ContainerQoSValues ResolveContainerQoS(string? poolTier, long? memoryBytes)
    {
        var defaultSwap = memoryBytes.HasValue && _options.Security.DisableSwap
            ? memoryBytes.Value
            : (long?)null;

        var qos = _options.QoS;
        if (!qos.Enabled)
        {
            return new ContainerQoSValues(null, null, defaultSwap, null);
        }

        var isFree = string.Equals(poolTier, "free", StringComparison.OrdinalIgnoreCase);
        var isPaid = string.Equals(poolTier, "paid", StringComparison.OrdinalIgnoreCase);

        long? cpuShares = isFree
            ? (qos.FreePoolCpuShares > 0 ? qos.FreePoolCpuShares : null)
            : isPaid
                ? (qos.PaidPoolCpuShares > 0 ? qos.PaidPoolCpuShares : null)
                : (qos.DefaultCpuShares > 0 ? qos.DefaultCpuShares : null);

        int? oomScoreAdj = isFree
            ? Math.Clamp(qos.FreePoolOomScoreAdj, -1000, 1000)
            : isPaid
                ? Math.Clamp(qos.PaidPoolOomScoreAdj, -1000, 1000)
                : Math.Clamp(qos.DefaultOomScoreAdj, -1000, 1000);

        long? memoryReservation = null;
        if (isFree && memoryBytes.HasValue && qos.FreePoolMemoryReservationRatio is > 0 and < 1)
        {
            const long minReservationBytes = 64L * 1024L * 1024L;
            var computed = (long)(memoryBytes.Value * qos.FreePoolMemoryReservationRatio);
            if (memoryBytes.Value > minReservationBytes)
            {
                memoryReservation = Math.Clamp(computed, minReservationBytes, memoryBytes.Value - (1024L * 1024L));
            }
        }

        long? memorySwap = defaultSwap;
        if (isFree && memoryBytes.HasValue && qos.FreePoolSwapMultiplier > 1.0)
        {
            memorySwap = (long)(memoryBytes.Value * qos.FreePoolSwapMultiplier);
        }

        return new ContainerQoSValues(cpuShares, memoryReservation, memorySwap, oomScoreAdj);
    }

    private sealed class TerminalClientMessage
    {
        public string? Type { get; set; }
        public string? Data { get; set; }
        public int? Cols { get; set; }
        public int? Rows { get; set; }
    }
}
