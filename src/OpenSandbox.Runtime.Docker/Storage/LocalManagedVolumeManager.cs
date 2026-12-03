using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenSandbox.Abstractions;
using OpenSandbox.Abstractions.Services;
using OpenSandbox.Runtime.Docker.Options;
using ZstdSharp;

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
    private static readonly byte[] EncryptedChunkedMagic = "OSB2"u8.ToArray();
    private static readonly byte[] ZstdMagic = [0x28, 0xB5, 0x2F, 0xFD];
    private const int AesGcmNonceSize = 12;
    private const int AesGcmTagSize = 16;
    private const int ChunkedBaseNonceSize = 8;
    private const int DefaultEncryptionChunkSize = 4 * 1024 * 1024;
    private const int MaxEncryptionChunkSize = 64 * 1024 * 1024;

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

            var encrypted = encryptionKey != null;
            var useZstd = !string.Equals(_options.SnapshotCompression, "gzip", StringComparison.OrdinalIgnoreCase);
            var prefix = NormalizePrefix(request.S3.Prefix);
            var ext = (useZstd, encrypted) switch
            {
                (true, true) => "tar.zst.enc",
                (true, false) => "tar.zst",
                (false, true) => "tar.gz.enc",
                (false, false) => "tar.gz"
            };
            var snapshotKey = $"{prefix}{normalized}/generations/{request.NextGeneration:D10}.{ext}";
            var manifestKey = $"{prefix}{normalized}/manifest.json";

            long archiveLength = 0;
            int fileCount = 0;
            string plaintextSha256 = string.Empty;

            // Single-pass zero-temp-file streaming pipeline:
            // TarWriter -> ParallelZstd (or GZip) -> HashingWriteStream -> AesGcmV2EncryptStream -> S3 (parallel multipart)
            await _s3Client.PutObjectFromStreamAsync(
                request.S3,
                snapshotKey,
                "application/octet-stream",
                async (s3Sink, ct) =>
                {
                    AesGcmV2EncryptStream? encryptStream = null;
                    try
                    {
                        Stream archiveSink = s3Sink;
                        if (encrypted)
                        {
                            encryptStream = new AesGcmV2EncryptStream(
                                s3Sink,
                                encryptionKey!,
                                BuildAad(normalized, request.NextGeneration),
                                DefaultEncryptionChunkSize,
                                leaveOpen: true);
                            archiveSink = encryptStream;
                        }

                        await using (var hashingStream = new HashingWriteStream(archiveSink, leaveOpen: true))
                        {
                            if (useZstd)
                            {
                                await using var zstdStream = new ParallelZstdWriteStream(
                                    hashingStream,
                                    compressionLevel: _options.SnapshotCompressionLevel,
                                    maxParallelism: _options.SnapshotCompressionParallelism,
                                    leaveOpen: true,
                                    cancellationToken: ct);
                                fileCount = await PackDirectoryToTarStreamAsync(dataDir, zstdStream, ct);
                                await zstdStream.CompleteAsync(ct);
                            }
                            else
                            {
                                await using (var gzipStream = new GZipStream(hashingStream, CompressionLevel.Fastest, leaveOpen: true))
                                {
                                    fileCount = await PackDirectoryToTarStreamAsync(dataDir, gzipStream, ct);
                                }
                            }

                            archiveLength = hashingStream.BytesWritten;
                            plaintextSha256 = hashingStream.CompleteHashHex();
                        }

                        if (encryptStream != null)
                        {
                            await encryptStream.CompleteAsync(ct);
                        }
                    }
                    finally
                    {
                        if (encryptStream != null)
                        {
                            await encryptStream.DisposeAsync();
                        }
                    }
                },
                cancellationToken,
                maxConcurrentParts: _options.S3MaxUploadConcurrency);

            var syncedAt = DateTimeOffset.UtcNow;
            var manifest = new VolumeS3Manifest
            {
                VolumeId = normalized,
                Generation = request.NextGeneration,
                SnapshotKey = snapshotKey,
                Sha256 = plaintextSha256,
                FileCount = fileCount,
                ArchiveBytes = archiveLength,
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
                archiveLength,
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

            S3SigV4Client.S3ObjectDownload? s3Object = null;
            if (!string.IsNullOrWhiteSpace(snapshotKey))
            {
                s3Object = await _s3Client.OpenObjectStreamAsync(request.S3, snapshotKey, cancellationToken);
            }
            else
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
                        s3Object = await _s3Client.OpenObjectStreamAsync(request.S3, snapshotKey, cancellationToken);
                    }
                }

                if (s3Object == null && string.IsNullOrWhiteSpace(snapshotKey))
                {
                    var suffix = encryptionKey != null ? ".enc" : string.Empty;
                    var candidates = new[]
                    {
                        $"{prefix}{normalized}/generations/{targetGeneration:D10}.tar.zst{suffix}",
                        $"{prefix}{normalized}/generations/{targetGeneration:D10}.tar.gz{suffix}"
                    };
                    foreach (var candidate in candidates)
                    {
                        s3Object = await _s3Client.OpenObjectStreamAsync(request.S3, candidate, cancellationToken);
                        if (s3Object != null)
                        {
                            snapshotKey = candidate;
                            break;
                        }
                    }

                    snapshotKey ??= candidates[0];
                }
            }

            if (s3Object == null)
            {
                throw new SandboxNotFoundException($"S3 snapshot '{snapshotKey}' for volume '{normalized}' was not found.");
            }

            string actualSha256;
            int fileCount;
            long restoredBytes;

            // Single-pass zero-temp-file streaming restore:
            // S3 HTTP Stream -> AesGcmV2DecryptStream (or OSB1/plain) -> HashingReadStream -> Zstd/GZip -> TarReader -> tempDir
            // Atomic swap to dataDir only happens AFTER decryption, EOF truncation check, and SHA-256 verification all pass.
            await using (s3Object)
            {
                var headerBuf = new byte[4];
                var headerRead = await AesGcmV2DecryptStream.ReadAtMostAsync(s3Object.ContentStream, headerBuf, cancellationToken);
                var header = headerRead == 4 ? headerBuf : headerBuf[..headerRead];

                await using var prefixedS3 = new PrefixedReadStream(header, s3Object.ContentStream, leaveOpen: true);

                Stream plaintextStream;
                var ownsPlaintextStream = false;
                if (HasChunkedEncryptedHeader(header))
                {
                    if (encryptionKey == null)
                    {
                        throw new SandboxValidationException(
                            $"S3 snapshot '{snapshotKey}' is encrypted and requires encryptionKeyBase64.");
                    }

                    plaintextStream = new AesGcmV2DecryptStream(
                        prefixedS3,
                        encryptionKey,
                        BuildAad(normalized, targetGeneration),
                        leaveOpen: true);
                    ownsPlaintextStream = true;
                }
                else if (HasEncryptedHeader(header))
                {
                    if (encryptionKey == null)
                    {
                        throw new SandboxValidationException(
                            $"S3 snapshot '{snapshotKey}' is encrypted and requires encryptionKeyBase64.");
                    }

                    using var ms = new MemoryStream();
                    await prefixedS3.CopyToAsync(ms, 256 * 1024, cancellationToken);
                    var decrypted = DecryptAesGcm(ms.ToArray(), encryptionKey, BuildAad(normalized, targetGeneration));
                    plaintextStream = new MemoryStream(decrypted, writable: false);
                    ownsPlaintextStream = true;
                }
                else
                {
                    plaintextStream = prefixedS3;
                }

                var tempDir = Path.Combine(containerDir, $"{DataDirectoryName}.tmp-{Guid.NewGuid():N}");
                var backupDir = Path.Combine(containerDir, $"{DataDirectoryName}.bak-{Guid.NewGuid():N}");
                Directory.CreateDirectory(tempDir);

                try
                {
                    try
                    {
                        await using var hashingStream = new HashingReadStream(plaintextStream, leaveOpen: true);

                        var archiveMagicBuf = new byte[4];
                        var archiveMagicRead = await AesGcmV2DecryptStream.ReadAtMostAsync(hashingStream, archiveMagicBuf, cancellationToken);
                        var archiveMagic = archiveMagicRead == 4 ? archiveMagicBuf : archiveMagicBuf[..archiveMagicRead];

                        await using var prefixedArchive = new PrefixedReadStream(archiveMagic, hashingStream, leaveOpen: true);
                        await using Stream decompressStream = HasZstdHeader(archiveMagic)
                            ? new DecompressionStream(prefixedArchive, leaveOpen: true)
                            : new GZipStream(prefixedArchive, CompressionMode.Decompress, leaveOpen: true);

                        (fileCount, restoredBytes) = await ExtractTarStreamToDirectoryAsync(decompressStream, tempDir, cancellationToken);

                        // Drain remaining trailer bytes so AesGcmV2DecryptStream verifies isFinal and HashingReadStream hashes 100% of the archive.
                        await DrainStreamToEndAsync(decompressStream, cancellationToken);
                        await hashingStream.DrainToEndAsync(cancellationToken);

                        actualSha256 = hashingStream.CompleteHashHex();
                    }
                    finally
                    {
                        if (ownsPlaintextStream)
                        {
                            await plaintextStream.DisposeAsync();
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(expectedSha256)
                        && !string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new SandboxConflictException(
                            $"S3 snapshot '{snapshotKey}' checksum mismatch (expected {expectedSha256}, actual {actualSha256}).",
                            "SnapshotChecksumMismatch");
                    }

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
                snapshotKey!,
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

    private static async Task<int> PackDirectoryToTarStreamAsync(
        string sourceDir,
        Stream destination,
        CancellationToken cancellationToken)
    {
        var fileCount = 0;

        await using var tar = new TarWriter(destination, TarEntryFormat.Pax, leaveOpen: true);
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
                    await tar.WriteEntryAsync(fullEntry, relative.EndsWith('/') ? relative : relative + "/", cancellationToken);
                    stack.Push(fullEntry);
                    continue;
                }

                await tar.WriteEntryAsync(fullEntry, relative, cancellationToken);
                fileCount++;
            }
        }

        return fileCount;
    }

    private static async Task<(int FileCount, long RestoredBytes)> ExtractTarStreamToDirectoryAsync(
        Stream tarStream,
        string destinationDir,
        CancellationToken cancellationToken)
    {
        var destFull = EnsureTrailingSeparator(Path.GetFullPath(destinationDir));
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var fileCount = 0;
        long restoredBytes = 0;

        await using var tar = new TarReader(tarStream, leaveOpen: true);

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
                    TryRestoreUnixOwnership(targetPath, entry.Uid, entry.Gid);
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
                        TryRestoreUnixOwnership(targetPath, entry.Uid, entry.Gid);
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
                        TryRestoreUnixOwnership(targetPath, entry.Uid, entry.Gid);
                        fileCount++;
                        restoredBytes += entry.Length;
                        break;
                    }
            }
        }

        return (fileCount, restoredBytes);
    }

    private static async Task DrainStreamToEndAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (await stream.ReadAsync(buffer.AsMemory(), cancellationToken) > 0)
            {
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static async Task EncryptFileAesGcmV2Async(
        string inputPath,
        string outputPath,
        byte[] key,
        byte[] aad,
        int chunkSize,
        CancellationToken cancellationToken)
    {
        var baseNonce = RandomNumberGenerator.GetBytes(ChunkedBaseNonceSize);
        var header = new byte[EncryptedChunkedMagic.Length + ChunkedBaseNonceSize + 4];
        Buffer.BlockCopy(EncryptedChunkedMagic, 0, header, 0, EncryptedChunkedMagic.Length);
        Buffer.BlockCopy(baseNonce, 0, header, EncryptedChunkedMagic.Length, ChunkedBaseNonceSize);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(EncryptedChunkedMagic.Length + ChunkedBaseNonceSize, 4), chunkSize);

        var plainBuf = new byte[chunkSize];
        var cipherBuf = new byte[chunkSize];
        var lenPrefix = new byte[4];
        var tag = new byte[AesGcmTagSize];
        var nonce = new byte[AesGcmNonceSize];
        Buffer.BlockCopy(baseNonce, 0, nonce, 0, ChunkedBaseNonceSize);
        var chunkAad = new byte[aad.Length + 5];
        Buffer.BlockCopy(aad, 0, chunkAad, 0, aad.Length);

        using var aes = new AesGcm(key, AesGcmTagSize);
        await using var input = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, useAsync: true);
        await using var output = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024, useAsync: true);
        await output.WriteAsync(header, cancellationToken);

        var remaining = input.Length;
        uint chunkIndex = 0;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            var toRead = (int)Math.Min(chunkSize, remaining);
            if (toRead > 0)
            {
                await input.ReadExactlyAsync(plainBuf.AsMemory(0, toRead), cancellationToken);
                remaining -= toRead;
            }

            var isFinal = remaining == 0;
            BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(ChunkedBaseNonceSize, 4), chunkIndex);
            BinaryPrimitives.WriteUInt32BigEndian(chunkAad.AsSpan(aad.Length, 4), chunkIndex);
            chunkAad[aad.Length + 4] = isFinal ? (byte)1 : (byte)0;

            aes.Encrypt(nonce, plainBuf.AsSpan(0, toRead), cipherBuf.AsSpan(0, toRead), tag, chunkAad);

            BinaryPrimitives.WriteInt32BigEndian(lenPrefix, toRead);
            await output.WriteAsync(lenPrefix, cancellationToken);
            await output.WriteAsync(tag, cancellationToken);
            if (toRead > 0)
            {
                await output.WriteAsync(cipherBuf.AsMemory(0, toRead), cancellationToken);
            }

            chunkIndex++;
        }
        while (remaining > 0);
    }

    internal static async Task DecryptFileAesGcmV2Async(
        string inputPath,
        string outputPath,
        byte[] key,
        byte[] aad,
        CancellationToken cancellationToken)
    {
        await using var input = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, useAsync: true);
        var headerLen = EncryptedChunkedMagic.Length + ChunkedBaseNonceSize + 4;
        if (input.Length < headerLen)
        {
            throw new SandboxConflictException("Encrypted volume snapshot header is invalid.", "SnapshotCorrupted");
        }

        var header = new byte[headerLen];
        await input.ReadExactlyAsync(header, cancellationToken);
        if (!HasChunkedEncryptedHeader(header))
        {
            throw new SandboxConflictException("Encrypted volume snapshot header is invalid.", "SnapshotCorrupted");
        }

        var chunkSize = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(EncryptedChunkedMagic.Length + ChunkedBaseNonceSize, 4));
        if (chunkSize <= 0 || chunkSize > MaxEncryptionChunkSize)
        {
            throw new SandboxConflictException($"Encrypted volume snapshot chunk size {chunkSize} is invalid.", "SnapshotCorrupted");
        }

        var nonce = new byte[AesGcmNonceSize];
        Buffer.BlockCopy(header, EncryptedChunkedMagic.Length, nonce, 0, ChunkedBaseNonceSize);
        var chunkAad = new byte[aad.Length + 5];
        Buffer.BlockCopy(aad, 0, chunkAad, 0, aad.Length);

        var cipherBuf = new byte[chunkSize];
        var plainBuf = new byte[chunkSize];
        var lenPrefix = new byte[4];
        var tag = new byte[AesGcmTagSize];

        using var aes = new AesGcm(key, AesGcmTagSize);
        await using var output = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024, useAsync: true);

        uint chunkIndex = 0;
        var decryptedChunks = 0;
        while (input.Position < input.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (input.Length - input.Position < 4 + AesGcmTagSize)
            {
                throw new SandboxConflictException("Encrypted volume snapshot chunk header is truncated.", "SnapshotCorrupted");
            }

            await input.ReadExactlyAsync(lenPrefix, cancellationToken);
            var plainLen = BinaryPrimitives.ReadInt32BigEndian(lenPrefix);
            if (plainLen < 0 || plainLen > chunkSize || input.Length - input.Position < AesGcmTagSize + plainLen)
            {
                throw new SandboxConflictException("Encrypted volume snapshot chunk length is invalid.", "SnapshotCorrupted");
            }

            await input.ReadExactlyAsync(tag, cancellationToken);
            if (plainLen > 0)
            {
                await input.ReadExactlyAsync(cipherBuf.AsMemory(0, plainLen), cancellationToken);
            }

            var isFinal = input.Position == input.Length;
            BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(ChunkedBaseNonceSize, 4), chunkIndex);
            BinaryPrimitives.WriteUInt32BigEndian(chunkAad.AsSpan(aad.Length, 4), chunkIndex);
            chunkAad[aad.Length + 4] = isFinal ? (byte)1 : (byte)0;

            try
            {
                aes.Decrypt(nonce, cipherBuf.AsSpan(0, plainLen), tag, plainBuf.AsSpan(0, plainLen), chunkAad);
            }
            catch (CryptographicException ex)
            {
                throw new SandboxConflictException($"Failed to decrypt volume snapshot: {ex.Message}", "SnapshotDecryptionFailed");
            }

            if (plainLen > 0)
            {
                await output.WriteAsync(plainBuf.AsMemory(0, plainLen), cancellationToken);
            }

            chunkIndex++;
            decryptedChunks++;
        }

        if (decryptedChunks == 0)
        {
            throw new SandboxConflictException("Encrypted volume snapshot contains no data chunks.", "SnapshotCorrupted");
        }
    }

    private static void TryRestoreUnixOwnership(string path, int uid, int gid)
    {
        if (!OperatingSystem.IsLinux() || (uid == 0 && gid == 0))
        {
            return;
        }

        try
        {
            _ = LinuxLchown(path, (uint)uid, (uint)gid);
        }
        catch
        {
        }
    }

    [DllImport("libc", EntryPoint = "lchown", SetLastError = true)]
    private static extern int LinuxLchown([MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, uint owner, uint group);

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

    private static bool HasChunkedEncryptedHeader(byte[] payload)
        => payload.Length >= EncryptedChunkedMagic.Length
           && payload[0] == EncryptedChunkedMagic[0]
           && payload[1] == EncryptedChunkedMagic[1]
           && payload[2] == EncryptedChunkedMagic[2]
           && payload[3] == EncryptedChunkedMagic[3];

    private static bool HasZstdHeader(byte[] payload)
        => payload.Length >= ZstdMagic.Length
           && payload[0] == ZstdMagic[0]
           && payload[1] == ZstdMagic[1]
           && payload[2] == ZstdMagic[2]
           && payload[3] == ZstdMagic[3];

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
