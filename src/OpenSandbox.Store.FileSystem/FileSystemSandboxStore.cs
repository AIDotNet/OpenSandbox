using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenSandbox.Abstractions.Contracts;
using OpenSandbox.Abstractions.Services;
using OpenSandbox.Store.FileSystem.Options;

namespace OpenSandbox.Store.FileSystem;

public sealed class FileSystemSandboxStore : ISandboxStore, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly string _storePath;
    private List<SandboxRecord>? _cache;

    public FileSystemSandboxStore(IHostEnvironment environment, IOptions<FileSystemStoreOptions> options)
    {
        var configuredPath = options.Value.StorePath;
        _storePath = Path.IsPathRooted(configuredPath)
            ? configuredPath
            : Path.Combine(environment.ContentRootPath, configuredPath);

        var directory = Path.GetDirectoryName(_storePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    public async Task<IReadOnlyList<SandboxRecord>> ListAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var items = await EnsureLoadedAsync(cancellationToken);
            return items.Select(CloneRecord).ToList();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<SandboxRecord?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var items = await EnsureLoadedAsync(cancellationToken);
            var found = items.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            return found == null ? null : CloneRecord(found);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task UpsertAsync(SandboxRecord record, CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var items = await EnsureLoadedAsync(cancellationToken);
            var clone = CloneRecord(record);
            var index = items.FindIndex(x => string.Equals(x.Id, record.Id, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                items[index] = clone;
            }
            else
            {
                items.Add(clone);
            }

            await SaveAtomicAsync(items, cancellationToken);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task RemoveAsync(string id, CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var items = await EnsureLoadedAsync(cancellationToken);
            var removed = items.RemoveAll(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                await SaveAtomicAsync(items, cancellationToken);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<List<SandboxRecord>> EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        if (_cache != null)
        {
            return _cache;
        }

        if (!File.Exists(_storePath))
        {
            _cache = [];
            return _cache;
        }

        await using var stream = File.OpenRead(_storePath);
        _cache = await JsonSerializer.DeserializeAsync<List<SandboxRecord>>(stream, JsonOptions, cancellationToken) ?? [];
        return _cache;
    }

    private async Task SaveAtomicAsync(List<SandboxRecord> items, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_storePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{_storePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(stream, items, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, _storePath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }

            throw;
        }
    }

    public void Dispose()
    {
        _lock.Dispose();
    }

    private static SandboxRecord CloneRecord(SandboxRecord source)
    {
        return new SandboxRecord
        {
            Id = source.Id,
            ContainerName = source.ContainerName,
            ContainerId = source.ContainerId,
            Image = source.Image,
            Entrypoint = [.. source.Entrypoint],
            Metadata = source.Metadata == null ? null : new Dictionary<string, string>(source.Metadata),
            Env = source.Env == null ? null : new Dictionary<string, string>(source.Env),
            Volumes = source.Volumes?.Select(static v => new SandboxVolumeSpec
            {
                Name = v.Name,
                MountPath = v.MountPath,
                ReadOnly = v.ReadOnly,
                SubPath = v.SubPath,
                Host = v.Host == null ? null : new SandboxHostVolume { Path = v.Host.Path }
            }).ToList(),
            NetworkPolicy = source.NetworkPolicy == null
                ? null
                : new SandboxNetworkPolicy { DefaultAction = source.NetworkPolicy.DefaultAction },
            ResourceLimits = source.ResourceLimits == null
                ? null
                : new SandboxResourceLimits { Cpu = source.ResourceLimits.Cpu, Memory = source.ResourceLimits.Memory },
            TimeoutSeconds = source.TimeoutSeconds,
            NeverExpires = source.NeverExpires,
            CreatedAt = source.CreatedAt,
            ExpiresAt = source.ExpiresAt,
            LastKnownState = source.LastKnownState,
            LastKnownReason = source.LastKnownReason,
            LastKnownMessage = source.LastKnownMessage
        };
    }
}
