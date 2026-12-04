using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenSandbox.Abstractions;
using OpenSandbox.Contracts;
using OpenSandbox.ControlPlane.Contracts;
using OpenSandbox.ControlPlane.Data;
using OpenSandbox.ControlPlane.Domain;
using OpenSandbox.ControlPlane.Options;

namespace OpenSandbox.ControlPlane.Services;

public sealed record CallerIdentity(
    Guid ApiKeyId,
    string ActorName,
    PlatformRole Role,
    Guid? TenantId);

public sealed partial class InstanceOrchestrationService(
    ControlPlaneDbContext dbContext,
    NodeScheduler scheduler,
    ISandboxNodeGateway nodeGateway,
    WarmPoolService warmPoolService,
    SecretProtectionService secretProtection,
    PreviewRoutingService previewRouting,
    AuditLogService auditLog,
    IOptions<ControlPlaneOptions> optionsAccessor,
    NodeTelemetryRegistry? telemetryRegistry = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<SandboxInstance> CreateInstanceAsync(
        CallerIdentity caller,
        CreateInstanceRequest request,
        CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);

        var tenantId = ResolveTargetTenantId(caller, request.TenantId);
        var tenant = await dbContext.Tenants.FirstOrDefaultAsync(x => x.Id == tenantId && x.IsEnabled, cancellationToken)
            ?? throw new SandboxNotFoundException("Tenant not found or disabled.");

        AppTemplate? template = null;
        AppTemplateVersion? version = null;
        if (request.TemplateId.HasValue || !string.IsNullOrWhiteSpace(request.TemplateSlug))
        {
            template = await ResolveTemplateAsync(tenant.Id, request.TemplateId, request.TemplateSlug, cancellationToken);
            version = await ResolveTemplateVersionAsync(template, request.TemplateVersion, cancellationToken);
        }

        var image = !string.IsNullOrWhiteSpace(request.Image) ? request.Image.Trim() : version?.Image;
        if (string.IsNullOrWhiteSpace(image))
        {
            throw new SandboxValidationException("Either a valid template or image must be provided.");
        }

        var slug = NormalizeOrGenerateSlug(request.Slug, request.Name);
        if (await dbContext.Instances.AnyAsync(x => x.Slug == slug, cancellationToken))
        {
            throw new SandboxConflictException($"Instance slug '{slug}' is already in use.");
        }

        var displayName = string.IsNullOrWhiteSpace(request.Name) ? slug : request.Name.Trim();
        var cpuMillis = ResourceQuantityParser.ParseCpuMillis(request.Cpu ?? version?.DefaultCpu, 500);
        var memoryMiB = ResourceQuantityParser.ParseMemoryMiB(request.Memory ?? version?.DefaultMemory, 512);
        var neverExpires = request.NeverExpires ?? false;
        var timeoutSeconds = request.TimeoutSeconds ?? version?.DefaultTimeoutSeconds ?? 3600;
        var networkAction = !string.IsNullOrWhiteSpace(request.NetworkPolicyAction)
            ? request.NetworkPolicyAction.Trim()
            : version?.NetworkPolicyAction ?? "Allow";

        // Enforce tenant resource quotas & guardrails
        await EnforceTenantQuotaAsync(tenant, cpuMillis, memoryMiB, timeoutSeconds, neverExpires, cancellationToken);

        // Render generic template parameters, env, and files
        var paramSpecs = DeserializeOrDefault<List<TemplateParameterSpec>>(version?.ParametersJson) ?? [];
        var envTemplates = DeserializeOrDefault<Dictionary<string, string>>(version?.EnvTemplatesJson);
        var fileTemplates = DeserializeOrDefault<List<TemplateFileSpec>>(version?.FileTemplatesJson);
        var builtInVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["INSTANCE_SLUG"] = slug,
            ["INSTANCE_NAME"] = displayName,
            ["TENANT_SLUG"] = tenant.Slug
        };

        var rendered = TemplateRenderer.Render(
            paramSpecs,
            envTemplates,
            fileTemplates,
            request.Parameters,
            request.Env,
            builtInVars);

        // Merge template NodeSelector with per-request NodeSelector overrides
        var mergedSelector = DeserializeOrDefault<Dictionary<string, string>>(version?.NodeSelectorJson)
                             ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (request.NodeSelector != null)
        {
            foreach (var (k, v) in request.NodeSelector)
            {
                mergedSelector[k] = v;
            }
        }

        var entrypoint = request.Entrypoint
                         ?? DeserializeOrDefault<List<string>>(version?.EntrypointJson)
                         ?? [];
        var ports = request.Ports
                    ?? DeserializeOrDefault<List<TemplatePortSpec>>(version?.PortsJson)
                    ?? [];
        var pool = !string.IsNullOrWhiteSpace(request.Pool)
            ? request.Pool.Trim()
            : mergedSelector.TryGetValue("pool", out var selectorPool) && !string.IsNullOrWhiteSpace(selectorPool)
                ? selectorPool.Trim()
                : null;
        var runtime = string.IsNullOrWhiteSpace(request.Runtime) ? null : request.Runtime.Trim();
        var restartPolicy = string.IsNullOrWhiteSpace(request.RestartPolicy) ? null : request.RestartPolicy.Trim();
        var storageSize = string.IsNullOrWhiteSpace(request.StorageSize) ? null : request.StorageSize.Trim();

        SandboxVolume? existingVolume = null;
        if (request.VolumeId.HasValue)
        {
            existingVolume = await dbContext.Volumes
                .Include(static x => x.CurrentNode)
                .FirstOrDefaultAsync(x => x.Id == request.VolumeId.Value, cancellationToken)
                ?? throw new SandboxNotFoundException($"Volume '{request.VolumeId.Value}' not found.");
            if (existingVolume.TenantId != tenant.Id)
            {
                throw new SandboxForbiddenException("Cannot attach a volume belonging to another tenant.");
            }
        }
        else if (!string.IsNullOrWhiteSpace(request.ManagedVolumeName))
        {
            var requestedVolName = request.ManagedVolumeName.Trim();
            var matched = await dbContext.Volumes
                .Include(static x => x.CurrentNode)
                .FirstOrDefaultAsync(x => x.VolumeName == requestedVolName, cancellationToken);
            if (matched != null)
            {
                if (matched.TenantId != tenant.Id)
                {
                    throw new SandboxConflictException($"Volume name '{requestedVolName}' is already in use by another tenant.");
                }

                existingVolume = matched;
            }
        }

        if (existingVolume != null)
        {
            var volumeInUse = await dbContext.Instances.AnyAsync(
                x => x.VolumeId == existingVolume.Id && x.State != SandboxStateNames.Deleted,
                cancellationToken);
            if (volumeInUse)
            {
                throw new SandboxConflictException(
                    $"Volume '{existingVolume.VolumeName}' is already attached to another sandbox instance.",
                    "VolumeInUse");
            }

            if (existingVolume.State is "Syncing" or "Restoring" or "Deleting")
            {
                throw new SandboxConflictException(
                    $"Volume '{existingVolume.VolumeName}' is currently busy ({existingVolume.State}).",
                    "VolumeBusy");
            }
        }

        var hasManagedVolume = existingVolume != null
                               || request.ManagedVolumeSizeGb is > 0
                               || !string.IsNullOrWhiteSpace(request.ManagedVolumeMountPath)
                               || !string.IsNullOrWhiteSpace(request.VolumeMountPath)
                               || !string.IsNullOrWhiteSpace(request.ManagedVolumeName);
        var managedVolumeName = existingVolume?.VolumeName
                                ?? (hasManagedVolume
                                    ? (!string.IsNullOrWhiteSpace(request.ManagedVolumeName) ? request.ManagedVolumeName.Trim() : $"vol-{slug}")
                                    : null);
        var managedVolumeMountPath = hasManagedVolume
            ? (!string.IsNullOrWhiteSpace(request.VolumeMountPath)
                ? request.VolumeMountPath.Trim()
                : !string.IsNullOrWhiteSpace(request.ManagedVolumeMountPath)
                    ? request.ManagedVolumeMountPath.Trim()
                    : existingVolume?.MountPath ?? "/home/octo")
            : null;
        var managedVolumeSizeGb = request.ManagedVolumeSizeGb is > 0
            ? request.ManagedVolumeSizeGb.Value
            : (existingVolume?.SizeGb is > 0 ? existingVolume.SizeGb : 20);
        var volumeReadOnly = request.VolumeReadOnly == true;

        // Attempt instant Warm Pool claim when deploying from a template without custom image/entrypoint/env/volume overrides.
        SandboxNode selectedNode;
        string nodeToken;
        string sandboxId;
        string? containerId;
        string initialState;
        string? initialReason;
        string? initialMessage;
        bool claimedFromWarmPool = false;

        var canUseWarmPool = version != null
                             && !hasManagedVolume
                             && string.IsNullOrWhiteSpace(request.Image)
                             && request.Entrypoint == null
                             && rendered.Env.Count == 0
                             && string.IsNullOrWhiteSpace(runtime)
                             && string.IsNullOrWhiteSpace(restartPolicy)
                             && string.Equals(networkAction, version.NetworkPolicyAction, StringComparison.OrdinalIgnoreCase);

        ClaimedWarmSlot? warmSlot = canUseWarmPool
            ? await warmPoolService.TryClaimReadySlotAsync(
                version!.Id,
                cpuMillis,
                memoryMiB,
                request.PreferredRegion,
                request.PreferredNodeId,
                cancellationToken)
            : null;

        if (warmSlot != null)
        {
            claimedFromWarmPool = true;
            selectedNode = warmSlot.Node;
            nodeToken = string.IsNullOrWhiteSpace(selectedNode.ApiTokenCipherText)
                ? string.Empty
                : secretProtection.UnprotectNodeToken(selectedNode.ApiTokenCipherText);
            sandboxId = warmSlot.SandboxId;
            containerId = warmSlot.ContainerId;
            initialState = SandboxStateNames.Running;
            initialReason = "warm_pool_claimed";
            initialMessage = null;
        }
        else
        {
            var nodes = await dbContext.Nodes.ToListAsync(cancellationToken);
            var (poolCpuOvercommit, poolMemOvercommit, poolStrategy) = optionsAccessor.Value.ResolveSchedulingPolicy(pool);
            var liveTelemetry = telemetryRegistry?.GetFreshSnapshot();
            var minAvailMem = optionsAccessor.Value.MinNodeAvailableMemoryMiB;
            var minAvailDisk = optionsAccessor.Value.MinNodeAvailableDiskGiB;
            Guid? effectivePreferredNodeId = request.PreferredNodeId;
            if (!effectivePreferredNodeId.HasValue
                && existingVolume is { CurrentNodeId: { } warmNodeId, State: "Cached" })
            {
                var warmNode = nodes.FirstOrDefault(n => n.Id == warmNodeId);
                NodeTelemetrySnapshot? warmTelemetry = null;
                _ = liveTelemetry?.TryGetValue(warmNodeId, out warmTelemetry);
                if (warmNode != null
                    && warmNode.Status == NodeStatus.Active
                    && warmNode.HealthStatus != NodeHealthStatus.Unhealthy
                    && NodeScheduler.MatchesSelector(warmNode, mergedSelector)
                    && NodeScheduler.FitsSingleInstance(warmNode, cpuMillis, memoryMiB)
                    && NodeScheduler.HasLiveHeadroom(warmTelemetry, minAvailMem, minAvailDisk)
                    && NodeScheduler.HasCapacity(
                        warmNode,
                        cpuMillis,
                        memoryMiB,
                        checkSandboxSlot: true,
                        poolCpuOvercommit,
                        poolMemOvercommit))
                {
                    effectivePreferredNodeId = warmNodeId;
                }
            }

            selectedNode = scheduler.SelectNode(nodes, new SchedulingRequest(
                RequestedCpuMillis: cpuMillis,
                RequestedMemoryMiB: memoryMiB,
                NodeSelector: mergedSelector,
                PreferredRegion: request.PreferredRegion,
                PreferredNodeId: effectivePreferredNodeId,
                Strategy: poolStrategy,
                CpuOvercommitRatio: poolCpuOvercommit,
                MemoryOvercommitRatio: poolMemOvercommit,
                EnforceSingleInstanceFitsNode: true,
                LiveTelemetry: liveTelemetry,
                MinAvailableMemoryMiB: minAvailMem,
                MinAvailableDiskGiB: minAvailDisk));

            nodeToken = string.IsNullOrWhiteSpace(selectedNode.ApiTokenCipherText)
                ? string.Empty
                : secretProtection.UnprotectNodeToken(selectedNode.ApiTokenCipherText);

            // When reattaching an existing volume that was archived to S3 or lives on another node, pull the latest
            // S3 snapshot onto the selected node before starting the container.
            if (existingVolume != null)
            {
                var isArchived = string.Equals(existingVolume.State, "ArchivedOnly", StringComparison.OrdinalIgnoreCase);
                var needsS3Pull = existingVolume.SyncedGeneration > 0
                                  && (isArchived || existingVolume.CurrentNodeId != selectedNode.Id);
                if (needsS3Pull)
                {
                    if (!CanColdWakeFromS3(existingVolume))
                    {
                        throw new SandboxConflictException(
                            $"Volume '{existingVolume.VolumeName}' requires S3 restore, but S3 storage is not configured.",
                            "VolumeRestoreUnavailable");
                    }

                    var s3 = optionsAccessor.Value.S3;
                    await nodeGateway.PullVolumeS3Async(
                        selectedNode.BaseUrl,
                        nodeToken,
                        existingVolume.VolumeName,
                        new PullVolumeS3Request
                        {
                            S3 = BuildS3TargetDto(s3),
                            ExpectedGeneration = existingVolume.SyncedGeneration,
                            SnapshotKey = existingVolume.S3SnapshotKey,
                            ExpectedSha256 = existingVolume.S3SnapshotSha256,
                            SizeGb = managedVolumeSizeGb,
                            EncryptionKeyBase64 = DeriveVolumeEncryptionKeyBase64(s3, existingVolume.VolumeName)
                        },
                        cancellationToken);
                }
                else if (isArchived)
                {
                    throw new SandboxConflictException(
                        $"Volume '{existingVolume.VolumeName}' is archived with no S3 snapshot available to restore.",
                        "VolumeRestoreUnavailable");
                }
                else if (existingVolume.CurrentNodeId == selectedNode.Id && existingVolume.SizeGb != managedVolumeSizeGb)
                {
                    try
                    {
                        _ = await nodeGateway.ResizeVolumeAsync(
                            selectedNode.BaseUrl,
                            nodeToken,
                            existingVolume.VolumeName,
                            new ResizeVolumeRequest { SizeGb = managedVolumeSizeGb },
                            cancellationToken);
                    }
                    catch
                    {
                        // Volume directory may not exist locally yet; EnsureVolumeAsync during container create will apply SizeGb.
                    }
                }
            }

            var volumes = hasManagedVolume
                ? new List<VolumeSpec>
                {
                    new()
                    {
                        Name = managedVolumeName!,
                        MountPath = managedVolumeMountPath!,
                        ReadOnly = volumeReadOnly ? true : null,
                        Managed = new ManagedVolume
                        {
                            Name = managedVolumeName!,
                            SizeGb = managedVolumeSizeGb,
                            S3SyncPolicy = string.Equals(pool, "paid", StringComparison.OrdinalIgnoreCase) ? "periodic" : "on-stop"
                        }
                    }
                }
                : null;

            var metadata = new Dictionary<string, string>
            {
                ["tenantId"] = tenant.Id.ToString(),
                ["tenantSlug"] = tenant.Slug,
                ["instanceSlug"] = slug,
                ["managedBy"] = "opensandbox-controlplane"
            };
            if (hasManagedVolume && !string.IsNullOrWhiteSpace(managedVolumeName))
            {
                metadata["volumeName"] = managedVolumeName;
            }

            if (!string.IsNullOrWhiteSpace(existingVolume?.ExternalRef))
            {
                metadata["storageId"] = existingVolume.ExternalRef;
            }

            if (!string.IsNullOrWhiteSpace(pool))
            {
                metadata["pool"] = pool;
            }

            var createSandboxRequest = new CreateSandboxRequest
            {
                Image = new ImageSpec { Uri = image },
                Entrypoint = entrypoint.Count > 0 ? entrypoint : null,
                Timeout = neverExpires ? 0 : timeoutSeconds,
                NeverExpires = neverExpires,
                ResourceLimits = new ResourceLimits
                {
                    Cpu = ResourceQuantityParser.FormatCpuMillis(cpuMillis),
                    Memory = ResourceQuantityParser.FormatMemoryMiB(memoryMiB),
                    PidsLimit = request.PidsLimit,
                    StorageSize = storageSize
                },
                Runtime = runtime,
                RestartPolicy = restartPolicy,
                Volumes = volumes,
                Env = rendered.Env.Count > 0 ? rendered.Env : null,
                NetworkPolicy = new NetworkPolicy { DefaultAction = networkAction },
                Metadata = metadata,
                Hostname = slug
            };

            CreateSandboxResponse created;
            try
            {
                created = await nodeGateway.CreateSandboxAsync(selectedNode.BaseUrl, nodeToken, createSandboxRequest, cancellationToken);
            }
            catch (Exception ex)
            {
                await auditLog.WriteAsync(tenant.Id, caller.ActorName, caller.Role.ToString(), "instance.create", "SandboxInstance", slug, false, ex.Message, cancellationToken);
                throw;
            }

            sandboxId = created.Id;
            containerId = created.ContainerId;
            initialState = created.Status?.State ?? SandboxStateNames.Running;
            initialReason = created.Status?.Reason;
            initialMessage = created.Status?.Message;
        }

        // Inject rendered template files remotely over the Data Plane API (zero host filesystem coupling)
        if (rendered.Files.Count > 0)
        {
            try
            {
                foreach (var file in rendered.Files)
                {
                    await nodeGateway.WriteFileAsync(
                        selectedNode.BaseUrl,
                        nodeToken,
                        sandboxId,
                        new WriteFileRequest
                        {
                            Path = file.Path,
                            ContentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(file.Content))
                        },
                        cancellationToken);
                }
            }
            catch (Exception ex)
            {
                // Roll back sandbox on node if file injection fails
                try
                {
                    await nodeGateway.DeleteSandboxAsync(selectedNode.BaseUrl, nodeToken, sandboxId, CancellationToken.None);
                }
                catch
                {
                }

                if (claimedFromWarmPool)
                {
                    selectedNode.ActiveSandboxes = Math.Max(0, selectedNode.ActiveSandboxes - 1);
                    selectedNode.AllocatedCpuMillis = Math.Max(0, selectedNode.AllocatedCpuMillis - cpuMillis);
                    selectedNode.AllocatedMemoryMiB = Math.Max(0, selectedNode.AllocatedMemoryMiB - memoryMiB);
                    await dbContext.SaveChangesAsync(CancellationToken.None);
                }

                await auditLog.WriteAsync(tenant.Id, caller.ActorName, caller.Role.ToString(), "instance.create", "SandboxInstance", slug, false, $"File injection failed: {ex.Message}", cancellationToken);
                throw;
            }
        }

        // Persist instance & update node allocated capacity (warm-pool claims already reserved capacity on the node)
        var now = DateTimeOffset.UtcNow;
        var instance = new SandboxInstance
        {
            Slug = slug,
            Name = displayName,
            TenantId = tenant.Id,
            NodeId = selectedNode.Id,
            TemplateId = template?.Id,
            TemplateVersionId = version?.Id,
            SandboxId = sandboxId,
            ContainerId = containerId,
            Image = image,
            Pool = pool,
            Runtime = runtime,
            RestartPolicy = restartPolicy,
            PidsLimit = request.PidsLimit,
            StorageSize = storageSize,
            CpuMillis = cpuMillis,
            MemoryMiB = memoryMiB,
            NetworkPolicyAction = networkAction,
            EntrypointJson = entrypoint.Count > 0 ? JsonSerializer.Serialize(entrypoint, JsonOptions) : null,
            NodeSelectorJson = mergedSelector.Count > 0 ? JsonSerializer.Serialize(mergedSelector, JsonOptions) : null,
            PortsJson = JsonSerializer.Serialize(ports, JsonOptions),
            EncryptedEnvJson = rendered.Env.Count > 0
                ? secretProtection.ProtectSecrets(JsonSerializer.Serialize(rendered.Env, JsonOptions))
                : null,
            EncryptedSecretsJson = rendered.SecretParameters.Count > 0
                ? secretProtection.ProtectSecrets(JsonSerializer.Serialize(rendered.SecretParameters, JsonOptions))
                : null,
            State = initialState,
            StatusReason = initialReason,
            StatusMessage = initialMessage,
            NeverExpires = neverExpires,
            ExpiresAt = neverExpires ? null : now.AddSeconds(timeoutSeconds),
            LastActivityAt = now,
            CreatedBy = caller.ActorName,
            CreatedAt = now,
            UpdatedAt = now
        };

        if (existingVolume != null)
        {
            existingVolume.Pool = pool ?? existingVolume.Pool;
            existingVolume.MountPath = managedVolumeMountPath!;
            existingVolume.SizeGb = managedVolumeSizeGb;
            existingVolume.CurrentNodeId = selectedNode.Id;
            existingVolume.LeaseNodeId = selectedNode.Id;
            existingVolume.State = "Attached";
            existingVolume.EvictedAt = null;
            existingVolume.UpdatedAt = now;

            instance.VolumeId = existingVolume.Id;
            instance.Volume = existingVolume;
            instance.VolumeMountPath = managedVolumeMountPath;
            instance.VolumeReadOnly = volumeReadOnly;
        }
        else if (hasManagedVolume)
        {
            var createdVolume = new SandboxVolume
            {
                TenantId = tenant.Id,
                VolumeName = managedVolumeName!,
                Pool = pool ?? "free",
                MountPath = managedVolumeMountPath!,
                SizeGb = managedVolumeSizeGb,
                CurrentNodeId = selectedNode.Id,
                Generation = 0,
                SyncedGeneration = 0,
                LeaseNodeId = selectedNode.Id,
                State = "Attached",
                CreatedAt = now,
                UpdatedAt = now
            };
            dbContext.Volumes.Add(createdVolume);
            instance.VolumeId = createdVolume.Id;
            instance.Volume = createdVolume;
            instance.VolumeMountPath = managedVolumeMountPath;
            instance.VolumeReadOnly = volumeReadOnly;
        }

        if (!claimedFromWarmPool)
        {
            selectedNode.ActiveSandboxes += 1;
            selectedNode.AllocatedCpuMillis += cpuMillis;
            selectedNode.AllocatedMemoryMiB += memoryMiB;
        }

        dbContext.Instances.Add(instance);
        await dbContext.SaveChangesAsync(cancellationToken);

        previewRouting.SetRoute(new CachedPreviewRoute(
            instance.Id,
            instance.Slug,
            instance.TenantId,
            selectedNode.Id,
            selectedNode.BaseUrl,
            selectedNode.ApiTokenCipherText,
            instance.SandboxId));

        await auditLog.WriteAsync(
            tenant.Id,
            caller.ActorName,
            caller.Role.ToString(),
            "instance.create",
            "SandboxInstance",
            instance.Id.ToString(),
            true,
            $"slug={instance.Slug}, node={selectedNode.Name}, image={image}, warmPoolClaimed={claimedFromWarmPool}",
            cancellationToken);

        instance.Node = selectedNode;
        instance.Tenant = tenant;
        return instance;
    }

    public async Task<List<SandboxInstance>> ListInstancesAsync(CallerIdentity caller, Guid? tenantIdFilter, CancellationToken cancellationToken)
    {
        var query = dbContext.Instances
            .Include(static x => x.Node)
            .Include(static x => x.Tenant)
            .Include(static x => x.Volume)
            .AsQueryable();

        if (caller.Role != PlatformRole.PlatformAdmin)
        {
            query = query.Where(x => x.TenantId == caller.TenantId);
        }
        else if (tenantIdFilter.HasValue)
        {
            query = query.Where(x => x.TenantId == tenantIdFilter.Value);
        }

        var items = await query.ToListAsync(cancellationToken);
        return items.OrderByDescending(static x => x.CreatedAt).ToList();
    }

    public async Task<SandboxInstance> GetAuthorizedInstanceAsync(CallerIdentity caller, Guid instanceId, CancellationToken cancellationToken)
    {
        var instance = await dbContext.Instances
            .Include(static x => x.Node)
            .Include(static x => x.Tenant)
            .Include(static x => x.Volume)
            .FirstOrDefaultAsync(x => x.Id == instanceId, cancellationToken);
        if (instance == null)
        {
            throw new SandboxNotFoundException("Sandbox instance not found.");
        }

        if (caller.Role != PlatformRole.PlatformAdmin && instance.TenantId != caller.TenantId)
        {
            throw new SandboxForbiddenException("Access to another tenant's sandbox instance is forbidden.");
        }

        return instance;
    }

    public Task<SandboxInstance> RunLifecycleActionAsync(CallerIdentity caller, Guid instanceId, string action, CancellationToken cancellationToken)
        => RunLifecycleActionAsync(caller, instanceId, action, startRequest: null, cancellationToken);

    public async Task<SandboxInstance> RunLifecycleActionAsync(
        CallerIdentity caller,
        Guid instanceId,
        string action,
        StartInstanceRequest? startRequest,
        CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);
        var instance = await GetAuthorizedInstanceAsync(caller, instanceId, cancellationToken);
        var (node, token) = ResolveNodeConnection(instance);

        var wasConsumingCompute = SandboxStateNames.ConsumesComputeCapacity(instance.State);
        var isStart = string.Equals(action, "start", StringComparison.OrdinalIgnoreCase);
        var isStop = string.Equals(action, "stop", StringComparison.OrdinalIgnoreCase);

        if (isStart && !wasConsumingCompute)
        {
            var tenant = instance.Tenant
                ?? await dbContext.Tenants.FirstOrDefaultAsync(x => x.Id == instance.TenantId && x.IsEnabled, cancellationToken)
                ?? throw new SandboxNotFoundException("Tenant not found or disabled.");
            await EnforceTenantQuotaAsync(tenant, instance.CpuMillis, instance.MemoryMiB, 0, neverExpires: false, cancellationToken);

            var volume = instance.Volume;
            var isArchivedOnly = string.Equals(volume?.State, "ArchivedOnly", StringComparison.OrdinalIgnoreCase);
            var effectiveSelector = BuildEffectiveSelector(instance, instance.Pool);
            var canHotStart = !isArchivedOnly
                && !string.IsNullOrWhiteSpace(instance.SandboxId)
                && node.Status == NodeStatus.Active
                && node.HealthStatus != NodeHealthStatus.Unhealthy
                && NodeScheduler.MatchesSelector(node, effectiveSelector)
                && NodeScheduler.FitsSingleInstance(node, instance.CpuMillis, instance.MemoryMiB)
                && HasNodeCapacityForWake(node, instance);

            if (!canHotStart)
            {
                var isPaidPool = IsPaidPool(instance);
                var canColdWake = CanColdWakeFromS3(volume);
                var isDeferredMigration = string.IsNullOrWhiteSpace(instance.SandboxId)
                    && volume != null
                    && volume.SyncedGeneration > 0
                    && volume.SyncedGeneration >= volume.Generation
                    && (string.Equals(volume.State, "Cached", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(volume.State, "ArchivedOnly", StringComparison.OrdinalIgnoreCase));

                if (isPaidPool && !isDeferredMigration && startRequest?.AllowFallbackSnapshot != true)
                {
                    if (node.HealthStatus == NodeHealthStatus.Unhealthy || node.Status != NodeStatus.Active)
                    {
                        throw new SandboxConflictException(
                            $"Hosting node '{node.Name}' for paid instance '{instance.Slug}' is unavailable; refusing automatic fallback to an older S3 snapshot to prevent data loss.",
                            "NodeUnavailable");
                    }

                    EnsureNodeHasCapacityForWake(node, instance);
                }

                if (canColdWake)
                {
                    return await ColdWakeInstanceOnAnotherNodeAsync(caller, instance, tenant, node, token, volume, startRequest, cancellationToken);
                }

                EnsureNodeHasCapacityForWake(node, instance);
            }

            if (volume != null)
            {
                if (volume.LeaseNodeId.HasValue && volume.LeaseNodeId.Value != node.Id)
                {
                    throw new SandboxConflictException(
                        $"Volume '{volume.VolumeName}' is currently leased by another node.",
                        "VolumeLeaseConflict");
                }

                volume.LeaseNodeId = node.Id;
                volume.State = "Attached";
                volume.UpdatedAt = DateTimeOffset.UtcNow;
            }

            // Docker cannot mutate container environment variables on an in-place start; when startRequest carries
            // EnvOverrides (for example a freshly minted OCTOPUS_ENROLL_TOKEN after >30d hibernation), recreate the
            // container layer on the same node while preserving its managed volume intact.
            if (startRequest?.EnvOverrides is { Count: > 0 })
            {
                return await RecreateContainerInPlaceOnSameNodeAsync(caller, instance, tenant, node, token, volume, startRequest.EnvOverrides, cancellationToken);
            }
        }
        else if (isStart && wasConsumingCompute && startRequest?.EnvOverrides is { Count: > 0 })
        {
            // Even when the container is already Running (for example, the host inside was signed out of the relay
            // while the container kept running), Docker cannot inject new EnvOverrides into an existing container.
            // Release the current compute allocation and recreate the container in-place while preserving its volume.
            var tenant = instance.Tenant
                ?? await dbContext.Tenants.FirstOrDefaultAsync(x => x.Id == instance.TenantId && x.IsEnabled, cancellationToken)
                ?? throw new SandboxNotFoundException("Tenant not found or disabled.");

            var volume = instance.Volume;
            if (volume != null && volume.LeaseNodeId.HasValue && volume.LeaseNodeId.Value != node.Id)
            {
                throw new SandboxConflictException(
                    $"Volume '{volume.VolumeName}' is currently leased by another node.",
                    "VolumeLeaseConflict");
            }

            node.ActiveSandboxes = Math.Max(0, node.ActiveSandboxes - 1);
            node.AllocatedCpuMillis = Math.Max(0, node.AllocatedCpuMillis - instance.CpuMillis);
            node.AllocatedMemoryMiB = Math.Max(0, node.AllocatedMemoryMiB - instance.MemoryMiB);
            instance.State = SandboxStateNames.Stopped;

            return await RecreateContainerInPlaceOnSameNodeAsync(caller, instance, tenant, node, token, volume, startRequest.EnvOverrides, cancellationToken);
        }

        SandboxInfoResponse? info = action switch
        {
            "pause" => await nodeGateway.PauseSandboxAsync(node.BaseUrl, token, instance.SandboxId, cancellationToken),
            "resume" => await nodeGateway.ResumeSandboxAsync(node.BaseUrl, token, instance.SandboxId, cancellationToken),
            "stop" => await nodeGateway.StopSandboxAsync(node.BaseUrl, token, instance.SandboxId, 10, cancellationToken),
            "start" => await nodeGateway.StartSandboxAsync(node.BaseUrl, token, instance.SandboxId, cancellationToken),
            "restart" => await nodeGateway.RestartSandboxAsync(node.BaseUrl, token, instance.SandboxId, cancellationToken),
            _ => throw new SandboxValidationException($"Unsupported lifecycle action '{action}'.")
        };

        if (info == null)
        {
            throw new SandboxNotFoundException("Sandbox was not found on the hosting node.");
        }

        var nextState = info.Status?.State ?? (isStop
            ? SandboxStateNames.Stopped
            : isStart
                ? SandboxStateNames.Running
                : instance.State);
        var nowConsumingCompute = SandboxStateNames.ConsumesComputeCapacity(nextState);

        if (wasConsumingCompute && !nowConsumingCompute)
        {
            node.ActiveSandboxes = Math.Max(0, node.ActiveSandboxes - 1);
            node.AllocatedCpuMillis = Math.Max(0, node.AllocatedCpuMillis - instance.CpuMillis);
            node.AllocatedMemoryMiB = Math.Max(0, node.AllocatedMemoryMiB - instance.MemoryMiB);
        }
        else if (!wasConsumingCompute && nowConsumingCompute)
        {
            node.ActiveSandboxes += 1;
            node.AllocatedCpuMillis += instance.CpuMillis;
            node.AllocatedMemoryMiB += instance.MemoryMiB;
        }

        instance.State = nextState;
        instance.StatusReason = info.Status?.Reason;
        instance.StatusMessage = info.Status?.Message;
        instance.LastActivityAt = DateTimeOffset.UtcNow;
        instance.UpdatedAt = DateTimeOffset.UtcNow;

        if (isStop && instance.Volume != null)
        {
            await HibernateVolumeToS3IfEligibleAsync(instance, node, token, cancellationToken);
        }

        if (isStart && instance.ThrottledMbps is > 0 && nowConsumingCompute)
        {
            try
            {
                await nodeGateway.ThrottleSandboxAsync(
                    node.BaseUrl,
                    token,
                    instance.SandboxId,
                    new ThrottleSandboxRequest { BandwidthMbps = instance.ThrottledMbps },
                    cancellationToken);
            }
            catch
            {
            }
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        await auditLog.WriteAsync(instance.TenantId, caller.ActorName, caller.Role.ToString(), $"instance.{action}", "SandboxInstance", instance.Id.ToString(), true, null, cancellationToken);
        return instance;
    }

    public async Task<SandboxInstance> ThrottleInstanceAsync(
        CallerIdentity caller,
        Guid instanceId,
        ThrottleInstanceRequest request,
        CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);
        ArgumentNullException.ThrowIfNull(request);

        var instance = await GetAuthorizedInstanceAsync(caller, instanceId, cancellationToken);
        int? targetMbps = request.BandwidthMbps is > 0 ? request.BandwidthMbps.Value : null;

        if (SandboxStateNames.ConsumesComputeCapacity(instance.State) && !string.IsNullOrWhiteSpace(instance.SandboxId))
        {
            var (node, token) = ResolveNodeConnection(instance);
            await nodeGateway.ThrottleSandboxAsync(
                node.BaseUrl,
                token,
                instance.SandboxId,
                new ThrottleSandboxRequest { BandwidthMbps = targetMbps },
                cancellationToken);
        }

        instance.ThrottledMbps = targetMbps;
        instance.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);

        await auditLog.WriteAsync(
            instance.TenantId,
            caller.ActorName,
            caller.Role.ToString(),
            "instance.throttle",
            "SandboxInstance",
            instance.Id.ToString(),
            true,
            targetMbps.HasValue ? $"bandwidthMbps={targetMbps.Value}" : "unthrottled",
            cancellationToken);

        return instance;
    }

    internal async Task HibernateVolumeToS3IfEligibleAsync(
        SandboxInstance instance,
        SandboxNode node,
        string nodeToken,
        CancellationToken cancellationToken)
    {
        var volume = instance.Volume;
        if (volume == null || !ShouldHibernateVolumeToS3(instance, volume))
        {
            return;
        }

        var s3 = optionsAccessor.Value.S3;

        // A fresh volume row can sit on top of an existing local volume (the instance was deleted and recreated with the
        // same volume name, and the local data survived). Adopt the node's generation instead of failing every push with
        // VolumeGenerationMismatch, which would keep the instance from ever hibernating.
        if (volume.Generation == 0 && volume.SyncedGeneration == 0)
        {
            try
            {
                var local = await nodeGateway.EnsureVolumeAsync(
                    node.BaseUrl,
                    nodeToken,
                    new CreateVolumeRequest { VolumeId = volume.VolumeName, SizeGb = volume.SizeGb },
                    cancellationToken);
                if (local.Generation > 0)
                {
                    volume.Generation = local.Generation;
                }
            }
            catch
            {
            }
        }

        var nextGeneration = volume.Generation + 1;
        volume.State = "Syncing";
        volume.UpdatedAt = DateTimeOffset.UtcNow;

        PushVolumeS3Response pushResult;
        try
        {
            pushResult = await nodeGateway.PushVolumeS3Async(
                node.BaseUrl,
                nodeToken,
                volume.VolumeName,
                new PushVolumeS3Request
                {
                    S3 = BuildS3TargetDto(s3),
                    ExpectedGeneration = volume.Generation,
                    NextGeneration = nextGeneration,
                    EncryptionKeyBase64 = DeriveVolumeEncryptionKeyBase64(s3, volume.VolumeName)
                },
                cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The container is already stopped. Failing the stop here left the instance "Running" in the database with a
            // stopped container (the node cannot push volumes over 2 GiB, and large pushes outlast the gateway timeout).
            // Finish the hibernation and keep the data where it is: "LocalOnly" stays leased to this node, is never
            // LRU-evicted (only "Cached" is), and is never cold-woken from the older S3 snapshot (CanColdWakeFromS3).
            // The next stop tries the push again.
            volume.State = "LocalOnly";
            volume.LeaseNodeId = node.Id;
            volume.UpdatedAt = DateTimeOffset.UtcNow;
            instance.StatusMessage = $"Volume kept on node '{node.Name}' only; S3 push failed: {ex.Message}";
            return;
        }

        volume.Generation = pushResult.Generation;
        volume.SyncedGeneration = pushResult.Generation;
        volume.S3SnapshotKey = pushResult.SnapshotKey;
        volume.S3SnapshotSha256 = pushResult.Sha256;
        volume.LastSyncedAt = pushResult.SyncedAt;
        volume.LeaseNodeId = null;
        volume.State = "Cached";
        volume.UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Rebuilds the container (system layer) with the current or a new image while keeping the managed volume.
    /// Unlike delete + create, the volume row, its generation and its local data survive. Recreates on the same node
    /// when it is usable; otherwise falls back to a cold wake from the last S3 snapshot.
    /// </summary>
    public async Task<SandboxInstance> ResetInstanceAsync(
        CallerIdentity caller,
        Guid instanceId,
        ResetInstanceRequest? request,
        CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);
        var instance = await GetAuthorizedInstanceAsync(caller, instanceId, cancellationToken);
        var (node, token) = ResolveNodeConnection(instance);
        var tenant = instance.Tenant
            ?? await dbContext.Tenants.FirstOrDefaultAsync(x => x.Id == instance.TenantId && x.IsEnabled, cancellationToken)
            ?? throw new SandboxNotFoundException("Tenant not found or disabled.");

        var newCpuMillis = string.IsNullOrWhiteSpace(request?.Cpu) ? instance.CpuMillis : ResourceQuantityParser.ParseCpuMillis(request.Cpu, instance.CpuMillis);
        var newMemoryMiB = string.IsNullOrWhiteSpace(request?.Memory) ? instance.MemoryMiB : ResourceQuantityParser.ParseMemoryMiB(request.Memory, instance.MemoryMiB);
        var envOverrides = request?.EnvOverrides ?? new Dictionary<string, string>(StringComparer.Ordinal);

        // Release the old allocation first: both recreate paths below allocate the new one.
        if (SandboxStateNames.ConsumesComputeCapacity(instance.State))
        {
            node.ActiveSandboxes = Math.Max(0, node.ActiveSandboxes - 1);
            node.AllocatedCpuMillis = Math.Max(0, node.AllocatedCpuMillis - instance.CpuMillis);
            node.AllocatedMemoryMiB = Math.Max(0, node.AllocatedMemoryMiB - instance.MemoryMiB);
            instance.State = SandboxStateNames.Stopped;
        }

        if (!string.IsNullOrWhiteSpace(request?.Image))
        {
            instance.Image = request.Image.Trim();
        }

        instance.CpuMillis = newCpuMillis;
        instance.MemoryMiB = newMemoryMiB;

        var volume = instance.Volume;
        var isArchivedOnly = string.Equals(volume?.State, "ArchivedOnly", StringComparison.OrdinalIgnoreCase);
        var leasedElsewhere = volume?.LeaseNodeId is { } lease && lease != node.Id;
        var canInPlace = !isArchivedOnly
            && !leasedElsewhere
            && node.Status == NodeStatus.Active
            && node.HealthStatus != NodeHealthStatus.Unhealthy
            && HasNodeCapacityForWake(node, instance);

        if (canInPlace)
        {
            if (volume != null)
            {
                volume.LeaseNodeId = node.Id;
                volume.State = "Attached";
                volume.UpdatedAt = DateTimeOffset.UtcNow;
            }

            return await RecreateContainerInPlaceOnSameNodeAsync(
                caller, instance, tenant, node, token, volume, envOverrides, cancellationToken,
                statusReason: "reset",
                statusMessage: "Recreated container on same node; managed volume preserved.",
                auditAction: "instance.reset");
        }

        if (volume != null && !leasedElsewhere && CanColdWakeFromS3(volume))
        {
            // The original node is unusable (or the local copy was evicted): restore the last snapshot elsewhere.
            volume.LeaseNodeId = null;
            return await ColdWakeInstanceOnAnotherNodeAsync(
                caller, instance, tenant, node, token, volume,
                new StartInstanceRequest { EnvOverrides = new Dictionary<string, string>(envOverrides, StringComparer.Ordinal) },
                cancellationToken);
        }

        if (volume == null)
        {
            EnsureNodeHasCapacityForWake(node, instance);
        }

        throw new SandboxConflictException(
            $"Instance '{instance.Slug}' cannot be reset: its node is unavailable and no S3 snapshot of its volume exists.",
            "ResetUnavailable");
    }

    /// <summary>
    /// Operator recovery: stops the instance, replaces its managed volume with S3 snapshot <paramref name="generation"/>
    /// (which must belong to this volume name), adopts that generation, and starts the instance again.
    /// </summary>
    public async Task<SandboxInstance> RestoreVolumeFromS3Async(
        CallerIdentity caller,
        Guid instanceId,
        long generation,
        CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);
        if (generation <= 0)
        {
            throw new SandboxValidationException("generation must be a positive integer.");
        }

        var instance = await GetAuthorizedInstanceAsync(caller, instanceId, cancellationToken);
        var volume = instance.Volume ?? throw new SandboxValidationException("Instance has no managed volume.");
        var s3 = optionsAccessor.Value.S3;
        if (!s3.Enabled || string.IsNullOrWhiteSpace(s3.Endpoint) || string.IsNullOrWhiteSpace(s3.Bucket))
        {
            throw new SandboxValidationException("S3 is not configured.");
        }

        var (node, token) = ResolveNodeConnection(instance);
        var wasConsuming = SandboxStateNames.ConsumesComputeCapacity(instance.State);
        if (wasConsuming && !string.IsNullOrWhiteSpace(instance.SandboxId))
        {
            _ = await nodeGateway.StopSandboxAsync(node.BaseUrl, token, instance.SandboxId, 10, cancellationToken);
        }

        var pulled = await nodeGateway.PullVolumeS3Async(
            node.BaseUrl,
            token,
            volume.VolumeName,
            new PullVolumeS3Request
            {
                S3 = BuildS3TargetDto(s3),
                ExpectedGeneration = generation,
                SizeGb = volume.SizeGb,
                EncryptionKeyBase64 = DeriveVolumeEncryptionKeyBase64(s3, volume.VolumeName)
            },
            cancellationToken);

        var now = DateTimeOffset.UtcNow;
        volume.Generation = pulled.Generation;
        volume.SyncedGeneration = pulled.Generation;
        volume.S3SnapshotKey = pulled.SnapshotKey;
        volume.S3SnapshotSha256 = pulled.Sha256;
        volume.LastSyncedAt = now;
        volume.LeaseNodeId = node.Id;
        volume.State = "Attached";
        volume.EvictedAt = null;
        volume.UpdatedAt = now;

        if (!string.IsNullOrWhiteSpace(instance.SandboxId))
        {
            var started = await nodeGateway.StartSandboxAsync(node.BaseUrl, token, instance.SandboxId, cancellationToken);
            var nextState = started?.Status?.State ?? SandboxStateNames.Running;
            if (!wasConsuming && SandboxStateNames.ConsumesComputeCapacity(nextState))
            {
                node.ActiveSandboxes += 1;
                node.AllocatedCpuMillis += instance.CpuMillis;
                node.AllocatedMemoryMiB += instance.MemoryMiB;
            }

            instance.State = nextState;
        }

        instance.StatusReason = "volume_restored";
        instance.StatusMessage = $"Managed volume restored from S3 generation {pulled.Generation}.";
        instance.LastActivityAt = now;
        instance.UpdatedAt = now;
        await dbContext.SaveChangesAsync(cancellationToken);

        await auditLog.WriteAsync(instance.TenantId, caller.ActorName, caller.Role.ToString(), "instance.restore_volume", "SandboxInstance", instance.Id.ToString(), true, $"generation={pulled.Generation}, files={pulled.FileCount}", cancellationToken);
        return instance;
    }

    private async Task<SandboxInstance> RecreateContainerInPlaceOnSameNodeAsync(
        CallerIdentity caller,
        SandboxInstance instance,
        Tenant tenant,
        SandboxNode node,
        string nodeToken,
        SandboxVolume? volume,
        IReadOnlyDictionary<string, string> envOverrides,
        CancellationToken cancellationToken,
        string statusReason = "started_with_env_overrides",
        string statusMessage = "Recreated container on same node with updated environment overrides.",
        string auditAction = "instance.start")
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(instance.EncryptedEnvJson))
        {
            var plainEnv = DeserializeOrDefault<Dictionary<string, string>>(secretProtection.UnprotectSecrets(instance.EncryptedEnvJson));
            if (plainEnv != null)
            {
                foreach (var (k, v) in plainEnv)
                {
                    env[k] = v;
                }
            }
        }

        foreach (var (k, v) in envOverrides)
        {
            env[k] = v;
        }

        var entrypoint = DeserializeOrDefault<List<string>>(instance.EntrypointJson);
        List<VolumeSpec>? volumes = null;
        if (volume != null)
        {
            volumes =
            [
                new VolumeSpec
                {
                    Name = volume.VolumeName,
                    MountPath = instance.VolumeMountPath ?? volume.MountPath,
                    ReadOnly = instance.VolumeReadOnly ? true : null,
                    Managed = new ManagedVolume
                    {
                        Name = volume.VolumeName,
                        SizeGb = volume.SizeGb,
                        S3SyncPolicy = IsPaidPool(instance) ? "periodic" : "on-stop"
                    }
                }
            ];
        }

        var oldSandboxId = instance.SandboxId;
        if (!string.IsNullOrWhiteSpace(oldSandboxId))
        {
            try
            {
                await nodeGateway.DeleteSandboxAsync(node.BaseUrl, nodeToken, oldSandboxId, cancellationToken);
            }
            catch
            {
            }
        }

        var metadata = new Dictionary<string, string>
        {
            ["tenantId"] = tenant.Id.ToString(),
            ["tenantSlug"] = tenant.Slug,
            ["instanceSlug"] = instance.Slug,
            ["managedBy"] = "opensandbox-controlplane"
        };
        if (!string.IsNullOrWhiteSpace(instance.Pool))
        {
            metadata["pool"] = instance.Pool;
        }
        if (volume != null)
        {
            metadata["volumeName"] = volume.VolumeName;
            if (!string.IsNullOrWhiteSpace(volume.ExternalRef))
            {
                metadata["storageId"] = volume.ExternalRef;
            }
        }

        var createReq = new CreateSandboxRequest
        {
            Image = new ImageSpec { Uri = instance.Image },
            Entrypoint = entrypoint is { Count: > 0 } ? entrypoint : null,
            Timeout = instance.NeverExpires ? 0 : 3600,
            NeverExpires = instance.NeverExpires,
            ResourceLimits = new ResourceLimits
            {
                Cpu = ResourceQuantityParser.FormatCpuMillis(instance.CpuMillis),
                Memory = ResourceQuantityParser.FormatMemoryMiB(instance.MemoryMiB),
                PidsLimit = instance.PidsLimit,
                StorageSize = instance.StorageSize
            },
            Runtime = instance.Runtime,
            RestartPolicy = instance.RestartPolicy,
            Volumes = volumes,
            Env = env.Count > 0 ? env : null,
            NetworkPolicy = new NetworkPolicy { DefaultAction = instance.NetworkPolicyAction },
            Metadata = metadata,
            Hostname = instance.Slug
        };

        var created = await nodeGateway.CreateSandboxAsync(node.BaseUrl, nodeToken, createReq, cancellationToken);
        var now = DateTimeOffset.UtcNow;

        if (volume != null)
        {
            volume.CurrentNodeId = node.Id;
            volume.LeaseNodeId = node.Id;
            volume.State = "Attached";
            volume.EvictedAt = null;
            volume.UpdatedAt = now;
        }

        node.ActiveSandboxes += 1;
        node.AllocatedCpuMillis += instance.CpuMillis;
        node.AllocatedMemoryMiB += instance.MemoryMiB;

        instance.SandboxId = created.Id;
        instance.ContainerId = created.ContainerId;
        instance.State = created.Status?.State ?? SandboxStateNames.Running;
        instance.StatusReason = statusReason;
        instance.StatusMessage = statusMessage;
        instance.LastActivityAt = now;
        instance.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        if (instance.ThrottledMbps is > 0)
        {
            try
            {
                await nodeGateway.ThrottleSandboxAsync(
                    node.BaseUrl,
                    nodeToken,
                    instance.SandboxId,
                    new ThrottleSandboxRequest { BandwidthMbps = instance.ThrottledMbps },
                    cancellationToken);
            }
            catch
            {
            }
        }

        previewRouting.SetRoute(new CachedPreviewRoute(
            instance.Id,
            instance.Slug,
            instance.TenantId,
            node.Id,
            node.BaseUrl,
            node.ApiTokenCipherText,
            instance.SandboxId));

        await auditLog.WriteAsync(instance.TenantId, caller.ActorName, caller.Role.ToString(), auditAction, "SandboxInstance", instance.Id.ToString(), true, "env_overrides", cancellationToken);
        return instance;
    }

    private async Task<SandboxInstance> ColdWakeInstanceOnAnotherNodeAsync(
        CallerIdentity caller,
        SandboxInstance instance,
        Tenant tenant,
        SandboxNode originalNode,
        string originalNodeToken,
        SandboxVolume? volume,
        StartInstanceRequest? startRequest,
        CancellationToken cancellationToken,
        SandboxNode? preferredTargetNode = null,
        string auditAction = "instance.cold_wake",
        string? customStatusReason = null,
        string? customStatusMessage = null)
    {
        if (volume != null && volume.LeaseNodeId.HasValue && volume.LeaseNodeId.Value != originalNode.Id)
        {
            throw new SandboxConflictException(
                $"Volume '{volume.VolumeName}' is currently leased by another node.",
                "VolumeLeaseConflict");
        }

        SandboxNode targetNode;
        var isArchivedOnly = string.Equals(volume?.State, "ArchivedOnly", StringComparison.OrdinalIgnoreCase);
        if (preferredTargetNode != null)
        {
            targetNode = preferredTargetNode;
        }
        else
        {
            var allNodes = await dbContext.Nodes.ToListAsync(cancellationToken);
            var candidateNodes = isArchivedOnly
                ? allNodes
                : allNodes.Where(n => n.Id != originalNode.Id).ToList();
            var selector = BuildEffectiveSelector(instance, instance.Pool);

            var (wakeCpuOvercommit, wakeMemOvercommit, wakeStrategy) = optionsAccessor.Value.ResolveSchedulingPolicy(instance.Pool);
            targetNode = scheduler.SelectNode(candidateNodes, new SchedulingRequest(
                RequestedCpuMillis: instance.CpuMillis,
                RequestedMemoryMiB: instance.MemoryMiB,
                NodeSelector: selector,
                PreferredRegion: originalNode.Region,
                PreferredNodeId: null,
                Strategy: wakeStrategy,
                CpuOvercommitRatio: wakeCpuOvercommit,
                MemoryOvercommitRatio: wakeMemOvercommit,
                EnforceSingleInstanceFitsNode: true,
                LiveTelemetry: telemetryRegistry?.GetFreshSnapshot(),
                MinAvailableMemoryMiB: optionsAccessor.Value.MinNodeAvailableMemoryMiB,
                MinAvailableDiskGiB: optionsAccessor.Value.MinNodeAvailableDiskGiB));
        }

        var targetToken = string.IsNullOrWhiteSpace(targetNode.ApiTokenCipherText)
            ? string.Empty
            : secretProtection.UnprotectNodeToken(targetNode.ApiTokenCipherText);

        var s3 = optionsAccessor.Value.S3;
        if (volume != null)
        {
            volume.LeaseNodeId = targetNode.Id;
            volume.State = "Restoring";
            volume.UpdatedAt = DateTimeOffset.UtcNow;
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        CreateSandboxResponse created;
        try
        {
            if (volume != null)
            {
                await nodeGateway.PullVolumeS3Async(
                    targetNode.BaseUrl,
                    targetToken,
                    volume.VolumeName,
                    new PullVolumeS3Request
                    {
                        S3 = BuildS3TargetDto(s3),
                        ExpectedGeneration = volume.SyncedGeneration,
                        SnapshotKey = volume.S3SnapshotKey,
                        ExpectedSha256 = volume.S3SnapshotSha256,
                        SizeGb = volume.SizeGb,
                        EncryptionKeyBase64 = DeriveVolumeEncryptionKeyBase64(s3, volume.VolumeName)
                    },
                    cancellationToken);
            }

            var env = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(instance.EncryptedEnvJson))
            {
                var plainEnv = DeserializeOrDefault<Dictionary<string, string>>(secretProtection.UnprotectSecrets(instance.EncryptedEnvJson));
                if (plainEnv != null)
                {
                    foreach (var (k, v) in plainEnv)
                    {
                        env[k] = v;
                    }
                }
            }

            if (startRequest?.ColdStartEnvOverrides != null)
            {
                foreach (var (k, v) in startRequest.ColdStartEnvOverrides)
                {
                    env[k] = v;
                }
            }

            if (startRequest?.EnvOverrides != null)
            {
                foreach (var (k, v) in startRequest.EnvOverrides)
                {
                    env[k] = v;
                }
            }

            var entrypoint = DeserializeOrDefault<List<string>>(instance.EntrypointJson);
            var coldMetadata = new Dictionary<string, string>
            {
                ["tenantId"] = tenant.Id.ToString(),
                ["tenantSlug"] = tenant.Slug,
                ["instanceSlug"] = instance.Slug,
                ["managedBy"] = "opensandbox-controlplane"
            };
            if (!string.IsNullOrWhiteSpace(instance.Pool))
            {
                coldMetadata["pool"] = instance.Pool;
            }
            if (volume != null)
            {
                coldMetadata["volumeName"] = volume.VolumeName;
                if (!string.IsNullOrWhiteSpace(volume.ExternalRef))
                {
                    coldMetadata["storageId"] = volume.ExternalRef;
                }
            }

            var createReq = new CreateSandboxRequest
            {
                Image = new ImageSpec { Uri = instance.Image },
                Entrypoint = entrypoint is { Count: > 0 } ? entrypoint : null,
                Timeout = instance.NeverExpires ? 0 : 3600,
                NeverExpires = instance.NeverExpires,
                ResourceLimits = new ResourceLimits
                {
                    Cpu = ResourceQuantityParser.FormatCpuMillis(instance.CpuMillis),
                    Memory = ResourceQuantityParser.FormatMemoryMiB(instance.MemoryMiB),
                    PidsLimit = instance.PidsLimit,
                    StorageSize = instance.StorageSize
                },
                Runtime = instance.Runtime,
                RestartPolicy = instance.RestartPolicy,
                Volumes = volume != null
                    ? [
                        new VolumeSpec
                        {
                            Name = volume.VolumeName,
                            MountPath = instance.VolumeMountPath ?? volume.MountPath,
                            ReadOnly = instance.VolumeReadOnly ? true : null,
                            Managed = new ManagedVolume
                            {
                                Name = volume.VolumeName,
                                SizeGb = volume.SizeGb,
                                S3SyncPolicy = IsPaidPool(instance) ? "periodic" : "on-stop"
                            }
                        }
                    ]
                    : null,
                Env = env.Count > 0 ? env : null,
                NetworkPolicy = new NetworkPolicy { DefaultAction = instance.NetworkPolicyAction },
                Metadata = coldMetadata,
                Hostname = instance.Slug
            };

            created = await nodeGateway.CreateSandboxAsync(targetNode.BaseUrl, targetToken, createReq, cancellationToken);
        }
        catch
        {
            if (volume != null)
            {
                volume.LeaseNodeId = null;
                volume.State = isArchivedOnly ? "ArchivedOnly" : "Cached";
                volume.UpdatedAt = DateTimeOffset.UtcNow;
                await dbContext.SaveChangesAsync(CancellationToken.None);
            }

            throw;
        }

        var oldSandboxId = instance.SandboxId;
        var now = DateTimeOffset.UtcNow;

        targetNode.ActiveSandboxes += 1;
        targetNode.AllocatedCpuMillis += instance.CpuMillis;
        targetNode.AllocatedMemoryMiB += instance.MemoryMiB;

        instance.NodeId = targetNode.Id;
        instance.Node = targetNode;
        instance.SandboxId = created.Id;
        instance.ContainerId = created.ContainerId;
        instance.State = created.Status?.State ?? SandboxStateNames.Running;
        instance.StatusReason = customStatusReason ?? "cold_woken_from_s3";
        instance.StatusMessage = customStatusMessage
            ?? (volume != null
                ? $"Migrated from '{originalNode.Name}' to '{targetNode.Name}' at generation {volume.SyncedGeneration}."
                : $"Migrated from '{originalNode.Name}' to '{targetNode.Name}'.");
        instance.LastActivityAt = now;
        instance.UpdatedAt = now;

        if (volume != null)
        {
            volume.CurrentNodeId = targetNode.Id;
            volume.LeaseNodeId = targetNode.Id;
            volume.State = "Attached";
            volume.EvictedAt = null;
            volume.UpdatedAt = now;
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        if (instance.ThrottledMbps is > 0)
        {
            try
            {
                await nodeGateway.ThrottleSandboxAsync(
                    targetNode.BaseUrl,
                    targetToken,
                    instance.SandboxId,
                    new ThrottleSandboxRequest { BandwidthMbps = instance.ThrottledMbps },
                    cancellationToken);
            }
            catch
            {
            }
        }

        previewRouting.SetRoute(new CachedPreviewRoute(
            instance.Id,
            instance.Slug,
            instance.TenantId,
            targetNode.Id,
            targetNode.BaseUrl,
            targetNode.ApiTokenCipherText,
            instance.SandboxId));

        // Best-effort cleanup of the old stopped container on the original node
        if (originalNode.HealthStatus != NodeHealthStatus.Unhealthy && !string.IsNullOrWhiteSpace(oldSandboxId))
        {
            try
            {
                await nodeGateway.DeleteSandboxAsync(originalNode.BaseUrl, originalNodeToken, oldSandboxId, CancellationToken.None);
            }
            catch
            {
            }
        }

        await auditLog.WriteAsync(
            instance.TenantId,
            caller.ActorName,
            caller.Role.ToString(),
            auditAction,
            "SandboxInstance",
            instance.Id.ToString(),
            true,
            $"fromNode={originalNode.Name}, toNode={targetNode.Name}, generation={volume?.SyncedGeneration ?? 0}",
            cancellationToken);

        return instance;
    }

    /// <summary>Sets or clears the residential egress proxy redirect for an instance's sandbox (design: Octopus Cloud §14).</summary>
    public async Task<SandboxInstance> SetEgressProxyAsync(
        CallerIdentity caller,
        Guid instanceId,
        string? proxyUrl,
        CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);

        var instance = await GetAuthorizedInstanceAsync(caller, instanceId, cancellationToken);
        if (!string.IsNullOrWhiteSpace(instance.SandboxId))
        {
            var (node, token) = ResolveNodeConnection(instance);
            var result = await nodeGateway.SetEgressProxyAsync(
                node.BaseUrl,
                token,
                instance.SandboxId,
                new SetEgressProxyRequest { ProxyUrl = proxyUrl },
                cancellationToken);
            if (result is { AppliedOnHost: false } && !string.IsNullOrWhiteSpace(proxyUrl))
            {
                throw new InvalidOperationException($"Node failed to apply the egress redirect: {result.Message}");
            }
        }

        instance.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return instance;
    }

    public async Task<SandboxInstance> UpdateInstanceResourcesAsync(
        CallerIdentity caller,
        Guid instanceId,
        UpdateInstanceResourcesRequest request,
        CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);
        ArgumentNullException.ThrowIfNull(request);

        var instance = await GetAuthorizedInstanceAsync(caller, instanceId, cancellationToken);
        var (node, token) = ResolveNodeConnection(instance);
        var tenant = instance.Tenant
            ?? await dbContext.Tenants.FirstOrDefaultAsync(x => x.Id == instance.TenantId && x.IsEnabled, cancellationToken)
            ?? throw new SandboxNotFoundException("Tenant not found or disabled.");

        var newCpuMillis = string.IsNullOrWhiteSpace(request.Cpu)
            ? instance.CpuMillis
            : ResourceQuantityParser.ParseCpuMillis(request.Cpu, instance.CpuMillis);
        var newMemoryMiB = string.IsNullOrWhiteSpace(request.Memory)
            ? instance.MemoryMiB
            : ResourceQuantityParser.ParseMemoryMiB(request.Memory, instance.MemoryMiB);
        var newPidsLimit = request.PidsLimit is > 0 ? request.PidsLimit.Value : instance.PidsLimit;
        var targetPool = !string.IsNullOrWhiteSpace(request.Pool) ? request.Pool.Trim() : instance.Pool;
        var targetRestartPolicy = !string.IsNullOrWhiteSpace(request.RestartPolicy) ? request.RestartPolicy.Trim() : instance.RestartPolicy;

        if (newCpuMillis > tenant.MaxSandboxCpuMillis)
        {
            throw new SandboxForbiddenException(
                $"Requested CPU {newCpuMillis}m exceeds tenant per-sandbox limit of {tenant.MaxSandboxCpuMillis}m.",
                "QuotaExceeded");
        }

        if (newMemoryMiB > tenant.MaxSandboxMemoryMiB)
        {
            throw new SandboxForbiddenException(
                $"Requested memory {newMemoryMiB}Mi exceeds tenant per-sandbox limit of {tenant.MaxSandboxMemoryMiB}Mi.",
                "QuotaExceeded");
        }

        var cpuDelta = newCpuMillis - instance.CpuMillis;
        var memDelta = newMemoryMiB - instance.MemoryMiB;
        var consumesCompute = SandboxStateNames.ConsumesComputeCapacity(instance.State);

        if (consumesCompute && (cpuDelta > 0 || memDelta > 0))
        {
            var active = await dbContext.Instances
                .AsNoTracking()
                .Where(x => x.TenantId == tenant.Id && x.Id != instance.Id && x.State != SandboxStateNames.Deleted && x.State != SandboxStateNames.Stopped)
                .Select(static x => new { x.CpuMillis, x.MemoryMiB })
                .ToListAsync(cancellationToken);

            var totalCpu = active.Sum(static x => x.CpuMillis) + newCpuMillis;
            if (totalCpu > tenant.MaxTotalCpuMillis)
            {
                throw new SandboxForbiddenException(
                    $"Tenant '{tenant.Slug}' CPU quota exceeded ({totalCpu}m > {tenant.MaxTotalCpuMillis}m).",
                    "QuotaExceeded");
            }

            var totalMem = active.Sum(static x => x.MemoryMiB) + newMemoryMiB;
            if (totalMem > tenant.MaxTotalMemoryMiB)
            {
                throw new SandboxForbiddenException(
                    $"Tenant '{tenant.Slug}' memory quota exceeded ({totalMem}Mi > {tenant.MaxTotalMemoryMiB}Mi).",
                    "QuotaExceeded");
            }
        }

        var targetSelector = BuildEffectiveSelector(instance, targetPool);
        var currentNodeUsable = node.Status == NodeStatus.Active && node.HealthStatus != NodeHealthStatus.Unhealthy;
        var currentNodeMatchesPool = NodeScheduler.MatchesSelector(node, targetSelector);
        var currentNodeFitsSpec = NodeScheduler.FitsSingleInstance(node, newCpuMillis, newMemoryMiB);
        var (targetCpuOvercommit, targetMemOvercommit, _) = optionsAccessor.Value.ResolveSchedulingPolicy(targetPool);
        var currentNodeHasCapacity = !consumesCompute
            || (cpuDelta <= 0 && memDelta <= 0)
            || NodeScheduler.HasCapacity(
                node,
                Math.Max(0, cpuDelta),
                Math.Max(0, memDelta),
                checkSandboxSlot: false,
                targetCpuOvercommit,
                targetMemOvercommit);

        var needsMigration = !currentNodeUsable || !currentNodeMatchesPool || !currentNodeFitsSpec || !currentNodeHasCapacity;

        if (!consumesCompute)
        {
            return await UpdateStoppedInstanceResourcesAsync(
                caller,
                instance,
                node,
                token,
                newCpuMillis,
                newMemoryMiB,
                newPidsLimit,
                targetPool,
                targetRestartPolicy,
                targetSelector,
                needsMigration,
                request,
                cancellationToken);
        }

        if (!needsMigration && !string.IsNullOrWhiteSpace(instance.SandboxId))
        {
            try
            {
                var updated = await nodeGateway.UpdateSandboxResourcesAsync(
                    node.BaseUrl,
                    token,
                    instance.SandboxId,
                    new UpdateSandboxResourcesRequest
                    {
                        Cpu = ResourceQuantityParser.FormatCpuMillis(newCpuMillis),
                        Memory = ResourceQuantityParser.FormatMemoryMiB(newMemoryMiB),
                        PidsLimit = request.PidsLimit
                    },
                    cancellationToken);

                if (updated == null)
                {
                    throw new SandboxNotFoundException("Sandbox was not found on the hosting node.");
                }

                node.AllocatedCpuMillis = Math.Max(0, node.AllocatedCpuMillis + cpuDelta);
                node.AllocatedMemoryMiB = Math.Max(0, node.AllocatedMemoryMiB + memDelta);

                ApplyInstanceSpecMetadata(instance, newCpuMillis, newMemoryMiB, newPidsLimit, targetPool, targetRestartPolicy, targetSelector);
                if (!string.IsNullOrWhiteSpace(updated.Status?.State))
                {
                    instance.State = updated.Status.State;
                }

                instance.UpdatedAt = DateTimeOffset.UtcNow;
                await dbContext.SaveChangesAsync(cancellationToken);

                await auditLog.WriteAsync(
                    instance.TenantId,
                    caller.ActorName,
                    caller.Role.ToString(),
                    "instance.update_resources",
                    "SandboxInstance",
                    instance.Id.ToString(),
                    true,
                    $"cpu={newCpuMillis}m, mem={newMemoryMiB}Mi, pool={targetPool ?? ""}",
                    cancellationToken);

                return instance;
            }
            catch (Exception ex) when (request.AllowMigrate && ex is SandboxException or HttpRequestException && ex is not SandboxForbiddenException)
            {
                // Host Docker daemon rejected the in-place update (for example, host physical CPUs < requested NanoCpus
                // or container missing on the node). Fall through to cross-node migration when permitted.
            }
        }

        if (!request.AllowMigrate)
        {
            throw new SandboxConflictException(
                $"Node '{node.Name}' does not have enough capacity to resize instance '{instance.Slug}' (need +{Math.Max(0, cpuDelta)}m CPU / +{Math.Max(0, memDelta)}Mi memory).",
                "InsufficientNodeCapacity");
        }

        return await MigrateRunningInstanceForResizeAsync(
            caller,
            instance,
            tenant,
            node,
            token,
            newCpuMillis,
            newMemoryMiB,
            newPidsLimit,
            targetPool,
            targetRestartPolicy,
            targetSelector,
            request,
            cancellationToken);
    }

    private async Task<SandboxInstance> UpdateStoppedInstanceResourcesAsync(
        CallerIdentity caller,
        SandboxInstance instance,
        SandboxNode node,
        string token,
        int newCpuMillis,
        long newMemoryMiB,
        long? newPidsLimit,
        string? targetPool,
        string? targetRestartPolicy,
        Dictionary<string, string>? targetSelector,
        bool needsMigration,
        UpdateInstanceResourcesRequest request,
        CancellationToken cancellationToken)
    {
        if (needsMigration)
        {
            if (request.AllowMigrate)
            {
                var volume = instance.Volume;
                var isCleanlySynced = volume == null
                    || (volume.SyncedGeneration > 0
                        && volume.SyncedGeneration >= volume.Generation
                        && (string.Equals(volume.State, "Cached", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(volume.State, "ArchivedOnly", StringComparison.OrdinalIgnoreCase)));

                if (!isCleanlySynced && volume != null)
                {
                    if (!optionsAccessor.Value.S3.Enabled)
                    {
                        throw new SandboxConflictException(
                            $"Cannot migrate volume '{volume.VolumeName}' to a higher-capacity node because S3 volume storage is disabled.",
                            "S3NotConfigured");
                    }

                    await PushVolumeToS3StrictAsync(volume, node, token, cancellationToken);
                }

                // Remove the old stopped container on the undersized/old-pool node so the next wake
                // cold-wakes cleanly on a capable target node with the new spec.
                if (!string.IsNullOrWhiteSpace(instance.SandboxId) && node.HealthStatus != NodeHealthStatus.Unhealthy)
                {
                    try
                    {
                        await nodeGateway.DeleteSandboxAsync(node.BaseUrl, token, instance.SandboxId, CancellationToken.None);
                    }
                    catch
                    {
                    }
                }

                instance.SandboxId = string.Empty;
                instance.ContainerId = null;
            }
        }
        else if (!string.IsNullOrWhiteSpace(instance.SandboxId))
        {
            try
            {
                var updated = await nodeGateway.UpdateSandboxResourcesAsync(
                    node.BaseUrl,
                    token,
                    instance.SandboxId,
                    new UpdateSandboxResourcesRequest
                    {
                        Cpu = ResourceQuantityParser.FormatCpuMillis(newCpuMillis),
                        Memory = ResourceQuantityParser.FormatMemoryMiB(newMemoryMiB),
                        PidsLimit = request.PidsLimit
                    },
                    cancellationToken);
                if (updated == null)
                {
                    instance.SandboxId = string.Empty;
                    instance.ContainerId = null;
                }
            }
            catch (SandboxNotFoundException)
            {
                instance.SandboxId = string.Empty;
                instance.ContainerId = null;
            }
        }

        ApplyInstanceSpecMetadata(instance, newCpuMillis, newMemoryMiB, newPidsLimit, targetPool, targetRestartPolicy, targetSelector);
        instance.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);

        await auditLog.WriteAsync(
            instance.TenantId,
            caller.ActorName,
            caller.Role.ToString(),
            "instance.update_resources",
            "SandboxInstance",
            instance.Id.ToString(),
            true,
            $"cpu={newCpuMillis}m, mem={newMemoryMiB}Mi, pool={targetPool ?? ""}, deferredMigration={needsMigration && request.AllowMigrate}",
            cancellationToken);

        return instance;
    }

    private async Task<SandboxInstance> MigrateRunningInstanceForResizeAsync(
        CallerIdentity caller,
        SandboxInstance instance,
        Tenant tenant,
        SandboxNode originalNode,
        string originalNodeToken,
        int newCpuMillis,
        long newMemoryMiB,
        long? newPidsLimit,
        string? targetPool,
        string? targetRestartPolicy,
        Dictionary<string, string>? targetSelector,
        UpdateInstanceResourcesRequest request,
        CancellationToken cancellationToken)
    {
        var volume = instance.Volume;
        if (volume != null && !optionsAccessor.Value.S3.Enabled)
        {
            throw new SandboxConflictException(
                $"Node '{originalNode.Name}' cannot fit {newCpuMillis}m CPU / {newMemoryMiB}Mi memory (pool '{targetPool ?? ""}') and S3 volume migration is disabled.",
                "InsufficientNodeCapacity");
        }

        // Pre-select the target node BEFORE stopping the running container so we fail cleanly if no node fits.
        var allNodes = await dbContext.Nodes.ToListAsync(cancellationToken);
        var candidateNodes = allNodes.Where(n => n.Id != originalNode.Id).ToList();
        var (migCpuOvercommit, migMemOvercommit, migStrategy) = optionsAccessor.Value.ResolveSchedulingPolicy(targetPool);
        var targetNode = scheduler.SelectNode(candidateNodes, new SchedulingRequest(
            RequestedCpuMillis: newCpuMillis,
            RequestedMemoryMiB: newMemoryMiB,
            NodeSelector: targetSelector,
            PreferredRegion: originalNode.Region,
            PreferredNodeId: null,
            Strategy: migStrategy,
            CpuOvercommitRatio: migCpuOvercommit,
            MemoryOvercommitRatio: migMemOvercommit,
            EnforceSingleInstanceFitsNode: true,
            LiveTelemetry: telemetryRegistry?.GetFreshSnapshot(),
            MinAvailableMemoryMiB: optionsAccessor.Value.MinNodeAvailableMemoryMiB,
            MinAvailableDiskGiB: optionsAccessor.Value.MinNodeAvailableDiskGiB));

        var oldCpuMillis = instance.CpuMillis;
        var oldMemoryMiB = instance.MemoryMiB;

        // 1. Stop container on the original node so filesystem buffers flush before pushing the volume to S3.
        if (!string.IsNullOrWhiteSpace(instance.SandboxId) && originalNode.HealthStatus != NodeHealthStatus.Unhealthy)
        {
            try
            {
                _ = await nodeGateway.StopSandboxAsync(originalNode.BaseUrl, originalNodeToken, instance.SandboxId, 10, cancellationToken);
            }
            catch (SandboxNotFoundException)
            {
            }
        }

        originalNode.ActiveSandboxes = Math.Max(0, originalNode.ActiveSandboxes - 1);
        originalNode.AllocatedCpuMillis = Math.Max(0, originalNode.AllocatedCpuMillis - oldCpuMillis);
        originalNode.AllocatedMemoryMiB = Math.Max(0, originalNode.AllocatedMemoryMiB - oldMemoryMiB);
        instance.State = SandboxStateNames.Stopped;
        instance.UpdatedAt = DateTimeOffset.UtcNow;

        // 2. Push the latest volume data to S3. If this fails, roll back by restarting the container on originalNode.
        if (volume != null)
        {
            try
            {
                await PushVolumeToS3StrictAsync(volume, originalNode, originalNodeToken, cancellationToken);
            }
            catch
            {
                if (!string.IsNullOrWhiteSpace(instance.SandboxId) && originalNode.HealthStatus != NodeHealthStatus.Unhealthy)
                {
                    try
                    {
                        _ = await nodeGateway.StartSandboxAsync(originalNode.BaseUrl, originalNodeToken, instance.SandboxId, CancellationToken.None);
                        originalNode.ActiveSandboxes += 1;
                        originalNode.AllocatedCpuMillis += oldCpuMillis;
                        originalNode.AllocatedMemoryMiB += oldMemoryMiB;
                        instance.State = SandboxStateNames.Running;
                        volume.State = "Attached";
                        volume.LeaseNodeId = originalNode.Id;
                        instance.UpdatedAt = DateTimeOffset.UtcNow;
                        await dbContext.SaveChangesAsync(CancellationToken.None);
                    }
                    catch
                    {
                        await dbContext.SaveChangesAsync(CancellationToken.None);
                    }
                }
                else
                {
                    await dbContext.SaveChangesAsync(CancellationToken.None);
                }

                throw;
            }
        }

        // 3. Commit the new spec & pool, then cold-wake onto targetNode.
        ApplyInstanceSpecMetadata(instance, newCpuMillis, newMemoryMiB, newPidsLimit, targetPool, targetRestartPolicy, targetSelector);
        await dbContext.SaveChangesAsync(cancellationToken);

        var startRequest = request.ColdStartEnvOverrides is { Count: > 0 }
            ? new StartInstanceRequest { ColdStartEnvOverrides = request.ColdStartEnvOverrides }
            : null;

        return await ColdWakeInstanceOnAnotherNodeAsync(
            caller,
            instance,
            tenant,
            originalNode,
            originalNodeToken,
            volume,
            startRequest,
            cancellationToken,
            preferredTargetNode: targetNode,
            auditAction: "instance.update_resources_migrate",
            customStatusReason: "migrated_for_resize",
            customStatusMessage: $"Migrated from '{originalNode.Name}' to '{targetNode.Name}' for resize ({newCpuMillis}m CPU / {newMemoryMiB}Mi memory).");
    }

    private async Task PushVolumeToS3StrictAsync(
        SandboxVolume volume,
        SandboxNode node,
        string nodeToken,
        CancellationToken cancellationToken)
    {
        var s3 = optionsAccessor.Value.S3;
        if (volume.Generation == 0 && volume.SyncedGeneration == 0)
        {
            try
            {
                var local = await nodeGateway.EnsureVolumeAsync(
                    node.BaseUrl,
                    nodeToken,
                    new CreateVolumeRequest { VolumeId = volume.VolumeName, SizeGb = volume.SizeGb },
                    cancellationToken);
                if (local.Generation > 0)
                {
                    volume.Generation = local.Generation;
                }
            }
            catch
            {
            }
        }

        var nextGeneration = volume.Generation + 1;
        var previousState = volume.State;
        volume.State = "Syncing";
        volume.UpdatedAt = DateTimeOffset.UtcNow;

        PushVolumeS3Response pushResult;
        try
        {
            pushResult = await nodeGateway.PushVolumeS3Async(
                node.BaseUrl,
                nodeToken,
                volume.VolumeName,
                new PushVolumeS3Request
                {
                    S3 = BuildS3TargetDto(s3),
                    ExpectedGeneration = volume.Generation,
                    NextGeneration = nextGeneration,
                    EncryptionKeyBase64 = DeriveVolumeEncryptionKeyBase64(s3, volume.VolumeName)
                },
                cancellationToken);
        }
        catch
        {
            volume.State = string.Equals(previousState, "Syncing", StringComparison.OrdinalIgnoreCase)
                ? "LocalOnly"
                : previousState;
            volume.UpdatedAt = DateTimeOffset.UtcNow;
            throw;
        }

        volume.Generation = pushResult.Generation;
        volume.SyncedGeneration = pushResult.Generation;
        volume.S3SnapshotKey = pushResult.SnapshotKey;
        volume.S3SnapshotSha256 = pushResult.Sha256;
        volume.LastSyncedAt = pushResult.SyncedAt;
        volume.LeaseNodeId = null;
        volume.State = "Cached";
        volume.UpdatedAt = DateTimeOffset.UtcNow;
    }

    private static Dictionary<string, string>? BuildEffectiveSelector(SandboxInstance instance, string? effectivePool)
    {
        var selector = DeserializeOrDefault<Dictionary<string, string>>(instance.NodeSelectorJson);
        var copy = selector != null
            ? new Dictionary<string, string>(selector, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(effectivePool))
        {
            copy["pool"] = effectivePool.Trim();
        }

        return copy.Count > 0 ? copy : null;
    }

    private static void ApplyInstanceSpecMetadata(
        SandboxInstance instance,
        int newCpuMillis,
        long newMemoryMiB,
        long? newPidsLimit,
        string? targetPool,
        string? targetRestartPolicy,
        Dictionary<string, string>? targetSelector)
    {
        instance.CpuMillis = newCpuMillis;
        instance.MemoryMiB = newMemoryMiB;
        instance.PidsLimit = newPidsLimit;
        instance.Pool = targetPool;
        instance.RestartPolicy = targetRestartPolicy;
        instance.NodeSelectorJson = targetSelector is { Count: > 0 }
            ? JsonSerializer.Serialize(targetSelector, JsonOptions)
            : null;
        if (instance.Volume != null && !string.IsNullOrWhiteSpace(targetPool))
        {
            instance.Volume.Pool = targetPool;
        }
    }

    public Task DeleteInstanceAsync(CallerIdentity caller, Guid instanceId, CancellationToken cancellationToken)
        => DeleteInstanceAsync(caller, instanceId, deleteVolume: false, cancellationToken);

    public async Task DeleteInstanceAsync(CallerIdentity caller, Guid instanceId, bool deleteVolume, CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);
        var instance = await GetAuthorizedInstanceAsync(caller, instanceId, cancellationToken);
        var (node, token) = ResolveNodeConnection(instance);

        var volume = instance.Volume;
        var consumesCompute = SandboxStateNames.ConsumesComputeCapacity(instance.State);

        // When preserving the volume (default), stop the container first so writes flush cleanly before pushing S3.
        if (volume != null && !deleteVolume)
        {
            if (consumesCompute && !string.IsNullOrWhiteSpace(instance.SandboxId))
            {
                try
                {
                    _ = await nodeGateway.StopSandboxAsync(node.BaseUrl, token, instance.SandboxId, 10, cancellationToken);
                }
                catch
                {
                }
            }

            if (IsS3Configured() && !string.Equals(volume.State, "ArchivedOnly", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    await PushVolumeToS3CoreAsync(volume, node, token, cancellationToken);
                }
                catch
                {
                    // Best-effort S3 sync on instance deletion; local volume remains intact on node.
                }
            }

            volume.LeaseNodeId = null;
            if (!string.Equals(volume.State, "ArchivedOnly", StringComparison.OrdinalIgnoreCase))
            {
                volume.CurrentNodeId = node.Id;
                volume.State = "Cached";
            }

            volume.UpdatedAt = DateTimeOffset.UtcNow;
        }

        if (!string.IsNullOrWhiteSpace(instance.SandboxId))
        {
            await nodeGateway.DeleteSandboxAsync(node.BaseUrl, token, instance.SandboxId, cancellationToken);
        }

        if (volume != null && deleteVolume)
        {
            try
            {
                await nodeGateway.DeleteVolumeAsync(node.BaseUrl, token, volume.VolumeName, cancellationToken);
            }
            catch
            {
            }
        }

        if (consumesCompute)
        {
            node.ActiveSandboxes = Math.Max(0, node.ActiveSandboxes - 1);
            node.AllocatedCpuMillis = Math.Max(0, node.AllocatedCpuMillis - instance.CpuMillis);
            node.AllocatedMemoryMiB = Math.Max(0, node.AllocatedMemoryMiB - instance.MemoryMiB);
        }

        var slug = instance.Slug;
        var tenantId = instance.TenantId;
        dbContext.Instances.Remove(instance);
        if (volume != null && deleteVolume)
        {
            dbContext.Volumes.Remove(volume);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        previewRouting.EvictRoute(slug);
        await auditLog.WriteAsync(tenantId, caller.ActorName, caller.Role.ToString(), "instance.delete", "SandboxInstance", instanceId.ToString(), true, $"slug={slug}, deleteVolume={deleteVolume}", cancellationToken);
    }

    public async Task<ExecuteCommandResponse> ExecuteCommandAsync(CallerIdentity caller, Guid instanceId, ExecuteCommandRequest request, CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);
        var instance = await GetAuthorizedInstanceAsync(caller, instanceId, cancellationToken);
        var (node, token) = ResolveNodeConnection(instance);

        var result = await nodeGateway.ExecuteCommandAsync(node.BaseUrl, token, instance.SandboxId, request, cancellationToken)
            ?? throw new SandboxNotFoundException("Sandbox was not found on the hosting node.");

        instance.LastActivityAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);

        await auditLog.WriteAsync(instance.TenantId, caller.ActorName, caller.Role.ToString(), "instance.exec", "SandboxInstance", instance.Id.ToString(), result.ExitCode == 0, $"exit={result.ExitCode}", cancellationToken);
        return result;
    }

    public async Task<(SandboxNode Node, string PlainToken, string SandboxId)> PrepareCommandStreamAsync(CallerIdentity caller, Guid instanceId, CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);
        var instance = await GetAuthorizedInstanceAsync(caller, instanceId, cancellationToken);
        var (node, token) = ResolveNodeConnection(instance);
        instance.LastActivityAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        await auditLog.WriteAsync(instance.TenantId, caller.ActorName, caller.Role.ToString(), "instance.exec.stream", "SandboxInstance", instance.Id.ToString(), true, null, cancellationToken);
        return (node, token, instance.SandboxId);
    }

    public async Task<ListFilesResponse> ListFilesAsync(CallerIdentity caller, Guid instanceId, string path, CancellationToken cancellationToken)
    {
        var instance = await GetAuthorizedInstanceAsync(caller, instanceId, cancellationToken);
        var (node, token) = ResolveNodeConnection(instance);
        return await nodeGateway.ListFilesAsync(node.BaseUrl, token, instance.SandboxId, path, cancellationToken)
               ?? throw new SandboxNotFoundException("Directory or sandbox not found.");
    }

    public async Task<ReadFileResponse> ReadFileAsync(CallerIdentity caller, Guid instanceId, string path, CancellationToken cancellationToken)
    {
        var instance = await GetAuthorizedInstanceAsync(caller, instanceId, cancellationToken);
        var (node, token) = ResolveNodeConnection(instance);
        return await nodeGateway.ReadFileAsync(node.BaseUrl, token, instance.SandboxId, path, cancellationToken)
               ?? throw new SandboxNotFoundException("File or sandbox not found.");
    }

    public async Task WriteFileAsync(CallerIdentity caller, Guid instanceId, WriteFileRequest request, CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);
        var instance = await GetAuthorizedInstanceAsync(caller, instanceId, cancellationToken);
        var (node, token) = ResolveNodeConnection(instance);
        var ok = await nodeGateway.WriteFileAsync(node.BaseUrl, token, instance.SandboxId, request, cancellationToken);
        if (!ok)
        {
            throw new SandboxNotFoundException("Sandbox not found on hosting node.");
        }

        instance.LastActivityAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<SearchFilesResponse> SearchFilesAsync(CallerIdentity caller, Guid instanceId, SearchFilesRequest request, CancellationToken cancellationToken)
    {
        var instance = await GetAuthorizedInstanceAsync(caller, instanceId, cancellationToken);
        var (node, token) = ResolveNodeConnection(instance);
        return await nodeGateway.SearchFilesAsync(node.BaseUrl, token, instance.SandboxId, request, cancellationToken)
               ?? throw new SandboxNotFoundException("Sandbox not found on hosting node.");
    }

    public async Task<object> CreateSnapshotAsync(CallerIdentity caller, Guid instanceId, CreateInstanceSnapshotRequest request, CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);
        var instance = await GetAuthorizedInstanceAsync(caller, instanceId, cancellationToken);
        var (node, token) = ResolveNodeConnection(instance);

        var repo = string.IsNullOrWhiteSpace(request.Repository)
            ? $"opensandbox-snapshots/{instance.Slug}"
            : request.Repository.Trim().ToLowerInvariant();
        var tag = string.IsNullOrWhiteSpace(request.Tag)
            ? DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture)
            : request.Tag.Trim();

        var snapshot = await nodeGateway.CreateSnapshotAsync(
            node.BaseUrl,
            token,
            instance.SandboxId,
            new CreateSandboxSnapshotRequest
            {
                Repository = repo,
                Tag = tag,
                Comment = request.Comment,
                PauseContainer = request.PauseContainer
            },
            cancellationToken)
            ?? throw new SandboxNotFoundException("Sandbox was not found on the hosting node.");

        Guid? createdVersionId = null;
        if (request.SaveAsTemplateVersion && instance.TemplateId.HasValue)
        {
            var template = await dbContext.Templates
                .Include(static t => t.Versions)
                .FirstOrDefaultAsync(t => t.Id == instance.TemplateId.Value, cancellationToken);

            if (template != null && (caller.Role == PlatformRole.PlatformAdmin || (caller.Role == PlatformRole.TenantAdmin && template.TenantId == caller.TenantId)))
            {
                var baseVersion = template.Versions.FirstOrDefault(v => v.Id == instance.TemplateVersionId);
                var nextVerName = string.IsNullOrWhiteSpace(request.NewTemplateVersion) ? $"snap-{tag}" : request.NewTemplateVersion.Trim();
                var newVersion = new AppTemplateVersion
                {
                    TemplateId = template.Id,
                    Version = nextVerName,
                    Image = snapshot.ImageUri,
                    EntrypointJson = baseVersion?.EntrypointJson ?? "[]",
                    DefaultCpu = ResourceQuantityParser.FormatCpuMillis(instance.CpuMillis),
                    DefaultMemory = ResourceQuantityParser.FormatMemoryMiB(instance.MemoryMiB),
                    DefaultTimeoutSeconds = baseVersion?.DefaultTimeoutSeconds ?? 3600,
                    AllowNeverExpires = baseVersion?.AllowNeverExpires ?? false,
                    NetworkPolicyAction = instance.NetworkPolicyAction,
                    NodeSelectorJson = baseVersion?.NodeSelectorJson ?? "{}",
                    PortsJson = instance.PortsJson,
                    ParametersJson = baseVersion?.ParametersJson ?? "[]",
                    EnvTemplatesJson = baseVersion?.EnvTemplatesJson ?? "{}",
                    FileTemplatesJson = baseVersion?.FileTemplatesJson ?? "[]",
                    WorkspaceMountPath = baseVersion?.WorkspaceMountPath
                };
                dbContext.TemplateVersions.Add(newVersion);
                template.CurrentVersionId = newVersion.Id;
                template.UpdatedAt = DateTimeOffset.UtcNow;
                await dbContext.SaveChangesAsync(cancellationToken);
                createdVersionId = newVersion.Id;
            }
        }

        await auditLog.WriteAsync(
            instance.TenantId,
            caller.ActorName,
            caller.Role.ToString(),
            "instance.snapshot",
            "SandboxInstance",
            instance.Id.ToString(),
            true,
            $"image={snapshot.ImageUri}",
            cancellationToken);

        return new
        {
            instance.Id,
            instance.Slug,
            snapshot.ImageId,
            snapshot.ImageUri,
            snapshot.CreatedAt,
            TemplateVersionId = createdVersionId
        };
    }

    public async Task<SandboxLogsResponse> GetLogsAsync(CallerIdentity caller, Guid instanceId, int tail, CancellationToken cancellationToken)
    {
        var instance = await GetAuthorizedInstanceAsync(caller, instanceId, cancellationToken);
        var (node, token) = ResolveNodeConnection(instance);
        return await nodeGateway.GetLogsAsync(node.BaseUrl, token, instance.SandboxId, tail, cancellationToken)
               ?? throw new SandboxNotFoundException("Sandbox was not found on the hosting node.");
    }

    public async Task<SandboxUsageResponse> GetStatsAsync(CallerIdentity caller, Guid instanceId, CancellationToken cancellationToken)
    {
        var instance = await GetAuthorizedInstanceAsync(caller, instanceId, cancellationToken);
        var (node, token) = ResolveNodeConnection(instance);
        return await nodeGateway.GetStatsAsync(node.BaseUrl, token, instance.SandboxId, cancellationToken)
               ?? throw new SandboxNotFoundException("Sandbox stats unavailable.");
    }

    public (SandboxNode Node, string PlainToken) ResolveNodeConnection(SandboxInstance instance)
    {
        var node = instance.Node ?? throw new SandboxNotFoundException("Hosting node not found.");
        var token = string.IsNullOrWhiteSpace(node.ApiTokenCipherText)
            ? string.Empty
            : secretProtection.UnprotectNodeToken(node.ApiTokenCipherText);
        return (node, token);
    }

    private async Task EnforceTenantQuotaAsync(
        Tenant tenant,
        int requestedCpuMillis,
        long requestedMemoryMiB,
        int timeoutSeconds,
        bool neverExpires,
        CancellationToken cancellationToken)
    {
        if (neverExpires && !tenant.AllowNeverExpires)
        {
            throw new SandboxForbiddenException($"Tenant '{tenant.Slug}' is not permitted to create non-expiring sandboxes.", "QuotaExceeded");
        }

        if (!neverExpires && timeoutSeconds > tenant.MaxTimeoutSeconds)
        {
            throw new SandboxValidationException(
                $"Requested timeout {timeoutSeconds}s exceeds tenant maximum of {tenant.MaxTimeoutSeconds}s.");
        }

        if (requestedCpuMillis > tenant.MaxSandboxCpuMillis)
        {
            throw new SandboxForbiddenException(
                $"Requested CPU {requestedCpuMillis}m exceeds tenant per-sandbox limit of {tenant.MaxSandboxCpuMillis}m.",
                "QuotaExceeded");
        }

        if (requestedMemoryMiB > tenant.MaxSandboxMemoryMiB)
        {
            throw new SandboxForbiddenException(
                $"Requested memory {requestedMemoryMiB}Mi exceeds tenant per-sandbox limit of {tenant.MaxSandboxMemoryMiB}Mi.",
                "QuotaExceeded");
        }

        var active = await dbContext.Instances
            .AsNoTracking()
            .Where(x => x.TenantId == tenant.Id && x.State != SandboxStateNames.Deleted && x.State != SandboxStateNames.Stopped)
            .Select(static x => new { x.CpuMillis, x.MemoryMiB })
            .ToListAsync(cancellationToken);

        if (active.Count >= tenant.MaxConcurrentSandboxes)
        {
            throw new SandboxForbiddenException(
                $"Tenant '{tenant.Slug}' reached max concurrent sandboxes quota ({active.Count}/{tenant.MaxConcurrentSandboxes}).",
                "QuotaExceeded");
        }

        var usedCpu = active.Sum(static x => x.CpuMillis);
        if (usedCpu + requestedCpuMillis > tenant.MaxTotalCpuMillis)
        {
            throw new SandboxForbiddenException(
                $"Tenant '{tenant.Slug}' CPU quota exceeded ({usedCpu + requestedCpuMillis}m > {tenant.MaxTotalCpuMillis}m).",
                "QuotaExceeded");
        }

        var usedMem = active.Sum(static x => x.MemoryMiB);
        if (usedMem + requestedMemoryMiB > tenant.MaxTotalMemoryMiB)
        {
            throw new SandboxForbiddenException(
                $"Tenant '{tenant.Slug}' memory quota exceeded ({usedMem + requestedMemoryMiB}Mi > {tenant.MaxTotalMemoryMiB}Mi).",
                "QuotaExceeded");
        }
    }

    private async Task<AppTemplate> ResolveTemplateAsync(Guid tenantId, Guid? templateId, string? templateSlug, CancellationToken cancellationToken)
    {
        IQueryable<AppTemplate> query = dbContext.Templates
            .Include(static x => x.Versions)
            .Where(x => x.IsEnabled && (x.TenantId == null || x.TenantId == tenantId));

        AppTemplate? template = templateId.HasValue
            ? await query.FirstOrDefaultAsync(x => x.Id == templateId.Value, cancellationToken)
            : await query
                .OrderByDescending(static x => x.TenantId != null) // prefer tenant-specific override over global template
                .FirstOrDefaultAsync(x => x.Slug == templateSlug!.Trim().ToLowerInvariant(), cancellationToken);

        return template ?? throw new SandboxNotFoundException("Template not found or inaccessible.");
    }

    private static Task<AppTemplateVersion> ResolveTemplateVersionAsync(AppTemplate template, string? requestedVersion, CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        AppTemplateVersion? version = !string.IsNullOrWhiteSpace(requestedVersion)
            ? template.Versions.FirstOrDefault(v => string.Equals(v.Version, requestedVersion.Trim(), StringComparison.OrdinalIgnoreCase))
            : template.Versions.FirstOrDefault(v => v.Id == template.CurrentVersionId)
              ?? template.Versions.OrderByDescending(static v => v.CreatedAt).FirstOrDefault();

        if (version == null)
        {
            throw new SandboxNotFoundException($"Template '{template.Slug}' has no matching version.");
        }

        return Task.FromResult(version);
    }

    private static Guid ResolveTargetTenantId(CallerIdentity caller, Guid? requestedTenantId)
    {
        if (caller.Role == PlatformRole.PlatformAdmin)
        {
            if (requestedTenantId.HasValue)
            {
                return requestedTenantId.Value;
            }

            if (caller.TenantId.HasValue)
            {
                return caller.TenantId.Value;
            }

            throw new SandboxValidationException("tenantId is required when acting as global PlatformAdmin.");
        }

        if (!caller.TenantId.HasValue)
        {
            throw new SandboxForbiddenException("API key is not bound to a tenant.");
        }

        if (requestedTenantId.HasValue && requestedTenantId.Value != caller.TenantId.Value)
        {
            throw new SandboxForbiddenException("Cannot operate on a different tenant.");
        }

        return caller.TenantId.Value;
    }

    private bool ShouldHibernateVolumeToS3(SandboxInstance instance, SandboxVolume volume)
    {
        var s3 = optionsAccessor.Value.S3;
        if (!s3.Enabled || string.IsNullOrWhiteSpace(s3.Endpoint) || string.IsNullOrWhiteSpace(s3.Bucket))
        {
            return false;
        }

        var pool = !string.IsNullOrWhiteSpace(volume.Pool) ? volume.Pool : instance.Pool ?? "free";
        return s3.HibernateToS3Pools.Any(p => string.Equals(p, pool, StringComparison.OrdinalIgnoreCase));
    }

    private bool CanColdWakeFromS3(SandboxVolume? volume)
    {
        var s3 = optionsAccessor.Value.S3;
        return volume != null
               && s3.Enabled
               && !string.IsNullOrWhiteSpace(s3.Endpoint)
               && !string.IsNullOrWhiteSpace(s3.Bucket)
               && volume.SyncedGeneration > 0
               && !string.Equals(volume.State, "LocalOnly", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPaidPool(SandboxInstance instance)
        => string.Equals(instance.Pool, "paid", StringComparison.OrdinalIgnoreCase)
           || string.Equals(instance.Volume?.Pool, "paid", StringComparison.OrdinalIgnoreCase);

    private static VolumeS3TargetDto BuildS3TargetDto(S3StorageOptions s3) => new()
    {
        Endpoint = s3.Endpoint,
        Bucket = s3.Bucket,
        Region = s3.Region,
        AccessKeyId = s3.AccessKeyId,
        SecretAccessKey = s3.SecretAccessKey,
        SessionToken = s3.SessionToken,
        UsePathStyle = s3.UsePathStyle,
        Prefix = s3.Prefix
    };

    private static string? DeriveVolumeEncryptionKeyBase64(S3StorageOptions s3, string volumeName)
    {
        if (string.IsNullOrWhiteSpace(s3.MasterEncryptionKeyBase64))
        {
            return null;
        }

        var masterKey = Convert.FromBase64String(s3.MasterEncryptionKeyBase64.Trim());
        var derived = HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            masterKey,
            outputLength: 32,
            salt: "opensandbox-volume-v1"u8.ToArray(),
            info: Encoding.UTF8.GetBytes(volumeName));
        return Convert.ToBase64String(derived);
    }

    private bool HasNodeCapacityForWake(SandboxNode node, SandboxInstance instance)
    {
        var (cpuOvercommit, memOvercommit, _) = optionsAccessor.Value.ResolveSchedulingPolicy(instance.Pool);
        var liveSnap = telemetryRegistry?.GetFresh(node.Id);
        return NodeScheduler.HasLiveHeadroom(
                liveSnap,
                optionsAccessor.Value.MinNodeAvailableMemoryMiB,
                optionsAccessor.Value.MinNodeAvailableDiskGiB)
            && NodeScheduler.HasCapacity(
                node,
                instance.CpuMillis,
                instance.MemoryMiB,
                checkSandboxSlot: true,
                cpuOvercommit,
                memOvercommit);
    }

    private void EnsureNodeHasCapacityForWake(SandboxNode node, SandboxInstance instance)
    {
        if (node.HealthStatus == NodeHealthStatus.Unhealthy || node.Status != NodeStatus.Active)
        {
            throw new SandboxConflictException(
                $"Hosting node '{node.Name}' is currently unavailable.",
                "NodeUnavailable");
        }

        if (!HasNodeCapacityForWake(node, instance))
        {
            throw new SandboxConflictException(
                $"Hosting node '{node.Name}' does not have enough capacity to start instance '{instance.Slug}' ({instance.CpuMillis}m CPU / {instance.MemoryMiB}Mi memory).",
                "InsufficientNodeCapacity");
        }
    }

    private static void EnsureCanMutate(CallerIdentity caller)
    {
        if (caller.Role == PlatformRole.Viewer)
        {
            throw new SandboxForbiddenException("Viewer role has read-only access.");
        }
    }

    private static string NormalizeOrGenerateSlug(string? requestedSlug, string? name)
    {
        var raw = !string.IsNullOrWhiteSpace(requestedSlug) ? requestedSlug : name;
        var builder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(raw))
        {
            foreach (var ch in raw.Trim().ToLowerInvariant())
            {
                if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
                {
                    builder.Append(ch);
                }
                else if (builder.Length > 0 && builder[^1] != '-')
                {
                    builder.Append('-');
                }
            }
        }

        var prefix = builder.ToString().Trim('-');
        if (prefix.Length > 24)
        {
            prefix = prefix[..24].TrimEnd('-');
        }

        if (!string.IsNullOrWhiteSpace(requestedSlug) && !string.IsNullOrWhiteSpace(prefix))
        {
            return prefix;
        }

        var suffix = Guid.NewGuid().ToString("N")[..8];
        return string.IsNullOrWhiteSpace(prefix) ? $"app-{suffix}" : $"{prefix}-{suffix}";
    }

    private static T? DeserializeOrDefault<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return default;
        }
    }
}
