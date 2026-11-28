using System.Collections.Concurrent;
using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenSandbox.Abstractions;
using OpenSandbox.Abstractions.Services;
using OpenSandbox.Runtime.Docker.Options;

namespace OpenSandbox.Runtime.Docker.Storage;

/// <summary>
/// Manages local persistent host volumes (with optional Linux XFS project quotas) and
/// generation-fenced AES-256-GCM encrypted S3 snapshot push/pull for hibernation and cross-node wake.
/// </summary>
public sealed partial class LocalManagedVolumeManager : IManagedVolumeManager, IDisposable
{
    private const string DataDirectoryName = "data";
    private const string MetadataFileName = ".opensandbox-volume.json";
    private const string GenerationFileName = ".generation";
    private static readonly byte[] EncryptedMagic = "OSB1"u8.ToArray();
    private const int AesGcmNonceSize = 12;
    private const int AesGcmTagSize = 16;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly ManagedVolumeOptions _options;
    private readonly S3SigV4Client _s3Client;
    private readonly bool _ownsS3Client;
    private readonly ILogger<LocalManagedVolumeManager> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _volumeLocks = new(StringComparer.Ordinal);
    private readonly string _rootPath;

    public LocalManagedVolumeManager(
        IOptions<DockerRuntimeOptions> options,
        ILogger<LocalManagedVolumeManager> logger)
        : this(options.Value.Volumes, new S3SigV4Client(TimeSpan.FromSeconds(Math.Max(10, options.Value.Volumes.S3TimeoutSeconds))), true, logger)
    {
    }

    internal LocalManagedVolumeManager(
        ManagedVolumeOptions options,
        S3SigV4Client s3Client,
        bool ownsS3Client,
        ILogger<LocalManagedVolumeManager> logger)
    {
        _options = options;
        _s3Client = s3Client;
        _ownsS3Client = ownsS3Client;
        _logger = logger;

        var configuredRoot = string.IsNullOrWhiteSpace(options.RootPath) ? "data/volumes" : options.RootPath.Trim();
        _rootPath = Path.GetFullPath(configuredRoot);
    }

    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9._-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex VolumeIdRegex();

    public string ResolveVolumeHostPath(string volumeId)
    {
        var normalized = ValidateVolumeId(volumeId);
        return Path.Combine(GetVolumeContainerDir(normalized), DataDirectoryName);
    }

    public async Task<ManagedVolumeInfo> EnsureVolumeAsync(string volumeId, int? sizeGb, CancellationToken cancellationToken)
    {
        var normalized = ValidateVolumeId(volumeId);
        var effectiveSizeGb = ValidateSizeGb(sizeGb ?? _options.DefaultSizeGb);

        var gate = GetLock(normalized);
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await EnsureVolumeLockedAsync(normalized, effectiveSizeGb, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ManagedVolumeInfo?> InspectVolumeAsync(string volumeId, CancellationToken cancellationToken)
    {
        var normalized = ValidateVolumeId(volumeId);
        var gate = GetLock(normalized);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var containerDir = GetVolumeContainerDir(normalized);
            var dataDir = Path.Combine(containerDir, DataDirectoryName);
            if (!Directory.Exists(dataDir))
            {
                return null;
            }

            var meta = await ReadMetadataAsync(containerDir, cancellationToken)
                       ?? new VolumeMetadataRecord
                       {
                           VolumeId = normalized,
                           SizeGb = _options.DefaultSizeGb,
                           Generation = ReadGenerationMarker(containerDir),
                           CreatedAt = Directory.GetCreationTimeUtc(dataDir),
                           UpdatedAt = Directory.GetLastWriteTimeUtc(dataDir)
                       };

            var generation = ReadGenerationMarker(containerDir);
            if (generation != meta.Generation)
            {
                meta.Generation = generation;
            }

            return BuildInfo(normalized, dataDir, meta);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ManagedVolumeInfo> ResizeVolumeAsync(string volumeId, int sizeGb, CancellationToken cancellationToken)
    {
        var normalized = ValidateVolumeId(volumeId);
        var effectiveSizeGb = ValidateSizeGb(sizeGb);

        var gate = GetLock(normalized);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var containerDir = GetVolumeContainerDir(normalized);
            var dataDir = Path.Combine(containerDir, DataDirectoryName);
            if (!Directory.Exists(dataDir))
            {
                throw new SandboxNotFoundException($"Managed volume '{normalized}' not found.");
            }

            var meta = await ReadMetadataAsync(containerDir, cancellationToken)
                       ?? new VolumeMetadataRecord
                       {
                           VolumeId = normalized,
                           SizeGb = effectiveSizeGb,
                           Generation = ReadGenerationMarker(containerDir),
                           CreatedAt = DateTimeOffset.UtcNow,
                           UpdatedAt = DateTimeOffset.UtcNow
                       };

            meta.SizeGb = effectiveSizeGb;
            meta.UpdatedAt = DateTimeOffset.UtcNow;

            if (_options.EnableXfsQuota)
            {
                meta.XfsProjectId ??= ComputeDeterministicProjectId(normalized);
                meta.QuotaApplied = await TryApplyXfsQuotaAsync(dataDir, meta.XfsProjectId.Value, effectiveSizeGb, cancellationToken);
            }

            await WriteMetadataAsync(containerDir, meta, cancellationToken);
            return BuildInfo(normalized, dataDir, meta);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<bool> DeleteVolumeAsync(string volumeId, CancellationToken cancellationToken)
    {
        var normalized = ValidateVolumeId(volumeId);
        var gate = GetLock(normalized);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var containerDir = GetVolumeContainerDir(normalized);
            if (!Directory.Exists(containerDir))
            {
                return false;
            }

            Directory.Delete(containerDir, recursive: true);
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<VolumeS3PushResult> PushToS3Async(
        string volumeId,
        VolumeS3PushRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var normalized = ValidateVolumeId(volumeId);
        if (request.NextGeneration <= 0)
        {
            throw new SandboxValidationException("nextGeneration must be a positive integer.");
        }

        var encryptionKey = ParseOptionalEncryptionKey(request.EncryptionKeyBase64);

        var gate = GetLock(normalized);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var containerDir = GetVolumeContainerDir(normalized);
            var dataDir = Path.Combine(containerDir, DataDirectoryName);
            if (!Directory.Exists(dataDir))
            {
                throw new SandboxNotFoundException($"Managed volume '{normalized}' not found.");
            }

            var currentGen = ReadGenerationMarker(containerDir);
            if (request.ExpectedGeneration.HasValue && currentGen != request.ExpectedGeneration.Value)
            {
                throw new SandboxConflictException(
                    $"Managed volume '{normalized}' generation mismatch: local={currentGen}, expected={request.ExpectedGeneration.Value}.",
                    "VolumeGenerationMismatch");
            }

            var (archiveBytes, fileCount) = await PackDirectoryToTarGzAsync(dataDir, cancellationToken);
            var plaintextSha256 = Convert.ToHexString(SHA256.HashData(archiveBytes)).ToLowerInvariant();

            var encrypted = encryptionKey != null;
            var payload = encrypted
                ? EncryptAesGcm(archiveBytes, encryptionKey!, BuildAad(normalized, request.NextGeneration))
                : archiveBytes;

            var prefix = NormalizePrefix(request.S3.Prefix);
            var ext = encrypted ? "tar.gz.enc" : "tar.gz";
            var snapshotKey = $"{prefix}{normalized}/generations/{request.NextGeneration:D10}.{ext}";
            var manifestKey = $"{prefix}{normalized}/manifest.json";

            await _s3Client.PutObjectAsync(request.S3, snapshotKey, payload, "application/octet-stream", cancellationToken);

            var syncedAt = DateTimeOffset.UtcNow;
            var manifest = new VolumeS3Manifest
            {
                VolumeId = normalized,
                Generation = request.NextGeneration,
                SnapshotKey = snapshotKey,
                Sha256 = plaintextSha256,
                FileCount = fileCount,
                ArchiveBytes = archiveBytes.LongLength,
                Encrypted = encrypted,
                UpdatedAt = syncedAt
            };
            var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
            await _s3Client.PutObjectAsync(request.S3, manifestKey, manifestBytes, "application/json", cancellationToken);

            await WriteGenerationMarkerAsync(containerDir, request.NextGeneration, cancellationToken);
            var meta = await ReadMetadataAsync(containerDir, cancellationToken)
                       ?? new VolumeMetadataRecord
                       {
                           VolumeId = normalized,
                           SizeGb = _options.DefaultSizeGb,
                           CreatedAt = syncedAt
                       };
            meta.Generation = request.NextGeneration;
            meta.UpdatedAt = syncedAt;
            await WriteMetadataAsync(containerDir, meta, cancellationToken);

            return new VolumeS3PushResult(
                normalized,
                request.NextGeneration,
                snapshotKey,
                plaintextSha256,
                fileCount,
                archiveBytes.LongLength,
                encrypted,
                syncedAt);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<VolumeS3PullResult> PullFromS3Async(
        string volumeId,
        VolumeS3PullRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var normalized = ValidateVolumeId(volumeId);
        if (request.ExpectedGeneration <= 0)
        {
            throw new SandboxValidationException("expectedGeneration must be a positive integer.");
        }

        var encryptionKey = ParseOptionalEncryptionKey(request.EncryptionKeyBase64);
        var effectiveSizeGb = ValidateSizeGb(request.SizeGb ?? _options.DefaultSizeGb);

        var gate = GetLock(normalized);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var containerDir = GetVolumeContainerDir(normalized);
            var dataDir = Path.Combine(containerDir, DataDirectoryName);
            Directory.CreateDirectory(containerDir);

            var prefix = NormalizePrefix(request.S3.Prefix);
            var snapshotKey = request.SnapshotKey?.Trim();
            var expectedSha256 = request.ExpectedSha256?.Trim().ToLowerInvariant();
            var targetGeneration = request.ExpectedGeneration;

            if (string.IsNullOrWhiteSpace(snapshotKey))
            {
                var manifestKey = $"{prefix}{normalized}/manifest.json";
                var manifestRaw = await _s3Client.GetObjectAsync(request.S3, manifestKey, cancellationToken);
                if (manifestRaw != null)
                {
                    var manifest = JsonSerializer.Deserialize<VolumeS3Manifest>(manifestRaw, JsonOptions);
                    if (manifest != null && manifest.Generation == targetGeneration && !string.IsNullOrWhiteSpace(manifest.SnapshotKey))
                    {
                        snapshotKey = manifest.SnapshotKey;
                        expectedSha256 ??= manifest.Sha256?.ToLowerInvariant();
                    }
                }

                snapshotKey ??= $"{prefix}{normalized}/generations/{targetGeneration:D10}.{(encryptionKey != null ? "tar.gz.enc" : "tar.gz")}";
            }

            var downloaded = await _s3Client.GetObjectAsync(request.S3, snapshotKey, cancellationToken)
                ?? throw new SandboxNotFoundException($"S3 snapshot '{snapshotKey}' for volume '{normalized}' was not found.");

            byte[] archiveBytes;
            if (HasEncryptedHeader(downloaded))
            {
                if (encryptionKey == null)
                {
                    throw new SandboxValidationException(
                        $"S3 snapshot '{snapshotKey}' is encrypted and requires encryptionKeyBase64.");
                }

                archiveBytes = DecryptAesGcm(downloaded, encryptionKey, BuildAad(normalized, targetGeneration));
            }
            else
            {
                archiveBytes = downloaded;
            }

            var actualSha256 = Convert.ToHexString(SHA256.HashData(archiveBytes)).ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(expectedSha256)
                && !string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new SandboxConflictException(
                    $"S3 snapshot '{snapshotKey}' checksum mismatch (expected {expectedSha256}, actual {actualSha256}).",
                    "SnapshotChecksumMismatch");
            }

            var tempDir = Path.Combine(containerDir, $"{DataDirectoryName}.tmp-{Guid.NewGuid():N}");
            var backupDir = Path.Combine(containerDir, $"{DataDirectoryName}.bak-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            int fileCount;
            long restoredBytes;
            try
            {
                (fileCount, restoredBytes) = await ExtractTarGzToDirectoryAsync(archiveBytes, tempDir, cancellationToken);

                var hadExisting = Directory.Exists(dataDir);
                if (hadExisting)
                {
                    Directory.Move(dataDir, backupDir);
                }

                try
                {
                    Directory.Move(tempDir, dataDir);
                    EnsureContainerWritableMode(dataDir);
                }
                catch
                {
                    if (hadExisting && Directory.Exists(backupDir) && !Directory.Exists(dataDir))
                    {
                        Directory.Move(backupDir, dataDir);
                    }

                    throw;
                }

                if (Directory.Exists(backupDir))
                {
                    try
                    {
                        Directory.Delete(backupDir, recursive: true);
                    }
                    catch (Exception cleanupEx)
                    {
                        _logger.LogWarning(cleanupEx, "Failed to clean up backup directory '{BackupDir}' after restoring volume '{VolumeId}'.", backupDir, normalized);
                    }
                }
            }
            catch
            {
                if (Directory.Exists(tempDir))
                {
                    try
                    {
                        Directory.Delete(tempDir, recursive: true);
                    }
                    catch
                    {
                    }
                }

                throw;
            }

            var restoredAt = DateTimeOffset.UtcNow;
            await WriteGenerationMarkerAsync(containerDir, targetGeneration, cancellationToken);

            var meta = await ReadMetadataAsync(containerDir, cancellationToken)
                       ?? new VolumeMetadataRecord
                       {
                           VolumeId = normalized,
                           CreatedAt = restoredAt
                       };
            meta.SizeGb = effectiveSizeGb;
            meta.Generation = targetGeneration;
            meta.UpdatedAt = restoredAt;
            if (_options.EnableXfsQuota)
            {
                meta.XfsProjectId ??= ComputeDeterministicProjectId(normalized);
                meta.QuotaApplied = await TryApplyXfsQuotaAsync(dataDir, meta.XfsProjectId.Value, effectiveSizeGb, cancellationToken);
            }

            await WriteMetadataAsync(containerDir, meta, cancellationToken);

            return new VolumeS3PullResult(
                normalized,
                targetGeneration,
                snapshotKey,
                actualSha256,
                fileCount,
                restoredBytes,
                restoredAt);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<ManagedVolumeInfo> EnsureVolumeLockedAsync(string normalized, int sizeGb, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_rootPath);
        var containerDir = GetVolumeContainerDir(normalized);
        var dataDir = Path.Combine(containerDir, DataDirectoryName);
        var existed = Directory.Exists(dataDir);
        Directory.CreateDirectory(dataDir);
        EnsureContainerWritableMode(dataDir);

        var now = DateTimeOffset.UtcNow;
        var meta = await ReadMetadataAsync(containerDir, cancellationToken);
        if (meta == null)
        {
            meta = new VolumeMetadataRecord
            {
                VolumeId = normalized,
                SizeGb = sizeGb,
                Generation = ReadGenerationMarker(containerDir),
                CreatedAt = now,
                UpdatedAt = now
            };
        }
        else if (sizeGb > meta.SizeGb)
        {
            meta.SizeGb = sizeGb;
            meta.UpdatedAt = now;
        }

        if (!File.Exists(Path.Combine(containerDir, GenerationFileName)))
        {
            await WriteGenerationMarkerAsync(containerDir, meta.Generation, cancellationToken);
        }

        if (_options.EnableXfsQuota && (!existed || !meta.QuotaApplied || sizeGb != meta.SizeGb))
        {
            meta.XfsProjectId ??= ComputeDeterministicProjectId(normalized);
            meta.QuotaApplied = await TryApplyXfsQuotaAsync(dataDir, meta.XfsProjectId.Value, meta.SizeGb, cancellationToken);
        }

        await WriteMetadataAsync(containerDir, meta, cancellationToken);
        return BuildInfo(normalized, dataDir, meta);
    }

    private async Task<bool> TryApplyXfsQuotaAsync(string dataDir, int projectId, int sizeGb, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux())
        {
            if (_options.RequireXfsQuota)
            {
                throw new SandboxConflictException(
                    "XFS project quotas require Linux hosts.",
                    "VolumeQuotaFailed");
            }

            _logger.LogDebug("Skipping XFS project quota for '{DataDir}' on non-Linux host.", dataDir);
            return false;
        }

        var commands = new[]
        {
            $"project -s -p {dataDir} {projectId}",
            $"limit -p bhard={sizeGb}g {projectId}"
        };

        foreach (var cmd in commands)
        {
            var (exitCode, stderr) = await RunProcessAsync("xfs_quota", ["-x", "-c", cmd, _rootPath], cancellationToken);
            if (exitCode != 0)
            {
                var msg = $"xfs_quota command '{cmd}' failed (exit {exitCode}): {stderr.Trim()}";
                if (_options.RequireXfsQuota)
                {
                    throw new SandboxConflictException(msg, "VolumeQuotaFailed");
                }

                _logger.LogWarning("{Message}. Continuing without XFS hard quota.", msg);
                return false;
            }
        }

        return true;
    }

    private static async Task<(int ExitCode, string StdErr)> RunProcessAsync(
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
                return (-1, $"Failed to start '{fileName}'.");
            }

            var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
            await proc.WaitForExitAsync(cancellationToken);
            var stderr = await stderrTask;
            return (proc.ExitCode, stderr);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (-1, ex.Message);
        }
    }

    private static async Task<(byte[] ArchiveBytes, int FileCount)> PackDirectoryToTarGzAsync(
        string sourceDir,
        CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var fileCount = 0;

        await using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        await using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            var rootFull = EnsureTrailingSeparator(Path.GetFullPath(sourceDir));
            var stack = new Stack<string>();
            stack.Push(sourceDir);

            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dir = stack.Pop();

                foreach (var entryPath in Directory.EnumerateFileSystemEntries(dir).OrderBy(static p => p, StringComparer.Ordinal))
                {
                    var fullEntry = Path.GetFullPath(entryPath);
                    var relative = Path.GetRelativePath(rootFull, fullEntry).Replace('\\', '/');
                    if (string.IsNullOrWhiteSpace(relative) || relative == ".")
                    {
                        continue;
                    }

                    var attr = File.GetAttributes(fullEntry);
                    if ((attr & FileAttributes.ReparsePoint) != 0)
                    {
                        var info = (FileSystemInfo)(Directory.Exists(fullEntry) ? new DirectoryInfo(fullEntry) : new FileInfo(fullEntry));
                        if (!string.IsNullOrWhiteSpace(info.LinkTarget))
                        {
                            var symlink = new PaxTarEntry(TarEntryType.SymbolicLink, relative)
                            {
                                LinkName = info.LinkTarget
                            };
                            await tar.WriteEntryAsync(symlink, cancellationToken);
                            fileCount++;
                        }

                        continue;
                    }

                    if ((attr & FileAttributes.Directory) != 0)
                    {
                        var dirEntry = new PaxTarEntry(TarEntryType.Directory, relative.EndsWith('/') ? relative : relative + "/");
                        await tar.WriteEntryAsync(dirEntry, cancellationToken);
                        stack.Push(fullEntry);
                        continue;
                    }

                    await tar.WriteEntryAsync(fullEntry, relative, cancellationToken);
                    fileCount++;
                }
            }
        }

        return (output.ToArray(), fileCount);
    }

    private static async Task<(int FileCount, long RestoredBytes)> ExtractTarGzToDirectoryAsync(
        byte[] archiveBytes,
        string destinationDir,
        CancellationToken cancellationToken)
    {
        var destFull = EnsureTrailingSeparator(Path.GetFullPath(destinationDir));
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var fileCount = 0;
        long restoredBytes = 0;

        using var input = new MemoryStream(archiveBytes, writable: false);
        await using var gzip = new GZipStream(input, CompressionMode.Decompress);
        await using var tar = new TarReader(gzip);

        while (await tar.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry)
        {
            var entryName = entry.Name.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrWhiteSpace(entryName) || entryName == ".")
            {
                continue;
            }

            var targetPath = Path.GetFullPath(Path.Combine(destFull, entryName));
            if (!targetPath.StartsWith(destFull, pathComparison))
            {
                throw new SandboxValidationException($"Tar archive entry '{entry.Name}' escapes destination directory.");
            }

            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(targetPath);
                    break;
                case TarEntryType.SymbolicLink:
                    if (!string.IsNullOrWhiteSpace(entry.LinkName))
                    {
                        var parent = Path.GetDirectoryName(targetPath);
                        if (!string.IsNullOrWhiteSpace(parent))
                        {
                            Directory.CreateDirectory(parent);
                        }

                        File.CreateSymbolicLink(targetPath, entry.LinkName);
                        fileCount++;
                    }
                    break;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile:
                    {
                        var parent = Path.GetDirectoryName(targetPath);
                        if (!string.IsNullOrWhiteSpace(parent))
                        {
                            Directory.CreateDirectory(parent);
                        }

                        await entry.ExtractToFileAsync(targetPath, overwrite: true, cancellationToken);
                        fileCount++;
                        restoredBytes += entry.Length;
                        break;
                    }
            }
        }

        return (fileCount, restoredBytes);
    }

    internal static byte[] EncryptAesGcm(byte[] plaintext, byte[] key, byte[] aad)
    {
        var nonce = RandomNumberGenerator.GetBytes(AesGcmNonceSize);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[AesGcmTagSize];

        using var aes = new AesGcm(key, AesGcmTagSize);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);

        var output = new byte[EncryptedMagic.Length + AesGcmNonceSize + AesGcmTagSize + ciphertext.Length];
        Buffer.BlockCopy(EncryptedMagic, 0, output, 0, EncryptedMagic.Length);
        Buffer.BlockCopy(nonce, 0, output, EncryptedMagic.Length, AesGcmNonceSize);
        Buffer.BlockCopy(tag, 0, output, EncryptedMagic.Length + AesGcmNonceSize, AesGcmTagSize);
        Buffer.BlockCopy(ciphertext, 0, output, EncryptedMagic.Length + AesGcmNonceSize + AesGcmTagSize, ciphertext.Length);
        return output;
    }

    internal static byte[] DecryptAesGcm(byte[] payload, byte[] key, byte[] aad)
    {
        var headerLen = EncryptedMagic.Length + AesGcmNonceSize + AesGcmTagSize;
        if (payload.Length < headerLen || !HasEncryptedHeader(payload))
        {
            throw new SandboxConflictException("Encrypted volume snapshot header is invalid.", "SnapshotCorrupted");
        }

        var nonce = payload.AsSpan(EncryptedMagic.Length, AesGcmNonceSize);
        var tag = payload.AsSpan(EncryptedMagic.Length + AesGcmNonceSize, AesGcmTagSize);
        var ciphertext = payload.AsSpan(headerLen);
        var plaintext = new byte[ciphertext.Length];

        try
        {
            using var aes = new AesGcm(key, AesGcmTagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
            return plaintext;
        }
        catch (CryptographicException ex)
        {
            throw new SandboxConflictException($"Failed to decrypt volume snapshot: {ex.Message}", "SnapshotDecryptionFailed");
        }
    }

    private static bool HasEncryptedHeader(byte[] payload)
        => payload.Length >= EncryptedMagic.Length
           && payload[0] == EncryptedMagic[0]
           && payload[1] == EncryptedMagic[1]
           && payload[2] == EncryptedMagic[2]
           && payload[3] == EncryptedMagic[3];

    private static byte[] BuildAad(string volumeId, long generation)
        => Encoding.UTF8.GetBytes($"{volumeId}:{generation}");

    private static byte[]? ParseOptionalEncryptionKey(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64))
        {
            return null;
        }

        byte[] key;
        try
        {
            key = Convert.FromBase64String(base64.Trim());
        }
        catch (FormatException)
        {
            throw new SandboxValidationException("encryptionKeyBase64 must be valid Base64.");
        }

        if (key.Length != 32)
        {
            throw new SandboxValidationException("encryptionKeyBase64 must decode to exactly 32 bytes (AES-256).");
        }

        return key;
    }

    private ManagedVolumeInfo BuildInfo(string volumeId, string dataDir, VolumeMetadataRecord meta)
    {
        return new ManagedVolumeInfo(
            VolumeId: volumeId,
            HostPath: dataDir,
            SizeGb: meta.SizeGb,
            UsedBytes: ComputeDirectoryBytes(dataDir),
            Generation: meta.Generation,
            XfsProjectId: meta.XfsProjectId,
            QuotaApplied: meta.QuotaApplied,
            CreatedAt: meta.CreatedAt,
            UpdatedAt: meta.UpdatedAt);
    }

    private static long ComputeDirectoryBytes(string dir)
    {
        if (!Directory.Exists(dir))
        {
            return 0;
        }

        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var fi = new FileInfo(file);
                    if ((fi.Attributes & FileAttributes.ReparsePoint) == 0)
                    {
                        total += fi.Length;
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return total;
    }

    private string GetVolumeContainerDir(string normalizedVolumeId)
        => Path.Combine(_rootPath, normalizedVolumeId);

    private SemaphoreSlim GetLock(string normalizedVolumeId)
        => _volumeLocks.GetOrAdd(normalizedVolumeId, static _ => new SemaphoreSlim(1, 1));

    private int ComputeDeterministicProjectId(string volumeId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(volumeId));
        var offset = (int)(BitConverter.ToUInt32(hash, 0) % 1_000_000u);
        return Math.Max(1, _options.XfsProjectIdStart) + offset;
    }

    private int ValidateSizeGb(int sizeGb)
    {
        var max = Math.Max(1, _options.MaxSizeGb);
        if (sizeGb < 1 || sizeGb > max)
        {
            throw new SandboxValidationException($"Volume sizeGb must be between 1 and {max}.");
        }

        return sizeGb;
    }

    private static string ValidateVolumeId(string volumeId)
    {
        if (string.IsNullOrWhiteSpace(volumeId))
        {
            throw new SandboxValidationException("volumeId is required.");
        }

        var trimmed = volumeId.Trim();
        if (!VolumeIdRegex().IsMatch(trimmed) || trimmed.Contains("..", StringComparison.Ordinal))
        {
            throw new SandboxValidationException(
                $"Invalid volumeId '{volumeId}'. Must match ^[a-zA-Z0-9][a-zA-Z0-9._-]{{0,127}}$ and must not contain '..'.");
        }

        return trimmed;
    }

    private static string NormalizePrefix(string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return "volumes/";
        }

        return prefix.Trim().Trim('/') + "/";
    }

    private static long ReadGenerationMarker(string containerDir)
    {
        var path = Path.Combine(containerDir, GenerationFileName);
        if (!File.Exists(path))
        {
            return 0;
        }

        var text = File.ReadAllText(path).Trim();
        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var gen) ? gen : 0;
    }

    private static async Task WriteGenerationMarkerAsync(string containerDir, long generation, CancellationToken cancellationToken)
    {
        var path = Path.Combine(containerDir, GenerationFileName);
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, generation.ToString(CultureInfo.InvariantCulture), cancellationToken);
        File.Move(temp, path, overwrite: true);
    }

    private static async Task<VolumeMetadataRecord?> ReadMetadataAsync(string containerDir, CancellationToken cancellationToken)
    {
        var path = Path.Combine(containerDir, MetadataFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<VolumeMetadataRecord>(stream, JsonOptions, cancellationToken);
        }
        catch
        {
            return null;
        }
    }

    private static async Task WriteMetadataAsync(string containerDir, VolumeMetadataRecord record, CancellationToken cancellationToken)
    {
        var path = Path.Combine(containerDir, MetadataFileName);
        var temp = path + ".tmp";
        await using (var stream = File.Create(temp))
        {
            await JsonSerializer.SerializeAsync(stream, record, JsonOptions, cancellationToken);
        }

        File.Move(temp, path, overwrite: true);
    }

    private static string EnsureTrailingSeparator(string path)
        => path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;

    private static void EnsureContainerWritableMode(string dataDir)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(
                dataDir,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_ownsS3Client)
        {
            _s3Client.Dispose();
        }
    }

    private sealed class VolumeMetadataRecord
    {
        public string VolumeId { get; set; } = string.Empty;
        public int SizeGb { get; set; }
        public long Generation { get; set; }
        public int? XfsProjectId { get; set; }
        public bool QuotaApplied { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    private sealed class VolumeS3Manifest
    {
        public string VolumeId { get; set; } = string.Empty;
        public long Generation { get; set; }
        public string SnapshotKey { get; set; } = string.Empty;
        public string? Sha256 { get; set; }
        public int FileCount { get; set; }
        public long ArchiveBytes { get; set; }
        public bool Encrypted { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }
}
