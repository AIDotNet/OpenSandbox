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

public sealed class InstanceOrchestrationService(
    ControlPlaneDbContext dbContext,
    NodeScheduler scheduler,
    ISandboxNodeGateway nodeGateway,
    WarmPoolService warmPoolService,
    SecretProtectionService secretProtection,
    PreviewRoutingService previewRouting,
    AuditLogService auditLog,
    IOptions<ControlPlaneOptions> optionsAccessor)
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

        // Attempt instant Warm Pool claim when deploying from a template without custom image/entrypoint/env overrides.
        SandboxNode selectedNode;
        string nodeToken;
        string sandboxId;
        string? containerId;
        string initialState;
        string? initialReason;
        string? initialMessage;
        bool claimedFromWarmPool = false;

        var canUseWarmPool = version != null
                             && string.IsNullOrWhiteSpace(request.Image)
                             && request.Entrypoint == null
                             && rendered.Env.Count == 0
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
            selectedNode = scheduler.SelectNode(nodes, new SchedulingRequest(
                RequestedCpuMillis: cpuMillis,
                RequestedMemoryMiB: memoryMiB,
                NodeSelector: mergedSelector,
                PreferredRegion: request.PreferredRegion,
                PreferredNodeId: request.PreferredNodeId,
                Strategy: optionsAccessor.Value.SchedulingStrategy));

            nodeToken = string.IsNullOrWhiteSpace(selectedNode.ApiTokenCipherText)
                ? string.Empty
                : secretProtection.UnprotectNodeToken(selectedNode.ApiTokenCipherText);

            var createSandboxRequest = new CreateSandboxRequest
            {
                Image = new ImageSpec { Uri = image },
                Entrypoint = entrypoint.Count > 0 ? entrypoint : null,
                Timeout = neverExpires ? 0 : timeoutSeconds,
                NeverExpires = neverExpires,
                ResourceLimits = new ResourceLimits
                {
                    Cpu = ResourceQuantityParser.FormatCpuMillis(cpuMillis),
                    Memory = ResourceQuantityParser.FormatMemoryMiB(memoryMiB)
                },
                Env = rendered.Env.Count > 0 ? rendered.Env : null,
                NetworkPolicy = new NetworkPolicy { DefaultAction = networkAction },
                Metadata = new Dictionary<string, string>
                {
                    ["tenantId"] = tenant.Id.ToString(),
                    ["tenantSlug"] = tenant.Slug,
                    ["instanceSlug"] = slug,
                    ["managedBy"] = "opensandbox-controlplane"
                }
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
            CpuMillis = cpuMillis,
            MemoryMiB = memoryMiB,
            NetworkPolicyAction = networkAction,
            PortsJson = JsonSerializer.Serialize(ports, JsonOptions),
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

    public async Task<SandboxInstance> RunLifecycleActionAsync(CallerIdentity caller, Guid instanceId, string action, CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);
        var instance = await GetAuthorizedInstanceAsync(caller, instanceId, cancellationToken);
        var (node, token) = ResolveNodeConnection(instance);

        SandboxInfoResponse? info = action switch
        {
            "pause" => await nodeGateway.PauseSandboxAsync(node.BaseUrl, token, instance.SandboxId, cancellationToken),
            "resume" => await nodeGateway.ResumeSandboxAsync(node.BaseUrl, token, instance.SandboxId, cancellationToken),
            "restart" => await nodeGateway.RestartSandboxAsync(node.BaseUrl, token, instance.SandboxId, cancellationToken),
            _ => throw new SandboxValidationException($"Unsupported lifecycle action '{action}'.")
        };

        if (info == null)
        {
            throw new SandboxNotFoundException("Sandbox was not found on the hosting node.");
        }

        instance.State = info.Status?.State ?? instance.State;
        instance.StatusReason = info.Status?.Reason;
        instance.StatusMessage = info.Status?.Message;
        instance.LastActivityAt = DateTimeOffset.UtcNow;
        instance.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);

        await auditLog.WriteAsync(instance.TenantId, caller.ActorName, caller.Role.ToString(), $"instance.{action}", "SandboxInstance", instance.Id.ToString(), true, null, cancellationToken);
        return instance;
    }

    public async Task DeleteInstanceAsync(CallerIdentity caller, Guid instanceId, CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);
        var instance = await GetAuthorizedInstanceAsync(caller, instanceId, cancellationToken);
        var (node, token) = ResolveNodeConnection(instance);

        await nodeGateway.DeleteSandboxAsync(node.BaseUrl, token, instance.SandboxId, cancellationToken);

        node.ActiveSandboxes = Math.Max(0, node.ActiveSandboxes - 1);
        node.AllocatedCpuMillis = Math.Max(0, node.AllocatedCpuMillis - instance.CpuMillis);
        node.AllocatedMemoryMiB = Math.Max(0, node.AllocatedMemoryMiB - instance.MemoryMiB);

        var slug = instance.Slug;
        var tenantId = instance.TenantId;
        dbContext.Instances.Remove(instance);
        await dbContext.SaveChangesAsync(cancellationToken);

        previewRouting.EvictRoute(slug);
        await auditLog.WriteAsync(tenantId, caller.ActorName, caller.Role.ToString(), "instance.delete", "SandboxInstance", instanceId.ToString(), true, $"slug={slug}", cancellationToken);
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
            .Where(x => x.TenantId == tenant.Id && x.State != SandboxStateNames.Deleted)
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
