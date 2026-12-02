using Microsoft.EntityFrameworkCore;
using OpenSandbox.Abstractions;
using OpenSandbox.Contracts;
using OpenSandbox.ControlPlane.Contracts;
using OpenSandbox.ControlPlane.Domain;

namespace OpenSandbox.ControlPlane.Services;

public sealed partial class InstanceOrchestrationService
{
    public async Task<SandboxVolume> EnsureVolumeAsync(
        CallerIdentity caller,
        CreateControlPlaneVolumeRequest request,
        CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);
        ArgumentNullException.ThrowIfNull(request);

        var tenantId = ResolveTargetTenantId(caller, request.TenantId);
        var tenant = await dbContext.Tenants.FirstOrDefaultAsync(x => x.Id == tenantId && x.IsEnabled, cancellationToken)
            ?? throw new SandboxNotFoundException("Tenant not found or disabled.");

        var volumeName = request.VolumeName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(volumeName) || volumeName.Length > 128)
        {
            throw new SandboxValidationException("volumeName must be between 1 and 128 characters.");
        }

        if (request.SizeGb <= 0)
        {
            throw new SandboxValidationException("sizeGb must be a positive integer.");
        }

        var pool = string.IsNullOrWhiteSpace(request.Pool) ? "free" : request.Pool.Trim();
        var mountPath = string.IsNullOrWhiteSpace(request.MountPath) ? "/home/octo" : request.MountPath.Trim();
        var externalRef = string.IsNullOrWhiteSpace(request.ExternalRef) ? null : request.ExternalRef.Trim();

        var existing = await dbContext.Volumes
            .Include(static x => x.CurrentNode)
            .FirstOrDefaultAsync(x => x.VolumeName == volumeName, cancellationToken);
        if (existing != null)
        {
            if (existing.TenantId != tenant.Id)
            {
                throw new SandboxConflictException($"Volume '{volumeName}' belongs to another tenant.");
            }

            var changed = false;
            if (!string.IsNullOrWhiteSpace(externalRef) && !string.Equals(existing.ExternalRef, externalRef, StringComparison.Ordinal))
            {
                existing.ExternalRef = externalRef;
                changed = true;
            }

            if (existing.SizeGb != request.SizeGb)
            {
                await ApplyVolumeResizeOnNodeIfMaterializedAsync(existing, request.SizeGb, cancellationToken);
                existing.SizeGb = request.SizeGb;
                changed = true;
            }

            if (changed)
            {
                existing.UpdatedAt = DateTimeOffset.UtcNow;
                await dbContext.SaveChangesAsync(cancellationToken);
            }

            return existing;
        }

        var now = DateTimeOffset.UtcNow;
        var volume = new SandboxVolume
        {
            TenantId = tenant.Id,
            VolumeName = volumeName,
            ExternalRef = externalRef,
            Pool = pool,
            MountPath = mountPath,
            SizeGb = request.SizeGb,
            State = "Detached",
            CreatedAt = now,
            UpdatedAt = now
        };

        dbContext.Volumes.Add(volume);
        await dbContext.SaveChangesAsync(cancellationToken);

        await auditLog.WriteAsync(
            tenant.Id,
            caller.ActorName,
            caller.Role.ToString(),
            "volume.create",
            "SandboxVolume",
            volume.Id.ToString(),
            true,
            $"name={volume.VolumeName}, sizeGb={volume.SizeGb}, pool={volume.Pool}",
            cancellationToken);

        return volume;
    }

    public async Task<List<SandboxVolume>> ListVolumesAsync(CallerIdentity caller, Guid? tenantIdFilter, CancellationToken cancellationToken)
    {
        var query = dbContext.Volumes
            .Include(static x => x.CurrentNode)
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

    public async Task<SandboxVolume> GetAuthorizedVolumeAsync(CallerIdentity caller, Guid volumeId, CancellationToken cancellationToken)
    {
        var volume = await dbContext.Volumes
            .Include(static x => x.CurrentNode)
            .FirstOrDefaultAsync(x => x.Id == volumeId, cancellationToken);
        if (volume == null)
        {
            throw new SandboxNotFoundException("Volume not found.");
        }

        if (caller.Role != PlatformRole.PlatformAdmin && volume.TenantId != caller.TenantId)
        {
            throw new SandboxForbiddenException("Access to another tenant's volume is forbidden.");
        }

        return volume;
    }

    public async Task<SandboxVolume> ResizeVolumeAsync(
        CallerIdentity caller,
        Guid volumeId,
        ResizeControlPlaneVolumeRequest request,
        CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);
        ArgumentNullException.ThrowIfNull(request);
        if (request.SizeGb <= 0)
        {
            throw new SandboxValidationException("sizeGb must be a positive integer.");
        }

        var volume = await GetAuthorizedVolumeAsync(caller, volumeId, cancellationToken);
        if (volume.SizeGb == request.SizeGb)
        {
            return volume;
        }

        await ApplyVolumeResizeOnNodeIfMaterializedAsync(volume, request.SizeGb, cancellationToken);

        volume.SizeGb = request.SizeGb;
        volume.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);

        await auditLog.WriteAsync(
            volume.TenantId,
            caller.ActorName,
            caller.Role.ToString(),
            "volume.resize",
            "SandboxVolume",
            volume.Id.ToString(),
            true,
            $"name={volume.VolumeName}, sizeGb={volume.SizeGb}",
            cancellationToken);

        return volume;
    }

    /// <summary>
    /// Archives a volume (used when freezing an over-quota storage): stops any attached running instance,
    /// pushes the latest snapshot to S3 when S3 is enabled, and evicts the local node copy to reclaim SSD.
    /// </summary>
    public async Task<SandboxVolume> ArchiveVolumeAsync(
        CallerIdentity caller,
        Guid volumeId,
        ArchiveControlPlaneVolumeRequest? request,
        CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);
        var volume = await GetAuthorizedVolumeAsync(caller, volumeId, cancellationToken);
        var stopAttached = request?.StopAttachedInstance ?? true;
        var now = DateTimeOffset.UtcNow;

        var attachedInstances = await dbContext.Instances
            .Include(static x => x.Node)
            .Where(x => x.VolumeId == volume.Id && x.State != SandboxStateNames.Deleted)
            .ToListAsync(cancellationToken);

        foreach (var instance in attachedInstances)
        {
            if (instance.Node == null)
            {
                continue;
            }

            var nodeToken = string.IsNullOrWhiteSpace(instance.Node.ApiTokenCipherText)
                ? string.Empty
                : secretProtection.UnprotectNodeToken(instance.Node.ApiTokenCipherText);

            var consumesCompute = SandboxStateNames.ConsumesComputeCapacity(instance.State);
            if (consumesCompute)
            {
                if (!stopAttached)
                {
                    throw new SandboxConflictException(
                        $"Volume '{volume.VolumeName}' has running instance '{instance.Slug}'. Stop it or pass stopAttachedInstance=true.",
                        "VolumeInUse");
                }

                if (!string.IsNullOrWhiteSpace(instance.SandboxId))
                {
                    try
                    {
                        _ = await nodeGateway.StopSandboxAsync(instance.Node.BaseUrl, nodeToken, instance.SandboxId, 10, cancellationToken);
                    }
                    catch
                    {
                    }
                }

                instance.Node.ActiveSandboxes = Math.Max(0, instance.Node.ActiveSandboxes - 1);
                instance.Node.AllocatedCpuMillis = Math.Max(0, instance.Node.AllocatedCpuMillis - instance.CpuMillis);
                instance.Node.AllocatedMemoryMiB = Math.Max(0, instance.Node.AllocatedMemoryMiB - instance.MemoryMiB);
                instance.State = SandboxStateNames.Stopped;
                instance.StatusReason = "volume_archived";
                instance.StatusMessage = "Stopped because its backing storage volume was frozen/archived.";
                instance.UpdatedAt = now;
            }
        }

        if (volume.CurrentNode != null
            && !string.Equals(volume.State, "ArchivedOnly", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(volume.State, "Detached", StringComparison.OrdinalIgnoreCase))
        {
            var hostNode = volume.CurrentNode;
            var hostToken = string.IsNullOrWhiteSpace(hostNode.ApiTokenCipherText)
                ? string.Empty
                : secretProtection.UnprotectNodeToken(hostNode.ApiTokenCipherText);

            if (IsS3Configured())
            {
                await PushVolumeToS3CoreAsync(volume, hostNode, hostToken, cancellationToken);

                foreach (var instance in attachedInstances)
                {
                    if (instance.NodeId == hostNode.Id && !string.IsNullOrWhiteSpace(instance.SandboxId))
                    {
                        try
                        {
                            await nodeGateway.DeleteSandboxAsync(hostNode.BaseUrl, hostToken, instance.SandboxId, cancellationToken);
                        }
                        catch
                        {
                        }

                        instance.SandboxId = string.Empty;
                        instance.ContainerId = null;
                        instance.StatusReason = "archived_frozen";
                        instance.UpdatedAt = now;
                    }
                }

                await nodeGateway.DeleteVolumeAsync(hostNode.BaseUrl, hostToken, volume.VolumeName, cancellationToken);
                volume.CurrentNodeId = null;
                volume.CurrentNode = null;
                volume.LeaseNodeId = null;
                volume.State = "ArchivedOnly";
                volume.EvictedAt = now;
                volume.UpdatedAt = now;
            }
            else
            {
                // Without S3 configured, never destroy local data — keep the volume cached and release its lease.
                volume.LeaseNodeId = null;
                volume.State = "Cached";
                volume.UpdatedAt = now;
            }
        }
        else
        {
            volume.LeaseNodeId = null;
            volume.UpdatedAt = now;
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        await auditLog.WriteAsync(
            volume.TenantId,
            caller.ActorName,
            caller.Role.ToString(),
            "volume.archive",
            "SandboxVolume",
            volume.Id.ToString(),
            true,
            $"name={volume.VolumeName}, state={volume.State}, syncedGen={volume.SyncedGeneration}",
            cancellationToken);

        return volume;
    }

    public async Task DeleteVolumeAsync(CallerIdentity caller, Guid volumeId, CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);
        var volume = await GetAuthorizedVolumeAsync(caller, volumeId, cancellationToken);

        var inUse = await dbContext.Instances.AnyAsync(
            x => x.VolumeId == volume.Id && x.State != SandboxStateNames.Deleted,
            cancellationToken);
        if (inUse)
        {
            throw new SandboxConflictException(
                $"Volume '{volume.VolumeName}' is still attached to a sandbox instance.",
                "VolumeInUse");
        }

        if (volume.CurrentNode != null
            && volume.CurrentNode.HealthStatus != NodeHealthStatus.Unhealthy
            && !string.Equals(volume.State, "ArchivedOnly", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(volume.State, "Detached", StringComparison.OrdinalIgnoreCase))
        {
            var token = string.IsNullOrWhiteSpace(volume.CurrentNode.ApiTokenCipherText)
                ? string.Empty
                : secretProtection.UnprotectNodeToken(volume.CurrentNode.ApiTokenCipherText);
            try
            {
                await nodeGateway.DeleteVolumeAsync(volume.CurrentNode.BaseUrl, token, volume.VolumeName, cancellationToken);
            }
            catch
            {
            }
        }

        var tenantId = volume.TenantId;
        var name = volume.VolumeName;
        dbContext.Volumes.Remove(volume);
        await dbContext.SaveChangesAsync(cancellationToken);

        await auditLog.WriteAsync(
            tenantId,
            caller.ActorName,
            caller.Role.ToString(),
            "volume.delete",
            "SandboxVolume",
            volumeId.ToString(),
            true,
            $"name={name}",
            cancellationToken);
    }

    internal bool IsS3Configured()
    {
        var s3 = optionsAccessor.Value.S3;
        return s3.Enabled && !string.IsNullOrWhiteSpace(s3.Endpoint) && !string.IsNullOrWhiteSpace(s3.Bucket);
    }

    internal async Task PushVolumeToS3CoreAsync(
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
        volume.State = "Syncing";
        volume.UpdatedAt = DateTimeOffset.UtcNow;

        var pushResult = await nodeGateway.PushVolumeS3Async(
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

        volume.Generation = pushResult.Generation;
        volume.SyncedGeneration = pushResult.Generation;
        volume.S3SnapshotKey = pushResult.SnapshotKey;
        volume.S3SnapshotSha256 = pushResult.Sha256;
        volume.LastSyncedAt = pushResult.SyncedAt;
        volume.LeaseNodeId = null;
        volume.State = "Cached";
        volume.UpdatedAt = DateTimeOffset.UtcNow;
    }

    private async Task ApplyVolumeResizeOnNodeIfMaterializedAsync(
        SandboxVolume volume,
        int newSizeGb,
        CancellationToken cancellationToken)
    {
        if (volume.CurrentNodeId == null
            || string.Equals(volume.State, "Detached", StringComparison.OrdinalIgnoreCase)
            || string.Equals(volume.State, "ArchivedOnly", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var node = volume.CurrentNode
            ?? await dbContext.Nodes.FirstOrDefaultAsync(x => x.Id == volume.CurrentNodeId.Value, cancellationToken);
        if (node == null || node.HealthStatus == NodeHealthStatus.Unhealthy)
        {
            return;
        }

        var token = string.IsNullOrWhiteSpace(node.ApiTokenCipherText)
            ? string.Empty
            : secretProtection.UnprotectNodeToken(node.ApiTokenCipherText);

        var resized = await nodeGateway.ResizeVolumeAsync(
            node.BaseUrl,
            token,
            volume.VolumeName,
            new ResizeVolumeRequest { SizeGb = newSizeGb },
            cancellationToken);

        if (resized != null && resized.UsedBytes > 0)
        {
            volume.UsedBytes = resized.UsedBytes;
        }
    }

    public async Task<VolumeFileListResponse> ListVolumeFilesAsync(
        CallerIdentity caller,
        Guid volumeId,
        string? path,
        CancellationToken cancellationToken)
    {
        var (volume, node, token) = await ResolveVolumeNodeForFileAccessAsync(caller, volumeId, cancellationToken);
        var listed = await nodeGateway.ListVolumeFilesAsync(node.BaseUrl, token, volume.VolumeName, path, cancellationToken);
        if (listed.UsedBytes >= 0 && listed.UsedBytes != volume.UsedBytes)
        {
            volume.UsedBytes = listed.UsedBytes;
            volume.UpdatedAt = DateTimeOffset.UtcNow;
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return listed;
    }

    public async Task<NodeVolumeFileDownload> OpenReadVolumeFileAsync(
        CallerIdentity caller,
        Guid volumeId,
        string path,
        CancellationToken cancellationToken)
    {
        var (volume, node, token) = await ResolveVolumeNodeForFileAccessAsync(caller, volumeId, cancellationToken);
        return await nodeGateway.OpenReadVolumeFileAsync(node.BaseUrl, token, volume.VolumeName, path, cancellationToken);
    }

    public async Task<VolumeFileWriteResponse> WriteVolumeFileAsync(
        CallerIdentity caller,
        Guid volumeId,
        string path,
        Stream content,
        long? maxVolumeBytes,
        CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);
        var (volume, node, token) = await ResolveVolumeNodeForFileAccessAsync(caller, volumeId, cancellationToken);
        var effectiveLimit = maxVolumeBytes ?? (volume.SizeGb > 0 ? volume.SizeGb * 1024L * 1024L * 1024L : null);
        var written = await nodeGateway.WriteVolumeFileAsync(node.BaseUrl, token, volume.VolumeName, path, content, effectiveLimit, cancellationToken);
        volume.UsedBytes = written.UsedBytes;
        volume.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return written;
    }

    public async Task CreateVolumeDirectoryAsync(
        CallerIdentity caller,
        Guid volumeId,
        VolumeCreateDirectoryRequest request,
        CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);
        ArgumentNullException.ThrowIfNull(request);
        var (volume, node, token) = await ResolveVolumeNodeForFileAccessAsync(caller, volumeId, cancellationToken);
        await nodeGateway.CreateVolumeDirectoryAsync(node.BaseUrl, token, volume.VolumeName, request, cancellationToken);
    }

    public async Task RenameVolumeEntryAsync(
        CallerIdentity caller,
        Guid volumeId,
        VolumeRenameRequest request,
        CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);
        ArgumentNullException.ThrowIfNull(request);
        var (volume, node, token) = await ResolveVolumeNodeForFileAccessAsync(caller, volumeId, cancellationToken);
        await nodeGateway.RenameVolumeEntryAsync(node.BaseUrl, token, volume.VolumeName, request, cancellationToken);
    }

    public async Task<VolumeFileDeleteResponse> DeleteVolumeEntryAsync(
        CallerIdentity caller,
        Guid volumeId,
        string path,
        CancellationToken cancellationToken)
    {
        EnsureCanMutate(caller);
        var (volume, node, token) = await ResolveVolumeNodeForFileAccessAsync(caller, volumeId, cancellationToken);
        var deleted = await nodeGateway.DeleteVolumeEntryAsync(node.BaseUrl, token, volume.VolumeName, path, cancellationToken);
        volume.UsedBytes = deleted.UsedBytes;
        volume.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return deleted;
    }

    private async Task<(SandboxVolume Volume, SandboxNode Node, string Token)> ResolveVolumeNodeForFileAccessAsync(
        CallerIdentity caller,
        Guid volumeId,
        CancellationToken cancellationToken)
    {
        var volume = await GetAuthorizedVolumeAsync(caller, volumeId, cancellationToken);
        if (volume.State is "Syncing" or "Restoring" or "Deleting")
        {
            throw new SandboxConflictException($"Volume '{volume.VolumeName}' is currently busy ({volume.State}).", "VolumeBusy");
        }

        // Case 1: Materialized on a healthy node (Attached, Cached, LocalOnly, or Detached with CurrentNode).
        var isArchivedOnly = string.Equals(volume.State, "ArchivedOnly", StringComparison.OrdinalIgnoreCase);
        if (!isArchivedOnly && volume.CurrentNodeId.HasValue)
        {
            var currentNode = volume.CurrentNode
                ?? await dbContext.Nodes.FirstOrDefaultAsync(x => x.Id == volume.CurrentNodeId.Value, cancellationToken);
            if (currentNode != null && currentNode.HealthStatus != NodeHealthStatus.Unhealthy)
            {
                var currentToken = string.IsNullOrWhiteSpace(currentNode.ApiTokenCipherText)
                    ? string.Empty
                    : secretProtection.UnprotectNodeToken(currentNode.ApiTokenCipherText);

                if (string.Equals(volume.State, "Detached", StringComparison.OrdinalIgnoreCase))
                {
                    await nodeGateway.EnsureVolumeAsync(
                        currentNode.BaseUrl,
                        currentToken,
                        new CreateVolumeRequest { VolumeId = volume.VolumeName, SizeGb = Math.Max(1, volume.SizeGb) },
                        cancellationToken);
                    volume.State = "Cached";
                    volume.UpdatedAt = DateTimeOffset.UtcNow;
                    await dbContext.SaveChangesAsync(cancellationToken);
                }

                return (volume, currentNode, currentToken);
            }
        }

        // Case 2: Select a healthy node in the volume's pool (prefer pool label, fall back to any healthy node).
        var nodes = await dbContext.Nodes.ToListAsync(cancellationToken);
        SandboxNode selectedNode;
        var selector = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(volume.Pool))
        {
            selector["pool"] = volume.Pool;
        }

        try
        {
            selectedNode = scheduler.SelectNode(nodes, new SchedulingRequest(
                RequestedCpuMillis: 0,
                RequestedMemoryMiB: 0,
                NodeSelector: selector,
                PreferredRegion: null,
                PreferredNodeId: volume.CurrentNodeId,
                Strategy: optionsAccessor.Value.SchedulingStrategy,
                CpuOvercommitRatio: optionsAccessor.Value.CpuOvercommitRatio,
                MemoryOvercommitRatio: optionsAccessor.Value.MemoryOvercommitRatio));
        }
        catch
        {
            selectedNode = nodes
                .Where(static n => n.Status == NodeStatus.Active && n.HealthStatus != NodeHealthStatus.Unhealthy)
                .OrderBy(static n => n.ActiveSandboxes)
                .FirstOrDefault()
                ?? throw new SandboxConflictException("No healthy cluster node available to serve volume files.", "NoHealthyNode");
        }

        var selectedToken = string.IsNullOrWhiteSpace(selectedNode.ApiTokenCipherText)
            ? string.Empty
            : secretProtection.UnprotectNodeToken(selectedNode.ApiTokenCipherText);

        // Pull from S3 if the volume was archived or its previous node went unhealthy while an S3 snapshot exists.
        var needsPull = (isArchivedOnly || (volume.CurrentNodeId.HasValue && volume.CurrentNodeId != selectedNode.Id))
            && volume.SyncedGeneration > 0;
        if (needsPull)
        {
            if (!CanColdWakeFromS3(volume))
            {
                throw new SandboxConflictException(
                    $"Volume '{volume.VolumeName}' requires S3 restore to access files, but S3 storage is not configured.",
                    "VolumeRestoreUnavailable");
            }

            var s3 = optionsAccessor.Value.S3;
            await nodeGateway.PullVolumeS3Async(
                selectedNode.BaseUrl,
                selectedToken,
                volume.VolumeName,
                new PullVolumeS3Request
                {
                    S3 = BuildS3TargetDto(s3),
                    ExpectedGeneration = volume.SyncedGeneration,
                    SnapshotKey = volume.S3SnapshotKey,
                    ExpectedSha256 = volume.S3SnapshotSha256,
                    SizeGb = Math.Max(1, volume.SizeGb),
                    EncryptionKeyBase64 = DeriveVolumeEncryptionKeyBase64(s3, volume.VolumeName)
                },
                cancellationToken);
        }
        else if (isArchivedOnly)
        {
            // Archived volume with no S3 snapshot (empty volume) -> materialize an empty directory.
            await nodeGateway.EnsureVolumeAsync(
                selectedNode.BaseUrl,
                selectedToken,
                new CreateVolumeRequest { VolumeId = volume.VolumeName, SizeGb = Math.Max(1, volume.SizeGb) },
                cancellationToken);
        }
        else
        {
            await nodeGateway.EnsureVolumeAsync(
                selectedNode.BaseUrl,
                selectedToken,
                new CreateVolumeRequest { VolumeId = volume.VolumeName, SizeGb = Math.Max(1, volume.SizeGb) },
                cancellationToken);
        }

        volume.CurrentNodeId = selectedNode.Id;
        volume.CurrentNode = selectedNode;
        volume.State = "Cached";
        volume.EvictedAt = null;
        volume.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);

        return (volume, selectedNode, selectedToken);
    }
}
