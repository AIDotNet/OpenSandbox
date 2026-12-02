using Microsoft.Extensions.Options;
using OpenSandbox.Abstractions;
using OpenSandbox.Abstractions.Contracts;
using OpenSandbox.Abstractions.Services;
using OpenSandbox.Contracts;
using OpenSandbox.Server.Options;
using OpenSandbox.Server.Proxy;

namespace OpenSandbox.Server.Services;

public sealed class OpenSandboxService(
    ISandboxRuntime runtime,
    ISandboxStore store,
    IOptions<OpenSandboxServerOptions> options,
    ILogger<OpenSandboxService> logger,
    SignedProxyUrlService signedProxyUrlService)
{
    private readonly OpenSandboxServerOptions _options = options.Value;
    private volatile bool _eventSyncActive;

    public bool IsEventSyncActive => _eventSyncActive;

    public void MarkEventSyncActive(bool active) => _eventSyncActive = active;

    public async Task ReconcileFromRuntimeAsync(CancellationToken cancellationToken)
    {
        var containers = await runtime.ListManagedContainersAsync(cancellationToken);
        var bySandboxId = containers
            .Where(static c => !string.IsNullOrWhiteSpace(c.SandboxId))
            .GroupBy(static c => c.SandboxId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase);

        var records = await store.ListAsync(cancellationToken);
        var knownSandboxIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var record in records)
        {
            knownSandboxIds.Add(record.Id);
            if (bySandboxId.TryGetValue(record.Id, out var container))
            {
                if (ApplyStateChange(record, container.ContainerId, container.State, container.Reason, container.Message))
                {
                    await store.UpsertAsync(record, cancellationToken);
                }
            }
            else if (ApplyStateChange(record, record.ContainerId, SandboxStateNames.Deleted, SandboxStateNames.Deleted, "Container not found"))
            {
                await store.UpsertAsync(record, cancellationToken);
            }
        }

        foreach (var container in containers)
        {
            if (string.IsNullOrWhiteSpace(container.SandboxId) || !knownSandboxIds.Contains(container.SandboxId))
            {
                logger.LogWarning(
                    "Detected orphaned managed container {ContainerName} ({ContainerId}) for sandbox '{SandboxId}' not present in store.",
                    container.ContainerName,
                    container.ContainerId,
                    container.SandboxId);
            }
        }
    }

    public async Task ApplyRuntimeEventAsync(SandboxRuntimeEvent runtimeEvent, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(runtimeEvent.State))
        {
            return;
        }

        SandboxRecord? record = null;
        if (!string.IsNullOrWhiteSpace(runtimeEvent.SandboxId))
        {
            record = await store.GetAsync(runtimeEvent.SandboxId, cancellationToken);
        }

        if (record == null && !string.IsNullOrWhiteSpace(runtimeEvent.ContainerName))
        {
            var records = await store.ListAsync(cancellationToken);
            record = records.FirstOrDefault(r =>
                string.Equals(r.ContainerName, runtimeEvent.ContainerName, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(runtimeEvent.ContainerId)
                    && string.Equals(r.ContainerId, runtimeEvent.ContainerId, StringComparison.OrdinalIgnoreCase)));
        }

        if (record == null)
        {
            return;
        }

        var updated = ApplyStateChange(
            record,
            runtimeEvent.ContainerId ?? record.ContainerId,
            runtimeEvent.State,
            runtimeEvent.Reason,
            runtimeEvent.Message);

        if (updated)
        {
            await store.UpsertAsync(record, cancellationToken);
            logger.LogDebug(
                "Updated sandbox {SandboxId} state via runtime event '{Action}' -> {State}.",
                record.Id,
                runtimeEvent.Action,
                record.LastKnownState);
        }
    }

    private static string? ValidateHostname(string? hostname)
    {
        if (string.IsNullOrWhiteSpace(hostname))
        {
            return null;
        }

        var trimmed = hostname.Trim();
        // RFC 1123 DNS label: Docker writes it into /etc/hostname, and a malformed value breaks container startup.
        if (trimmed.Length > 63
            || !trimmed.All(static c => char.IsAsciiLetterOrDigit(c) || c == '-')
            || trimmed[0] == '-'
            || trimmed[^1] == '-')
        {
            throw new SandboxValidationException("hostname must be a valid DNS label (1-63 chars, letters/digits/hyphens, not starting or ending with a hyphen).");
        }

        return trimmed;
    }

    public async Task<CreateSandboxResponse> CreateAsync(CreateSandboxRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Image?.Uri))
        {
            throw new SandboxValidationException("image.uri is required.");
        }

        var hostname = ValidateHostname(request.Hostname);

        var neverExpires = request.NeverExpires;
        int? timeoutSeconds = neverExpires ? null : request.Timeout > 0 ? request.Timeout : 600;
        var createdAt = DateTimeOffset.UtcNow;
        var record = new SandboxRecord
        {
            Id = Guid.NewGuid().ToString(),
            ContainerName = $"opensandbox-{Guid.NewGuid():N}",
            Image = request.Image.Uri,
            Entrypoint = request.Entrypoint?.Where(static x => !string.IsNullOrWhiteSpace(x)).ToList() ?? new List<string>(),
            Metadata = request.Metadata == null ? null : new Dictionary<string, string>(request.Metadata),
            Env = request.Env == null ? null : new Dictionary<string, string>(request.Env),
            Volumes = request.Volumes?.Select(MapVolume).ToList(),
            NetworkPolicy = request.NetworkPolicy == null
                ? null
                : new SandboxNetworkPolicy
                {
                    DefaultAction = request.NetworkPolicy.DefaultAction ?? string.Empty,
                    BlockCloudMetadata = request.NetworkPolicy.BlockCloudMetadata,
                    EgressRules = request.NetworkPolicy.EgressRules?.Select(static r => new SandboxNetworkRule
                    {
                        Action = r.Action,
                        Target = r.Target
                    }).ToList()
                },
            ResourceLimits = request.ResourceLimits == null
                ? null
                : new SandboxResourceLimits
                {
                    Cpu = request.ResourceLimits.Cpu,
                    Memory = request.ResourceLimits.Memory,
                    PidsLimit = request.ResourceLimits.PidsLimit,
                    StorageSize = request.ResourceLimits.StorageSize
                },
            Runtime = string.IsNullOrWhiteSpace(request.Runtime) ? null : request.Runtime.Trim(),
            RestartPolicy = string.IsNullOrWhiteSpace(request.RestartPolicy) ? null : request.RestartPolicy.Trim(),
            Hostname = hostname,
            TimeoutSeconds = timeoutSeconds,
            NeverExpires = neverExpires,
            CreatedAt = createdAt,
            ExpiresAt = timeoutSeconds == null ? null : createdAt.AddSeconds(timeoutSeconds.Value)
        };

        var containerId = await runtime.CreateAsync(record, cancellationToken);
        record.ContainerId = containerId;
        await RefreshRecordAsync(record, cancellationToken);
        await store.UpsertAsync(record, cancellationToken);

        return ToCreateResponse(record);
    }

    public async Task<ListSandboxesResponse> ListAsync(int page, int pageSize, IReadOnlyCollection<string> states, IReadOnlyDictionary<string, string> metadataFilters, CancellationToken cancellationToken)
    {
        await DeleteExpiredAsync(cancellationToken);
        var records = (await store.ListAsync(cancellationToken)).ToList();

        // When Docker Events live sync is active, rely on the event-updated store instead of N sequential inspects.
        if (!_eventSyncActive)
        {
            foreach (var record in records)
            {
                await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
            }
        }

        IEnumerable<SandboxRecord> query = records;
        if (states.Count > 0)
        {
            query = query.Where(x => states.Contains(x.LastKnownState ?? string.Empty, StringComparer.OrdinalIgnoreCase));
        }

        foreach (var filter in metadataFilters)
        {
            query = query.Where(x => x.Metadata != null
                                     && x.Metadata.TryGetValue(filter.Key, out var value)
                                     && string.Equals(value, filter.Value, StringComparison.OrdinalIgnoreCase));
        }

        var normalizedPage = Math.Max(page, 1);
        var normalizedPageSize = Math.Clamp(pageSize, 1, 200);
        var totalItems = query.Count();
        var items = query
            .Skip((normalizedPage - 1) * normalizedPageSize)
            .Take(normalizedPageSize)
            .Select(ToInfoResponse)
            .ToList();

        return new ListSandboxesResponse
        {
            Items = items,
            Pagination = new PaginationInfo
            {
                Page = normalizedPage,
                PageSize = normalizedPageSize,
                TotalItems = totalItems,
                TotalPages = totalItems == 0 ? 0 : (int)Math.Ceiling(totalItems / (double)normalizedPageSize),
                HasNextPage = normalizedPage * normalizedPageSize < totalItems
            }
        };
    }

    public async Task<SandboxInfoResponse?> GetAsync(string id, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        if (!_eventSyncActive || string.IsNullOrWhiteSpace(record.LastKnownState))
        {
            await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        }

        return ToInfoResponse(record);
    }

    public async Task<SandboxUsageResponse?> GetUsageAsync(string id, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        if (!string.Equals(record.LastKnownState, SandboxStateNames.Running, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var stats = await runtime.GetUsageAsync(record.ContainerName, cancellationToken);
        if (stats == null)
        {
            return null;
        }

        return new SandboxUsageResponse
        {
            CpuPercent = stats.CpuPercent,
            MemoryPercent = stats.MemoryPercent,
            CpuLimit = record.ResourceLimits?.Cpu,
            MemoryUsage = stats.MemoryUsage,
            MemoryLimit = record.ResourceLimits?.Memory ?? stats.MemoryLimit,
            CollectedAt = stats.CollectedAt
        };
    }

    public async Task<ExecuteCommandResponse?> ExecuteCommandAsync(string id, ExecuteCommandRequest request, CancellationToken cancellationToken)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Command))
        {
            throw new SandboxValidationException("command is required.");
        }

        if (request.TimeoutSeconds is <= 0)
        {
            throw new SandboxValidationException("timeoutSeconds must be greater than zero.");
        }

        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        if (!string.Equals(record.LastKnownState, SandboxStateNames.Running, StringComparison.OrdinalIgnoreCase))
        {
            throw new SandboxConflictException("Only running sandboxes support command execution.");
        }

        var runtimeRequest = new SandboxCommandRequest
        {
            Command = request.Command,
            WorkingDirectory = request.WorkingDirectory,
            Env = request.Env,
            TimeoutSeconds = request.TimeoutSeconds,
            User = request.User
        };

        var result = await runtime.ExecuteAsync(record.ContainerName, runtimeRequest, cancellationToken);
        return result == null
            ? null
            : new ExecuteCommandResponse
            {
                ExitCode = result.ExitCode,
                StdOut = result.StdOut,
                StdErr = result.StdErr
            };
    }

    public async Task<(string ContainerName, SandboxCommandRequest RuntimeRequest)?> PrepareCommandStreamAsync(
        string id,
        ExecuteCommandRequest request,
        CancellationToken cancellationToken)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Command))
        {
            throw new SandboxValidationException("command is required.");
        }

        if (request.TimeoutSeconds is <= 0)
        {
            throw new SandboxValidationException("timeoutSeconds must be greater than zero.");
        }

        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        if (!string.Equals(record.LastKnownState, SandboxStateNames.Running, StringComparison.OrdinalIgnoreCase))
        {
            throw new SandboxConflictException("Only running sandboxes support command execution.");
        }

        return (record.ContainerName, new SandboxCommandRequest
        {
            Command = request.Command,
            WorkingDirectory = request.WorkingDirectory,
            Env = request.Env,
            TimeoutSeconds = request.TimeoutSeconds,
            User = request.User
        });
    }

    public async Task<SearchFilesResponse?> SearchFilesAsync(string id, SearchFilesRequest request, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        var matches = await runtime.SearchFilesAsync(
            record.ContainerName,
            new SandboxFileSearchRequest
            {
                RootPath = string.IsNullOrWhiteSpace(request.RootPath) ? "/" : request.RootPath,
                NamePattern = request.NamePattern,
                ContentPattern = request.ContentPattern,
                MaxResults = request.MaxResults
            },
            cancellationToken);

        return new SearchFilesResponse
        {
            RootPath = string.IsNullOrWhiteSpace(request.RootPath) ? "/" : request.RootPath,
            Matches = matches.Select(static m => new FileSearchMatchResponse
            {
                Path = m.Path,
                LineNumber = m.LineNumber,
                LineText = m.LineText
            }).ToList()
        };
    }

    public async Task<SandboxFileReadResult?> ReadFileRawAsync(string id, string path, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        return await runtime.ReadFileAsync(record.ContainerName, path, cancellationToken);
    }

    public async Task<bool> WriteFileRawAsync(string id, string path, byte[] content, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return false;
        }

        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        await runtime.WriteFileAsync(record.ContainerName, path, content, cancellationToken);
        return true;
    }

    public async Task<string> RenderPrometheusMetricsAsync(CancellationToken cancellationToken)
    {
        var records = await store.ListAsync(cancellationToken);
        var byState = records
            .GroupBy(static r => r.LastKnownState ?? SandboxStateNames.Creating, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("# HELP opensandbox_sandboxes_total Total sandboxes currently tracked by this server.");
        sb.AppendLine("# TYPE opensandbox_sandboxes_total gauge");
        sb.AppendLine($"opensandbox_sandboxes_total {records.Count}");
        sb.AppendLine("# HELP opensandbox_sandboxes_by_state Sandboxes grouped by current state.");
        sb.AppendLine("# TYPE opensandbox_sandboxes_by_state gauge");
        foreach (var (state, count) in byState.OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine($"opensandbox_sandboxes_by_state{{state=\"{state}\"}} {count}");
        }

        sb.AppendLine("# HELP opensandbox_event_sync_active Whether live Docker Events sync is currently active (1=active, 0=fallback).");
        sb.AppendLine("# TYPE opensandbox_event_sync_active gauge");
        sb.AppendLine($"opensandbox_event_sync_active {(_eventSyncActive ? 1 : 0)}");
        return sb.ToString();
    }

    public async Task<string?> GetTerminalContainerNameAsync(string id, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        return string.Equals(record.LastKnownState, SandboxStateNames.Running, StringComparison.OrdinalIgnoreCase)
            ? record.ContainerName
            : null;
    }

    public async Task<ListFilesResponse?> ListFilesAsync(string id, string path, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        var entries = await runtime.ListFilesAsync(record.ContainerName, path, cancellationToken);
        return new ListFilesResponse
        {
            Path = string.IsNullOrWhiteSpace(path) ? "/" : path,
            Entries = entries.Select(static entry => new FileEntryResponse
            {
                Name = entry.Name,
                Path = entry.Path,
                IsDirectory = entry.IsDirectory,
                SizeBytes = entry.SizeBytes,
                LastModifiedAt = entry.LastModifiedAt
            }).ToList()
        };
    }

    public async Task<ReadFileResponse?> ReadFileAsync(string id, string path, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        var file = await runtime.ReadFileAsync(record.ContainerName, path, cancellationToken);
        if (file == null)
        {
            return null;
        }

        return new ReadFileResponse
        {
            Path = file.Path,
            FileName = file.FileName,
            ContentBase64 = Convert.ToBase64String(file.Content)
        };
    }

    public async Task<bool> WriteFileAsync(string id, WriteFileRequest request, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return false;
        }

        byte[] content;
        try
        {
            content = string.IsNullOrWhiteSpace(request.ContentBase64) ? [] : Convert.FromBase64String(request.ContentBase64);
        }
        catch (FormatException ex)
        {
            throw new SandboxValidationException("contentBase64 is not valid Base64.", innerException: ex);
        }

        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        await runtime.WriteFileAsync(record.ContainerName, request.Path, content, cancellationToken);
        return true;
    }

    public async Task<bool> CreateDirectoryAsync(string id, CreateDirectoryRequest request, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return false;
        }

        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        await runtime.CreateDirectoryAsync(record.ContainerName, request.Path, cancellationToken);
        return true;
    }

    public async Task<bool> MovePathAsync(string id, MovePathRequest request, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return false;
        }

        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        await runtime.MovePathAsync(record.ContainerName, request.SourcePath, request.DestinationPath, cancellationToken);
        return true;
    }

    public async Task<bool> CopyPathAsync(string id, CopyPathRequest request, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return false;
        }

        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        await runtime.CopyPathAsync(record.ContainerName, request.SourcePath, request.DestinationPath, cancellationToken);
        return true;
    }

    public async Task<bool> DeletePathAsync(string id, string path, bool recursive, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return false;
        }

        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        await runtime.DeletePathAsync(record.ContainerName, path, recursive, cancellationToken);
        return true;
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken cancellationToken)
    {
        var record = await store.GetAsync(id, cancellationToken);
        if (record == null)
        {
            return false;
        }

        await runtime.DeleteAsync(record.ContainerName, cancellationToken);
        await store.RemoveAsync(id, cancellationToken);
        return true;
    }

    public async Task<SandboxInfoResponse?> PauseAsync(string id, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        await runtime.PauseAsync(record.ContainerName, cancellationToken);
        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        return ToInfoResponse(record);
    }

    public async Task<SandboxInfoResponse?> ResumeAsync(string id, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        await runtime.ResumeAsync(record.ContainerName, cancellationToken);
        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        return ToInfoResponse(record);
    }

    public async Task<SandboxInfoResponse?> StopAsync(string id, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        var effectiveTimeout = timeoutSeconds > 0 ? timeoutSeconds : 10;
        await runtime.StopAsync(record.ContainerName, effectiveTimeout, cancellationToken);
        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        return ToInfoResponse(record);
    }

    public async Task<SandboxInfoResponse?> StartAsync(string id, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        await runtime.StartAsync(record.ContainerName, cancellationToken);
        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        return ToInfoResponse(record);
    }

    public async Task<SandboxInfoResponse?> UpdateResourcesAsync(string id, UpdateSandboxResourcesRequest request, CancellationToken cancellationToken)
    {
        if (request == null)
        {
            throw new SandboxValidationException("Resource limits payload is required.");
        }

        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        var limits = new SandboxResourceLimits
        {
            Cpu = request.Cpu,
            Memory = request.Memory,
            PidsLimit = request.PidsLimit
        };

        await runtime.UpdateResourcesAsync(record.ContainerName, limits, cancellationToken);
        record.ResourceLimits ??= new SandboxResourceLimits();
        if (!string.IsNullOrWhiteSpace(request.Cpu))
        {
            record.ResourceLimits.Cpu = request.Cpu.Trim();
        }

        if (!string.IsNullOrWhiteSpace(request.Memory))
        {
            record.ResourceLimits.Memory = request.Memory.Trim();
        }

        if (request.PidsLimit is > 0)
        {
            record.ResourceLimits.PidsLimit = request.PidsLimit;
        }

        await store.UpsertAsync(record, cancellationToken);
        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        return ToInfoResponse(record);
    }

    public async Task<SandboxInfoResponse?> RestartAsync(string id, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        await runtime.RestartAsync(record.ContainerName, cancellationToken);
        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        return ToInfoResponse(record);
    }

    public async Task<CreateSandboxSnapshotResponse?> CreateSnapshotAsync(
        string id,
        CreateSandboxSnapshotRequest request,
        CancellationToken cancellationToken)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Repository))
        {
            throw new SandboxValidationException("repository is required.");
        }

        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        var snapshot = await runtime.SnapshotAsync(
            record.ContainerName,
            new SandboxSnapshotRequest
            {
                Repository = request.Repository,
                Tag = string.IsNullOrWhiteSpace(request.Tag) ? $"sb-{record.Id[..Math.Min(8, record.Id.Length)]}" : request.Tag,
                Comment = request.Comment,
                PauseContainer = request.PauseContainer
            },
            cancellationToken);

        return snapshot == null
            ? null
            : new CreateSandboxSnapshotResponse
            {
                ImageId = snapshot.ImageId,
                ImageUri = snapshot.ImageUri,
                CreatedAt = snapshot.CreatedAt
            };
    }

    public async Task<RenewSandboxExpirationResponse?> RenewAsync(string id, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        if (record.NeverExpires)
        {
            return new RenewSandboxExpirationResponse
            {
                ExpiresAt = null,
                NeverExpires = true
            };
        }

        if (expiresAt <= DateTimeOffset.UtcNow)
        {
            throw new SandboxValidationException("expiresAt must be later than now.");
        }

        record.ExpiresAt = expiresAt;
        await store.UpsertAsync(record, cancellationToken);
        return new RenewSandboxExpirationResponse
        {
            ExpiresAt = record.ExpiresAt,
            NeverExpires = false
        };
    }

    public async Task<EndpointResponse?> GetEndpointAsync(string id, int port, bool useServerProxy, HttpContext httpContext, CancellationToken cancellationToken)
    {
        if (port is < 1 or > 65535)
        {
            throw new SandboxValidationException("port must be between 1 and 65535.");
        }

        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        if (!string.Equals(record.LastKnownState, SandboxStateNames.Running, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(record.LastKnownState, SandboxStateNames.Paused, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (useServerProxy)
        {
            var access = signedProxyUrlService.CreateAccess(httpContext, record.Id, port);
            return new EndpointResponse
            {
                EndpointAddress = access.EndpointAddress,
                Url = access.AbsoluteUrl,
                Headers = BuildAuthHeaders(httpContext),
                ExpiresAt = access.ExpiresAt
            };
        }

        var publishedPort = await runtime.GetPublishedPortAsync(record.ContainerName, port, cancellationToken);
        if (publishedPort == null)
        {
            return null;
        }

        var host = string.IsNullOrWhiteSpace(_options.EndpointHost)
            ? httpContext.Request.Host.Host
            : _options.EndpointHost;
        var endpointAddress = $"{host}:{publishedPort.Value}";
        return new EndpointResponse
        {
            EndpointAddress = endpointAddress,
            Url = $"{httpContext.Request.Scheme}://{endpointAddress}",
            Headers = BuildAuthHeaders(httpContext)
        };
    }

    public async Task<string?> ResolveProxyDestinationAsync(string id, int port, CancellationToken cancellationToken)
    {
        if (port is < 1 or > 65535)
        {
            return null;
        }

        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        var target = await runtime.ResolveProxyTargetAsync(record.ContainerName, port, _options.ProxyUpstreamHost, cancellationToken);
        return target?.BaseUri;
    }

    public async Task<ThrottleSandboxResponse?> ThrottleAsync(string id, int? bandwidthMbps, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        var result = await runtime.ThrottleAsync(record.ContainerName, bandwidthMbps, cancellationToken);
        if (result == null)
        {
            return null;
        }

        return new ThrottleSandboxResponse
        {
            SandboxId = record.Id,
            BandwidthMbps = result.BandwidthMbps,
            AppliedOnHost = result.AppliedOnHost,
            InterfaceName = result.InterfaceName,
            Message = result.Message
        };
    }

    public async Task<SandboxEgressProxyResponse?> SetEgressProxyAsync(string id, string? proxyUrl, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        var result = await runtime.SetEgressProxyAsync(record.ContainerName, proxyUrl, cancellationToken);
        if (result == null)
        {
            return null;
        }

        return new SandboxEgressProxyResponse
        {
            SandboxId = record.Id,
            ProxyUrl = string.IsNullOrWhiteSpace(proxyUrl) ? null : proxyUrl,
            AppliedOnHost = result.AppliedOnHost,
            Message = result.Message
        };
    }

    public async Task<SandboxLogsResponse?> GetLogsAsync(string id, int tail, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        var lines = await runtime.GetLogsAsync(record.ContainerName, tail, cancellationToken);
        return lines == null ? null : new SandboxLogsResponse { Lines = lines.ToList() };
    }

    public async Task<string?> GetLogsContainerNameAsync(string id, CancellationToken cancellationToken)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        await RefreshRecordAsync(record, cancellationToken, saveIfChanged: true);
        return record.ContainerName;
    }

    public async Task DeleteExpiredAsync(CancellationToken cancellationToken)
    {
        var records = await store.ListAsync(cancellationToken);
        var expired = records.Where(static x => !x.NeverExpires && x.ExpiresAt.HasValue && x.ExpiresAt.Value <= DateTimeOffset.UtcNow).ToList();
        foreach (var item in expired)
        {
            try
            {
                await runtime.DeleteAsync(item.ContainerName, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to delete expired sandbox {SandboxId}.", item.Id);
            }

            await store.RemoveAsync(item.Id, cancellationToken);
        }
    }

    private async Task<SandboxRecord?> GetActiveRecordAsync(string id, CancellationToken cancellationToken)
    {
        var record = await store.GetAsync(id, cancellationToken);
        if (record == null)
        {
            return null;
        }

        if (!record.NeverExpires && record.ExpiresAt.HasValue && record.ExpiresAt.Value <= DateTimeOffset.UtcNow)
        {
            await DeleteAsync(id, cancellationToken);
            return null;
        }

        return record;
    }

    private async Task RefreshRecordAsync(SandboxRecord record, CancellationToken cancellationToken, bool saveIfChanged = false)
    {
        var state = await runtime.InspectAsync(record.ContainerName, cancellationToken);
        bool changed;
        if (state == null)
        {
            changed = ApplyStateChange(record, record.ContainerId, SandboxStateNames.Deleted, SandboxStateNames.Deleted, "Container not found");
        }
        else
        {
            changed = ApplyStateChange(record, state.ContainerId, state.State, state.Reason, state.Message);
        }

        if (saveIfChanged && changed)
        {
            await store.UpsertAsync(record, cancellationToken);
        }
    }

    private static bool ApplyStateChange(SandboxRecord record, string? containerId, string state, string? reason, string? message)
    {
        var changed = !string.Equals(record.ContainerId, containerId, StringComparison.Ordinal)
                      || !string.Equals(record.LastKnownState, state, StringComparison.Ordinal)
                      || !string.Equals(record.LastKnownReason, reason, StringComparison.Ordinal)
                      || !string.Equals(record.LastKnownMessage, message, StringComparison.Ordinal);

        if (!changed)
        {
            return false;
        }

        record.ContainerId = containerId;
        record.LastKnownState = state;
        record.LastKnownReason = reason;
        record.LastKnownMessage = message;
        return true;
    }

    private static Dictionary<string, string>? BuildAuthHeaders(HttpContext httpContext)
    {
        if (!httpContext.Items.TryGetValue("OpenSandbox.AuthHeaderName", out var headerName)
            || !httpContext.Items.TryGetValue("OpenSandbox.AuthHeaderValue", out var headerValue))
        {
            return null;
        }

        var name = headerName?.ToString();
        var value = headerValue?.ToString();
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return new Dictionary<string, string>
        {
            [name] = value
        };
    }

    private static SandboxVolumeSpec MapVolume(VolumeSpec volume)
    {
        return new SandboxVolumeSpec
        {
            Name = volume.Name,
            MountPath = volume.MountPath,
            ReadOnly = volume.ReadOnly,
            SubPath = volume.SubPath,
            Host = volume.Host == null ? null : new SandboxHostVolume
            {
                Path = volume.Host.Path
            },
            Managed = volume.Managed == null ? null : new SandboxManagedVolume
            {
                Name = volume.Managed.Name,
                SizeGb = volume.Managed.SizeGb,
                S3SyncPolicy = volume.Managed.S3SyncPolicy
            }
        };
    }

    private static CreateSandboxResponse ToCreateResponse(SandboxRecord record)
    {
        return new CreateSandboxResponse
        {
            Id = record.Id,
            Status = ToStatus(record),
            ContainerId = record.ContainerId,
            Metadata = record.Metadata == null ? null : new Dictionary<string, string>(record.Metadata),
            CreatedAt = record.CreatedAt,
            ExpiresAt = record.ExpiresAt,
            NeverExpires = record.NeverExpires,
            Entrypoint = record.Entrypoint.ToList(),
            NetworkPolicy = MapNetworkPolicy(record)
        };
    }

    private static SandboxInfoResponse ToInfoResponse(SandboxRecord record)
    {
        return new SandboxInfoResponse
        {
            Id = record.Id,
            ContainerId = record.ContainerId,
            Image = new ImageSpec { Uri = record.Image },
            Entrypoint = record.Entrypoint.ToList(),
            Metadata = record.Metadata == null ? null : new Dictionary<string, string>(record.Metadata),
            Status = ToStatus(record),
            CreatedAt = record.CreatedAt,
            ExpiresAt = record.ExpiresAt,
            NeverExpires = record.NeverExpires,
            NetworkPolicy = MapNetworkPolicy(record)
        };
    }

    private static NetworkPolicy? MapNetworkPolicy(SandboxRecord record)
    {
        return record.NetworkPolicy == null
            ? null
            : new NetworkPolicy
            {
                DefaultAction = record.NetworkPolicy.DefaultAction,
                BlockCloudMetadata = record.NetworkPolicy.BlockCloudMetadata,
                EgressRules = record.NetworkPolicy.EgressRules?.Select(static r => new NetworkRule
                {
                    Action = r.Action,
                    Target = r.Target
                }).ToList()
            };
    }

    private static SandboxStatus ToStatus(SandboxRecord record)
    {
        return new SandboxStatus
        {
            State = record.LastKnownState ?? SandboxStateNames.Creating,
            Reason = record.LastKnownReason,
            Message = record.LastKnownMessage
        };
    }
}
