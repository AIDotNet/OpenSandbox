using OpenSandbox.Abstractions;
using OpenSandbox.Abstractions.Services;

namespace OpenSandbox.Runtime.Docker.Storage;

public sealed partial class LocalManagedVolumeManager
{
    private const long DefaultMaxSingleFileBytes = 256L * 1024 * 1024;

    public async Task<VolumeFileListResult> ListFilesAsync(string volumeId, string? path, CancellationToken cancellationToken)
    {
        var normalizedVolume = ValidateVolumeId(volumeId);
        var relPath = NormalizeRelativePath(path, allowRoot: true);

        var gate = GetLock(normalizedVolume);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var dataDir = RequireExistingDataDir(normalizedVolume);
            var targetDir = ResolveSafeEntryPath(dataDir, relPath, allowSymlinkFinal: false);
            if (!Directory.Exists(targetDir))
            {
                throw new SandboxNotFoundException($"Directory '/{relPath}' not found in volume '{normalizedVolume}'.");
            }

            var entries = new List<VolumeFileEntry>();
            var dataDirFull = EnsureTrailingSeparator(Path.GetFullPath(dataDir));

            foreach (var entryPath in Directory.EnumerateFileSystemEntries(targetDir))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var name = Path.GetFileName(entryPath);
                    if (string.IsNullOrEmpty(name))
                    {
                        continue;
                    }

                    var attr = File.GetAttributes(entryPath);
                    var isSymlink = (attr & FileAttributes.ReparsePoint) != 0;
                    var isDir = (attr & FileAttributes.Directory) != 0;
                    long size = 0;
                    DateTimeOffset modified;

                    if (isDir)
                    {
                        var di = new DirectoryInfo(entryPath);
                        modified = new DateTimeOffset(di.LastWriteTimeUtc, TimeSpan.Zero);
                    }
                    else
                    {
                        var fi = new FileInfo(entryPath);
                        size = isSymlink ? 0 : fi.Length;
                        modified = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero);
                    }

                    var rel = Path.GetRelativePath(dataDirFull, Path.GetFullPath(entryPath)).Replace('\\', '/');
                    entries.Add(new VolumeFileEntry(
                        Name: name,
                        Path: "/" + rel.TrimStart('/'),
                        IsDirectory: isDir,
                        SizeBytes: size,
                        ModifiedAt: modified,
                        IsSymlink: isSymlink));
                }
                catch
                {
                    // Skip transient or unreadable entries (e.g., deleted concurrently by running container).
                }
            }

            entries.Sort(static (a, b) =>
            {
                var dirCmp = b.IsDirectory.CompareTo(a.IsDirectory);
                return dirCmp != 0 ? dirCmp : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            });

            var usedBytes = ComputeDirectoryBytes(dataDir);
            var displayPath = string.IsNullOrEmpty(relPath) ? "/" : "/" + relPath;
            return new VolumeFileListResult(displayPath, entries, usedBytes);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<VolumeFileDownloadResult> OpenReadFileAsync(string volumeId, string path, CancellationToken cancellationToken)
    {
        var normalizedVolume = ValidateVolumeId(volumeId);
        var relPath = NormalizeRelativePath(path, allowRoot: false);

        string resolvedFile;
        long sizeBytes;
        DateTimeOffset modifiedAt;

        var gate = GetLock(normalizedVolume);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var dataDir = RequireExistingDataDir(normalizedVolume);
            resolvedFile = ResolveSafeEntryPath(dataDir, relPath, allowSymlinkFinal: false);
            if (!File.Exists(resolvedFile))
            {
                throw new SandboxNotFoundException($"File '/{relPath}' not found in volume '{normalizedVolume}'.");
            }

            var attr = File.GetAttributes(resolvedFile);
            if ((attr & FileAttributes.Directory) != 0)
            {
                throw new SandboxValidationException($"Path '/{relPath}' is a directory, not a file.");
            }

            var fi = new FileInfo(resolvedFile);
            sizeBytes = fi.Length;
            modifiedAt = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero);

            // Open the stream before releasing the lock so we don't race against immediate rename/delete,
            // while allowing concurrent operations during long downloads.
            var stream = new FileStream(
                resolvedFile,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 64 * 1024,
                useAsync: true);

            return new VolumeFileDownloadResult(
                Path: "/" + relPath,
                FileName: Path.GetFileName(resolvedFile),
                SizeBytes: sizeBytes,
                ModifiedAt: modifiedAt,
                Content: stream);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<VolumeFileWriteResult> WriteFileAsync(
        string volumeId,
        string path,
        Stream content,
        long? maxVolumeBytes,
        long maxFileBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var normalizedVolume = ValidateVolumeId(volumeId);
        var relPath = NormalizeRelativePath(path, allowRoot: false);
        var effectiveMaxFileBytes = maxFileBytes > 0 ? maxFileBytes : DefaultMaxSingleFileBytes;

        var gate = GetLock(normalizedVolume);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var dataDir = RequireExistingDataDir(normalizedVolume);
            var targetFile = ResolveSafeEntryPath(dataDir, relPath, allowSymlinkFinal: false);
            if (Directory.Exists(targetFile))
            {
                throw new SandboxConflictException($"Path '/{relPath}' is an existing directory.", "PathIsDirectory");
            }

            var parentDir = Path.GetDirectoryName(targetFile)
                ?? throw new SandboxValidationException("Invalid target path.");
            EnsureDirectoriesWithinDataDir(dataDir, parentDir);

            long existingSize = 0;
            if (File.Exists(targetFile))
            {
                existingSize = new FileInfo(targetFile).Length;
            }

            var currentUsed = ComputeDirectoryBytes(dataDir);
            var effectiveMaxVolume = maxVolumeBytes;
            if (!effectiveMaxVolume.HasValue)
            {
                var meta = await ReadMetadataAsync(GetVolumeContainerDir(normalizedVolume), cancellationToken);
                if (meta is { SizeGb: > 0 })
                {
                    effectiveMaxVolume = meta.SizeGb * 1024L * 1024L * 1024L;
                }
            }

            var tempFile = Path.Combine(parentDir, $".osb-upload-{Guid.NewGuid():N}.tmp");
            long written = 0;
            try
            {
                await using (var dest = new FileStream(
                    tempFile,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 64 * 1024,
                    useAsync: true))
                {
                    var buffer = new byte[64 * 1024];
                    while (true)
                    {
                        var read = await content.ReadAsync(buffer, cancellationToken);
                        if (read <= 0)
                        {
                            break;
                        }

                        written += read;
                        if (written > effectiveMaxFileBytes)
                        {
                            throw new SandboxValidationException($"File exceeds maximum upload size of {effectiveMaxFileBytes / (1024 * 1024)} MiB.");
                        }

                        if (effectiveMaxVolume.HasValue && (currentUsed - existingSize + written) > effectiveMaxVolume.Value)
                        {
                            throw new SandboxConflictException(
                                $"Upload would exceed volume quota ({effectiveMaxVolume.Value} bytes).",
                                "VolumeQuotaExceeded");
                        }

                        await dest.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    }

                    await dest.FlushAsync(cancellationToken);
                }

                EnsureContainerWritableFileMode(tempFile);
                File.Move(tempFile, targetFile, overwrite: true);
                EnsureContainerWritableFileMode(targetFile);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempFile))
                    {
                        File.Delete(tempFile);
                    }
                }
                catch
                {
                }

                throw;
            }

            var usedAfter = Math.Max(0, currentUsed - existingSize + written);
            return new VolumeFileWriteResult("/" + relPath, written, usedAfter);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task CreateDirectoryAsync(string volumeId, string path, CancellationToken cancellationToken)
    {
        var normalizedVolume = ValidateVolumeId(volumeId);
        var relPath = NormalizeRelativePath(path, allowRoot: false);

        var gate = GetLock(normalizedVolume);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var dataDir = RequireExistingDataDir(normalizedVolume);
            var targetDir = ResolveSafeEntryPath(dataDir, relPath, allowSymlinkFinal: false);
            if (File.Exists(targetDir))
            {
                throw new SandboxConflictException($"A file already exists at '/{relPath}'.", "PathConflict");
            }

            EnsureDirectoriesWithinDataDir(dataDir, targetDir);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task RenameEntryAsync(string volumeId, string fromPath, string toPath, bool overwrite, CancellationToken cancellationToken)
    {
        var normalizedVolume = ValidateVolumeId(volumeId);
        var relFrom = NormalizeRelativePath(fromPath, allowRoot: false);
        var relTo = NormalizeRelativePath(toPath, allowRoot: false);

        if (string.Equals(relFrom, relTo, StringComparison.Ordinal))
        {
            return;
        }

        if (relTo.StartsWith(relFrom + "/", StringComparison.Ordinal))
        {
            throw new SandboxValidationException("Cannot move a directory into itself.");
        }

        var gate = GetLock(normalizedVolume);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var dataDir = RequireExistingDataDir(normalizedVolume);
            var sourceFull = ResolveSafeEntryPath(dataDir, relFrom, allowSymlinkFinal: false);
            var destFull = ResolveSafeEntryPath(dataDir, relTo, allowSymlinkFinal: false);

            var isDir = Directory.Exists(sourceFull);
            var isFile = !isDir && File.Exists(sourceFull);
            if (!isDir && !isFile)
            {
                throw new SandboxNotFoundException($"Path '/{relFrom}' not found in volume '{normalizedVolume}'.");
            }

            var destExists = File.Exists(destFull) || Directory.Exists(destFull);
            if (destExists && !overwrite)
            {
                throw new SandboxConflictException($"Target path '/{relTo}' already exists.", "PathConflict");
            }

            var destParent = Path.GetDirectoryName(destFull)
                ?? throw new SandboxValidationException("Invalid destination path.");
            EnsureDirectoriesWithinDataDir(dataDir, destParent);

            if (isFile)
            {
                if (Directory.Exists(destFull))
                {
                    throw new SandboxConflictException($"Target path '/{relTo}' is a directory.", "PathConflict");
                }

                File.Move(sourceFull, destFull, overwrite: overwrite);
            }
            else
            {
                if (File.Exists(destFull))
                {
                    if (!overwrite)
                    {
                        throw new SandboxConflictException($"Target path '/{relTo}' is a file.", "PathConflict");
                    }

                    File.Delete(destFull);
                }
                else if (Directory.Exists(destFull))
                {
                    if (!overwrite)
                    {
                        throw new SandboxConflictException($"Target directory '/{relTo}' already exists.", "PathConflict");
                    }

                    Directory.Delete(destFull, recursive: true);
                }

                Directory.Move(sourceFull, destFull);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<VolumeFileDeleteResult> DeleteEntryAsync(string volumeId, string path, CancellationToken cancellationToken)
    {
        var normalizedVolume = ValidateVolumeId(volumeId);
        var relPath = NormalizeRelativePath(path, allowRoot: false);

        var gate = GetLock(normalizedVolume);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var dataDir = RequireExistingDataDir(normalizedVolume);
            var targetFull = ResolveSafeEntryPath(dataDir, relPath, allowSymlinkFinal: true);

            // Allow deleting a symlink itself (unlink), but never follow a symlink to delete external targets!
            var fileInfo = new FileInfo(targetFull);
            var dirInfo = new DirectoryInfo(targetFull);
            if (!fileInfo.Exists && !dirInfo.Exists)
            {
                throw new SandboxNotFoundException($"Path '/{relPath}' not found in volume '{normalizedVolume}'.");
            }

            var attr = File.GetAttributes(targetFull);
            long freedBytes;
            if ((attr & FileAttributes.ReparsePoint) != 0)
            {
                freedBytes = 0;
                if ((attr & FileAttributes.Directory) != 0)
                {
                    Directory.Delete(targetFull, recursive: false);
                }
                else
                {
                    File.Delete(targetFull);
                }
            }
            else if ((attr & FileAttributes.Directory) != 0)
            {
                freedBytes = ComputeDirectoryBytes(targetFull);
                Directory.Delete(targetFull, recursive: true);
            }
            else
            {
                freedBytes = fileInfo.Length;
                File.Delete(targetFull);
            }

            var usedAfter = ComputeDirectoryBytes(dataDir);
            return new VolumeFileDeleteResult("/" + relPath, freedBytes, usedAfter);
        }
        finally
        {
            gate.Release();
        }
    }

    private string RequireExistingDataDir(string normalizedVolumeId)
    {
        var dataDir = Path.Combine(GetVolumeContainerDir(normalizedVolumeId), DataDirectoryName);
        if (!Directory.Exists(dataDir))
        {
            throw new SandboxNotFoundException($"Managed volume '{normalizedVolumeId}' not found.");
        }

        return Path.GetFullPath(dataDir);
    }

    private static string NormalizeRelativePath(string? rawPath, bool allowRoot)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            if (allowRoot)
            {
                return string.Empty;
            }

            throw new SandboxValidationException("File path is required.");
        }

        var normalized = rawPath.Replace('\\', '/').Trim();
        if (normalized.Contains('\0', StringComparison.Ordinal))
        {
            throw new SandboxValidationException("Path contains invalid null character.");
        }

        var trimmed = normalized.Trim('/');
        if (string.IsNullOrEmpty(trimmed))
        {
            if (allowRoot)
            {
                return string.Empty;
            }

            throw new SandboxValidationException("Cannot perform this operation on the volume root directory.");
        }

        var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var clean = new List<string>(segments.Length);
        foreach (var seg in segments)
        {
            if (seg == ".")
            {
                continue;
            }

            if (seg == "..")
            {
                throw new SandboxValidationException("Path must not contain '..' traversal segments.");
            }

            if (seg.Length > 255)
            {
                throw new SandboxValidationException("Path segment exceeds 255 characters.");
            }

            clean.Add(seg);
        }

        if (clean.Count == 0)
        {
            if (allowRoot)
            {
                return string.Empty;
            }

            throw new SandboxValidationException("Cannot perform this operation on the volume root directory.");
        }

        return string.Join('/', clean);
    }

    private static string ResolveSafeEntryPath(string dataDirFull, string normalizedRelPath, bool allowSymlinkFinal)
    {
        var rootFull = Path.GetFullPath(dataDirFull);
        if (string.IsNullOrEmpty(normalizedRelPath))
        {
            return rootFull;
        }

        var segments = normalizedRelPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = rootFull;
        for (var i = 0; i < segments.Length; i++)
        {
            var isFinal = i == segments.Length - 1;
            current = Path.Combine(current, segments[i]);
            var fullCurrent = Path.GetFullPath(current);
            var rootPrefix = EnsureTrailingSeparator(rootFull);
            if (!fullCurrent.StartsWith(rootPrefix, StringComparison.Ordinal))
            {
                throw new SandboxValidationException("Resolved path escapes volume root.");
            }

            if (File.Exists(fullCurrent) || Directory.Exists(fullCurrent))
            {
                var attr = File.GetAttributes(fullCurrent);
                if ((attr & FileAttributes.ReparsePoint) != 0 && (!isFinal || !allowSymlinkFinal))
                {
                    throw new SandboxValidationException("Symbolic links are not permitted for direct file operations.");
                }
            }
        }

        return Path.GetFullPath(current);
    }

    private static void EnsureDirectoriesWithinDataDir(string dataDirFull, string targetDirFull)
    {
        var rootFull = Path.GetFullPath(dataDirFull);
        var destFull = Path.GetFullPath(targetDirFull);
        if (string.Equals(rootFull, destFull, StringComparison.Ordinal))
        {
            return;
        }

        var rel = Path.GetRelativePath(rootFull, destFull);
        if (rel.StartsWith("..", StringComparison.Ordinal))
        {
            throw new SandboxValidationException("Target directory escapes volume root.");
        }

        var segments = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = rootFull;
        foreach (var seg in segments)
        {
            current = Path.Combine(current, seg);
            if (File.Exists(current))
            {
                throw new SandboxConflictException($"Cannot create directory because a file exists at '{seg}'.", "PathConflict");
            }

            if (!Directory.Exists(current))
            {
                Directory.CreateDirectory(current);
                EnsureContainerWritableMode(current);
            }
            else if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new SandboxValidationException("Symbolic links are not permitted in directory path.");
            }
        }
    }

    private static void EnsureContainerWritableFileMode(string filePath)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(
                filePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite
                | UnixFileMode.GroupRead | UnixFileMode.GroupWrite
                | UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
        }
        catch
        {
        }
    }
}
