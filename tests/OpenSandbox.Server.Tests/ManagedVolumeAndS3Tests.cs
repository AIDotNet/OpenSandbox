using System.Collections.Concurrent;
using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenSandbox.Abstractions;
using OpenSandbox.Abstractions.Contracts;
using OpenSandbox.Abstractions.Services;
using OpenSandbox.Contracts;
using OpenSandbox.Runtime.Docker;
using OpenSandbox.Runtime.Docker.Engine;
using OpenSandbox.Runtime.Docker.Options;
using OpenSandbox.Runtime.Docker.Storage;
using OpenSandbox.Server.Endpoints;
using OpenSandbox.Server.Middleware;

namespace OpenSandbox.Server.Tests;

public sealed class ManagedVolumeAndS3Tests
{
    [Fact]
    public void S3SigV4Client_GeneratesCanonicalSignedHeaders_ForPathAndVirtualHostStyles()
    {
        var target = new VolumeS3Target
        {
            Endpoint = "http://s3.internal:9000",
            Bucket = "octopus-cloud-vols",
            Region = "ap-east-1",
            AccessKeyId = "AKIAEXAMPLE",
            SecretAccessKey = "secret-example-key",
            UsePathStyle = true
        };

        var pathUri = S3SigV4Client.BuildObjectUri(target, "volumes/vol-1/generations/0000000001.tar.gz.enc");
        Assert.Equal("http://s3.internal:9000/octopus-cloud-vols/volumes/vol-1/generations/0000000001.tar.gz.enc", pathUri.AbsoluteUri);

        target.UsePathStyle = false;
        var vhostUri = S3SigV4Client.BuildObjectUri(target, "volumes/vol-1/manifest.json");
        Assert.Equal("http://octopus-cloud-vols.s3.internal:9000/volumes/vol-1/manifest.json", vhostUri.AbsoluteUri);

        var payload = Encoding.UTF8.GetBytes("hello-s3");
        using var req = S3SigV4Client.CreateSignedRequest(
            HttpMethod.Put,
            pathUri,
            target,
            payload,
            "application/octet-stream",
            new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));

        Assert.Equal("20260501T120000Z", req.Headers.GetValues("x-amz-date").Single());
        var expectedHash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        Assert.Equal(expectedHash, req.Headers.GetValues("x-amz-content-sha256").Single());

        var auth = req.Headers.GetValues("Authorization").Single();
        Assert.StartsWith("AWS4-HMAC-SHA256 Credential=AKIAEXAMPLE/20260501/ap-east-1/s3/aws4_request, SignedHeaders=host;x-amz-content-sha256;x-amz-date, Signature=", auth, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LocalManagedVolumeManager_EncryptedPushAndPull_RoundTripsAndRejectsStaleGeneration()
    {
        var tempRootA = Path.Combine(Path.GetTempPath(), $"osb-vol-a-{Guid.NewGuid():N}");
        var tempRootB = Path.Combine(Path.GetTempPath(), $"osb-vol-b-{Guid.NewGuid():N}");
        var mockS3 = new InMemoryS3Handler();
        using var httpClient = new HttpClient(mockS3);
        using var s3Client = new S3SigV4Client(httpClient, ownsClient: false);

        try
        {
            using var nodeA = new LocalManagedVolumeManager(
                new ManagedVolumeOptions { RootPath = tempRootA, EnableXfsQuota = false },
                s3Client,
                ownsS3Client: false,
                NullLogger<LocalManagedVolumeManager>.Instance);
            using var nodeB = new LocalManagedVolumeManager(
                new ManagedVolumeOptions { RootPath = tempRootB, EnableXfsQuota = false },
                s3Client,
                ownsS3Client: false,
                NullLogger<LocalManagedVolumeManager>.Instance);

            var infoA = await nodeA.EnsureVolumeAsync("vol-user-1", 20, CancellationToken.None);
            Assert.Equal("vol-user-1", infoA.VolumeId);
            Assert.Equal(0, infoA.Generation);
            Assert.True(Directory.Exists(infoA.HostPath));

            // Write user workspace files into volume data directory
            Directory.CreateDirectory(Path.Combine(infoA.HostPath, "projects", "demo"));
            await File.WriteAllTextAsync(Path.Combine(infoA.HostPath, "projects", "demo", "hello.txt"), "secret-workspace-content");
            await File.WriteAllBytesAsync(Path.Combine(infoA.HostPath, "bin.dat"), [1, 2, 3, 4, 250, 251, 252]);

            var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var s3Target = new VolumeS3Target
            {
                Endpoint = "http://mock-s3.local",
                Bucket = "cloud-bucket",
                Region = "us-east-1",
                AccessKeyId = "ak",
                SecretAccessKey = "sk",
                UsePathStyle = true,
                Prefix = "cloud-vols"
            };

            var pushed = await nodeA.PushToS3Async("vol-user-1", new VolumeS3PushRequest
            {
                S3 = s3Target,
                ExpectedGeneration = 0,
                NextGeneration = 1,
                EncryptionKeyBase64 = key
            }, CancellationToken.None);

            Assert.Equal(1, pushed.Generation);
            Assert.True(pushed.Encrypted);
            Assert.Equal(2, pushed.FileCount);
            Assert.Equal("cloud-vols/vol-user-1/generations/0000000001.tar.zst.enc", pushed.SnapshotKey);

            // Zero temporary archive files should be written during streaming push
            Assert.False(Directory.Exists(Path.Combine(tempRootA, ".s3tmp")));

            // Ciphertext stored in S3 must start with OSB2 streaming magic and not expose plaintext
            var rawObject = mockS3.Objects["/cloud-bucket/cloud-vols/vol-user-1/generations/0000000001.tar.zst.enc"];
            Assert.Equal("OSB2", Encoding.ASCII.GetString(rawObject, 0, 4));
            Assert.DoesNotContain("secret-workspace-content", Encoding.UTF8.GetString(rawObject), StringComparison.Ordinal);

            // Stale generation push is rejected with VolumeGenerationMismatch
            var staleEx = await Assert.ThrowsAsync<SandboxConflictException>(() => nodeA.PushToS3Async("vol-user-1", new VolumeS3PushRequest
            {
                S3 = s3Target,
                ExpectedGeneration = 0,
                NextGeneration = 2,
                EncryptionKeyBase64 = key
            }, CancellationToken.None));
            Assert.Equal("VolumeGenerationMismatch", staleEx.Code);

            // Wrong encryption key on node B fails decryption safely without leaving partial files
            var wrongKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var decryptEx = await Assert.ThrowsAsync<SandboxConflictException>(() => nodeB.PullFromS3Async("vol-user-1", new VolumeS3PullRequest
            {
                S3 = s3Target,
                ExpectedGeneration = 1,
                SnapshotKey = pushed.SnapshotKey,
                ExpectedSha256 = pushed.Sha256,
                SizeGb = 20,
                EncryptionKeyBase64 = wrongKey
            }, CancellationToken.None));
            Assert.Equal("SnapshotDecryptionFailed", decryptEx.Code);

            // Correct encryption key restores files atomically onto node B
            var pulled = await nodeB.PullFromS3Async("vol-user-1", new VolumeS3PullRequest
            {
                S3 = s3Target,
                ExpectedGeneration = 1,
                SnapshotKey = pushed.SnapshotKey,
                ExpectedSha256 = pushed.Sha256,
                SizeGb = 20,
                EncryptionKeyBase64 = key
            }, CancellationToken.None);

            Assert.Equal(1, pulled.Generation);
            Assert.Equal(pushed.Sha256, pulled.Sha256);
            Assert.Equal(2, pulled.FileCount);
            Assert.False(Directory.Exists(Path.Combine(tempRootB, ".s3tmp")));

            var restoredPath = nodeB.ResolveVolumeHostPath("vol-user-1");
            Assert.Equal("secret-workspace-content", await File.ReadAllTextAsync(Path.Combine(restoredPath, "projects", "demo", "hello.txt")));
            Assert.Equal(new byte[] { 1, 2, 3, 4, 250, 251, 252 }, await File.ReadAllBytesAsync(Path.Combine(restoredPath, "bin.dat")));

            var inspectedB = await nodeB.InspectVolumeAsync("vol-user-1", CancellationToken.None);
            Assert.NotNull(inspectedB);
            Assert.Equal(1, inspectedB!.Generation);
            Assert.Equal(20, inspectedB.SizeGb);
            Assert.True(inspectedB.UsedBytes > 0);
        }
        finally
        {
            if (Directory.Exists(tempRootA))
            {
                Directory.Delete(tempRootA, recursive: true);
            }

            if (Directory.Exists(tempRootB))
            {
                Directory.Delete(tempRootB, recursive: true);
            }
        }
    }

    [Fact]
    public async Task VolumeEndpoints_CreateInspectResizePushPullAndDelete_WorkOverHttp()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"osb-vol-http-{Guid.NewGuid():N}");
        var mockS3 = new InMemoryS3Handler();
        using var s3Http = new HttpClient(mockS3);
        using var s3Client = new S3SigV4Client(s3Http, ownsClient: false);
        using var volumeManager = new LocalManagedVolumeManager(
            new ManagedVolumeOptions { RootPath = tempRoot, EnableXfsQuota = false },
            s3Client,
            ownsS3Client: false,
            NullLogger<LocalManagedVolumeManager>.Instance);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IManagedVolumeManager>(volumeManager);

        await using var app = builder.Build();
        app.UseMiddleware<GlobalExceptionHandlingMiddleware>();
        var v1 = app.MapGroup("/v1");
        v1.MapVolumeEndpoints();
        await app.StartAsync();

        try
        {
            using var client = app.GetTestClient();

            var createResp = await client.PostAsJsonAsync("/v1/volumes", new CreateVolumeRequest
            {
                VolumeId = "vol-http-1",
                SizeGb = 20
            });
            Assert.Equal(HttpStatusCode.OK, createResp.StatusCode);
            var created = await createResp.Content.ReadFromJsonAsync<VolumeInfoResponse>();
            Assert.NotNull(created);
            Assert.Equal(20, created!.SizeGb);

            await File.WriteAllTextAsync(Path.Combine(created.HostPath, "note.txt"), "from-http");

            var resizeResp = await client.PatchAsJsonAsync("/v1/volumes/vol-http-1", new ResizeVolumeRequest { SizeGb = 40 });
            Assert.Equal(HttpStatusCode.OK, resizeResp.StatusCode);
            var resized = await resizeResp.Content.ReadFromJsonAsync<VolumeInfoResponse>();
            Assert.Equal(40, resized!.SizeGb);

            var s3Dto = new VolumeS3TargetDto
            {
                Endpoint = "http://mock-s3.local",
                Bucket = "bucket-1",
                Region = "us-east-1",
                AccessKeyId = "ak",
                SecretAccessKey = "sk",
                UsePathStyle = true
            };

            var pushResp = await client.PostAsJsonAsync("/v1/volumes/vol-http-1/push-s3", new PushVolumeS3Request
            {
                S3 = s3Dto,
                ExpectedGeneration = 0,
                NextGeneration = 1
            });
            Assert.Equal(HttpStatusCode.OK, pushResp.StatusCode);
            var pushed = await pushResp.Content.ReadFromJsonAsync<PushVolumeS3Response>();
            Assert.Equal(1, pushed!.Generation);

            var delResp = await client.DeleteAsync("/v1/volumes/vol-http-1");
            Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);

            var getMissing = await client.GetAsync("/v1/volumes/vol-http-1");
            Assert.Equal(HttpStatusCode.NotFound, getMissing.StatusCode);

            var pullResp = await client.PostAsJsonAsync("/v1/volumes/vol-http-1/pull-s3", new PullVolumeS3Request
            {
                S3 = s3Dto,
                ExpectedGeneration = 1,
                SnapshotKey = pushed.SnapshotKey,
                ExpectedSha256 = pushed.Sha256,
                SizeGb = 40
            });
            Assert.Equal(HttpStatusCode.OK, pullResp.StatusCode);
            Assert.Equal("from-http", await File.ReadAllTextAsync(Path.Combine(volumeManager.ResolveVolumeHostPath("vol-http-1"), "note.txt")));

            // Volume file CRUD + quota + traversal protection over HTTP endpoints.
            var mkdirResp = await client.PostAsJsonAsync("/v1/volumes/vol-http-1/files/mkdir", new VolumeCreateDirectoryRequest { Path = "/docs/sub" });
            Assert.Equal(HttpStatusCode.NoContent, mkdirResp.StatusCode);

            using (var uploadReq = new HttpRequestMessage(HttpMethod.Put, "/v1/volumes/vol-http-1/files/content?path=%2Fdocs%2Fsub%2Fhello.txt&maxVolumeBytes=1024"))
            {
                uploadReq.Content = new ByteArrayContent("hello storage!"u8.ToArray());
                var uploadResp = await client.SendAsync(uploadReq);
                Assert.Equal(HttpStatusCode.OK, uploadResp.StatusCode);
                var uploaded = await uploadResp.Content.ReadFromJsonAsync<VolumeFileWriteResponse>();
                Assert.NotNull(uploaded);
                Assert.Equal("/docs/sub/hello.txt", uploaded!.Path);
                Assert.Equal(14, uploaded.SizeBytes);
            }

            // Exceeding maxVolumeBytes must fail with 409 Conflict.
            using (var overQuotaReq = new HttpRequestMessage(HttpMethod.Put, "/v1/volumes/vol-http-1/files/content?path=%2Fdocs%2Fbig.bin&maxVolumeBytes=16"))
            {
                overQuotaReq.Content = new ByteArrayContent(new byte[32]);
                var overResp = await client.SendAsync(overQuotaReq);
                Assert.Equal(HttpStatusCode.Conflict, overResp.StatusCode);
            }

            // Path traversal must fail with 400 BadRequest.
            var traversalResp = await client.GetAsync("/v1/volumes/vol-http-1/files?path=..%2F..%2Fetc");
            Assert.Equal(HttpStatusCode.BadRequest, traversalResp.StatusCode);

            var listResp = await client.GetFromJsonAsync<VolumeFileListResponse>("/v1/volumes/vol-http-1/files?path=%2Fdocs%2Fsub");
            Assert.NotNull(listResp);
            var item = Assert.Single(listResp!.Entries);
            Assert.Equal("hello.txt", item.Name);
            Assert.Equal(14, item.SizeBytes);

            var downloadedText = await client.GetStringAsync("/v1/volumes/vol-http-1/files/content?path=%2Fdocs%2Fsub%2Fhello.txt");
            Assert.Equal("hello storage!", downloadedText);

            var renameResp = await client.PostAsJsonAsync("/v1/volumes/vol-http-1/files/rename", new VolumeRenameRequest
            {
                FromPath = "/docs/sub/hello.txt",
                ToPath = "/docs/sub/renamed.txt"
            });
            Assert.Equal(HttpStatusCode.NoContent, renameResp.StatusCode);

            var deleteFileResp = await client.DeleteAsync("/v1/volumes/vol-http-1/files?path=%2Fdocs%2Fsub%2Frenamed.txt");
            Assert.Equal(HttpStatusCode.OK, deleteFileResp.StatusCode);
            var deleted = await deleteFileResp.Content.ReadFromJsonAsync<VolumeFileDeleteResponse>();
            Assert.NotNull(deleted);
            Assert.Equal(14, deleted!.FreedBytes);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DockerSandboxRuntime_BuildValidatedBinds_ResolvesManagedVolumeWithoutHostAllowlist()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"osb-vol-bind-{Guid.NewGuid():N}");
        using var s3Http = new HttpClient(new InMemoryS3Handler());
        using var s3Client = new S3SigV4Client(s3Http, ownsClient: false);
        using var volumeManager = new LocalManagedVolumeManager(
            new ManagedVolumeOptions { RootPath = tempRoot, EnableXfsQuota = false },
            s3Client,
            ownsS3Client: false,
            NullLogger<LocalManagedVolumeManager>.Instance);

        try
        {
            var options = new DockerRuntimeOptions
            {
                AllowUnrestrictedHostVolumes = false,
                AllowedHostVolumeRoots = []
            };
            using var dockerHandler = new InMemoryS3Handler();
            using var engine = new DockerEngineClient(dockerHandler, "v1.43");
            using var runtime = new DockerSandboxRuntime(options, NullLogger<DockerSandboxRuntime>.Instance, engine, volumeManager);

            var binds = await runtime.BuildValidatedBindsAsync(
            [
                new SandboxVolumeSpec
                {
                    Name = "home",
                    MountPath = "/home/octo",
                    Managed = new SandboxManagedVolume { Name = "vol-cloud-42", SizeGb = 20 }
                }
            ], CancellationToken.None);

            Assert.Single(binds);
            var expectedHostPath = volumeManager.ResolveVolumeHostPath("vol-cloud-42");
            Assert.Equal($"{expectedHostPath}:/home/octo", binds[0]);
            Assert.True(Directory.Exists(expectedHostPath));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task LocalManagedVolumeManager_ChunkedV2Encryption_RoundTripsMultiChunkAndDetectsTruncation()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"osb-v2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var plainPath = Path.Combine(tempDir, "plain.bin");
            var encPath = Path.Combine(tempDir, "enc.bin");
            var decPath = Path.Combine(tempDir, "dec.bin");
            var truncatedPath = Path.Combine(tempDir, "trunc.bin");

            // 100 KB plaintext split across 32 KB chunks -> 4 chunks (3 full + 1 partial)
            var plaintext = RandomNumberGenerator.GetBytes(100 * 1024 + 17);
            await File.WriteAllBytesAsync(plainPath, plaintext);

            var key = RandomNumberGenerator.GetBytes(32);
            var aad = Encoding.UTF8.GetBytes("vol-big:42");

            await LocalManagedVolumeManager.EncryptFileAesGcmV2Async(plainPath, encPath, key, aad, chunkSize: 32 * 1024, CancellationToken.None);

            var encrypted = await File.ReadAllBytesAsync(encPath);
            Assert.Equal("OSB2", Encoding.ASCII.GetString(encrypted, 0, 4));

            await LocalManagedVolumeManager.DecryptFileAesGcmV2Async(encPath, decPath, key, aad, CancellationToken.None);
            Assert.Equal(plaintext, await File.ReadAllBytesAsync(decPath));

            // Wrong key fails cleanly
            var wrongKey = RandomNumberGenerator.GetBytes(32);
            var exKey = await Assert.ThrowsAsync<SandboxConflictException>(() =>
                LocalManagedVolumeManager.DecryptFileAesGcmV2Async(encPath, decPath, wrongKey, aad, CancellationToken.None));
            Assert.Equal("SnapshotDecryptionFailed", exKey.Code);

            // Dropping the final chunk must fail authentication (isFinal mismatch)
            var headerLen = 4 + 8 + 4;
            var firstChunkTotal = 4 + 16 + 32 * 1024;
            await File.WriteAllBytesAsync(truncatedPath, encrypted[..(headerLen + firstChunkTotal)]);
            var exTrunc = await Assert.ThrowsAsync<SandboxConflictException>(() =>
                LocalManagedVolumeManager.DecryptFileAesGcmV2Async(truncatedPath, decPath, key, aad, CancellationToken.None));
            Assert.Equal("SnapshotDecryptionFailed", exTrunc.Code);

            // Streaming AesGcmV2EncryptStream <-> AesGcmV2DecryptStream must be wire-compatible and detect truncation too
            using var streamEnc = new MemoryStream();
            await using (var encStream = new AesGcmV2EncryptStream(streamEnc, key, aad, chunkSize: 32 * 1024, leaveOpen: true))
            {
                await encStream.WriteAsync(plaintext);
                await encStream.CompleteAsync();
            }

            var streamEncryptedBytes = streamEnc.ToArray();
            Assert.Equal("OSB2", Encoding.ASCII.GetString(streamEncryptedBytes, 0, 4));

            // Decrypt streaming ciphertext with streaming decryptor
            using var decOut = new MemoryStream();
            await using (var decStream = new AesGcmV2DecryptStream(new MemoryStream(streamEncryptedBytes), key, aad))
            {
                await decStream.CopyToAsync(decOut);
            }

            Assert.Equal(plaintext, decOut.ToArray());

            // Truncated streaming ciphertext must also fail authentication
            await using var truncDecStream = new AesGcmV2DecryptStream(
                new MemoryStream(streamEncryptedBytes[..(headerLen + firstChunkTotal)]),
                key,
                aad);
            var exStreamTrunc = await Assert.ThrowsAsync<SandboxConflictException>(() =>
                truncDecStream.CopyToAsync(Stream.Null));
            Assert.Equal("SnapshotDecryptionFailed", exStreamTrunc.Code);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task LocalManagedVolumeManager_StreamingPull_BackwardCompatibleWithLegacyOsb1AndOsb2GzipSnapshots()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"osb-vol-legacy-{Guid.NewGuid():N}");
        var mockS3 = new InMemoryS3Handler();
        using var httpClient = new HttpClient(mockS3);
        using var s3Client = new S3SigV4Client(httpClient, ownsClient: false);

        try
        {
            using var manager = new LocalManagedVolumeManager(
                new ManagedVolumeOptions { RootPath = tempRoot, EnableXfsQuota = false },
                s3Client,
                ownsS3Client: false,
                NullLogger<LocalManagedVolumeManager>.Instance);

            var keyBytes = RandomNumberGenerator.GetBytes(32);
            var keyBase64 = Convert.ToBase64String(keyBytes);
            var s3Target = new VolumeS3Target
            {
                Endpoint = "http://mock-s3.local",
                Bucket = "legacy-bucket",
                Region = "us-east-1",
                AccessKeyId = "ak",
                SecretAccessKey = "sk",
                UsePathStyle = true,
                Prefix = "volumes"
            };

            // Build a legacy .tar.gz payload in memory
            byte[] legacyTarGz;
            using (var ms = new MemoryStream())
            {
                await using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                await using (var tar = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
                {
                    var entry = new PaxTarEntry(TarEntryType.RegularFile, "legacy/hello.txt")
                    {
                        DataStream = new MemoryStream("from-legacy-gzip"u8.ToArray())
                    };
                    await tar.WriteEntryAsync(entry);
                }

                legacyTarGz = ms.ToArray();
            }

            var sha256 = Convert.ToHexString(SHA256.HashData(legacyTarGz)).ToLowerInvariant();

            // 1. Legacy OSB1 + gzip snapshot
            var aad1 = Encoding.UTF8.GetBytes("vol-legacy:1");
            var osb1Key = "volumes/vol-legacy/generations/0000000001.tar.gz.enc";
            mockS3.Objects[$"/legacy-bucket/{osb1Key}"] = LocalManagedVolumeManager.EncryptAesGcm(legacyTarGz, keyBytes, aad1);

            var pulled1 = await manager.PullFromS3Async("vol-legacy", new VolumeS3PullRequest
            {
                S3 = s3Target,
                ExpectedGeneration = 1,
                SnapshotKey = osb1Key,
                ExpectedSha256 = sha256,
                SizeGb = 20,
                EncryptionKeyBase64 = keyBase64
            }, CancellationToken.None);

            Assert.Equal(sha256, pulled1.Sha256);
            Assert.Equal("from-legacy-gzip", await File.ReadAllTextAsync(Path.Combine(manager.ResolveVolumeHostPath("vol-legacy"), "legacy", "hello.txt")));

            // 2. Legacy OSB2 + gzip snapshot (discovered via fallback without explicit SnapshotKey or manifest)
            var aad2 = Encoding.UTF8.GetBytes("vol-legacy:2");
            var osb2Key = "volumes/vol-legacy/generations/0000000002.tar.gz.enc";
            using (var encMs = new MemoryStream())
            {
                await using (var encStream = new AesGcmV2EncryptStream(encMs, keyBytes, aad2, chunkSize: 1024, leaveOpen: true))
                {
                    await encStream.WriteAsync(legacyTarGz);
                    await encStream.CompleteAsync();
                }

                mockS3.Objects[$"/legacy-bucket/{osb2Key}"] = encMs.ToArray();
            }

            var pulled2 = await manager.PullFromS3Async("vol-legacy", new VolumeS3PullRequest
            {
                S3 = s3Target,
                ExpectedGeneration = 2,
                ExpectedSha256 = sha256,
                SizeGb = 20,
                EncryptionKeyBase64 = keyBase64
            }, CancellationToken.None);

            Assert.Equal(osb2Key, pulled2.SnapshotKey);
            Assert.Equal(sha256, pulled2.Sha256);
            Assert.Equal("from-legacy-gzip", await File.ReadAllTextAsync(Path.Combine(manager.ResolveVolumeHostPath("vol-legacy"), "legacy", "hello.txt")));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task LocalManagedVolumeManager_ParallelZstdMultiBlockAndMultipartStreamUpload_RoundTripsCleanly()
    {
        var tempRootA = Path.Combine(Path.GetTempPath(), $"osb-vol-big-a-{Guid.NewGuid():N}");
        var tempRootB = Path.Combine(Path.GetTempPath(), $"osb-vol-big-b-{Guid.NewGuid():N}");
        var mockS3 = new InMemoryS3Handler();
        using var httpClient = new HttpClient(mockS3);
        using var s3Client = new S3SigV4Client(httpClient, ownsClient: false);

        try
        {
            using var nodeA = new LocalManagedVolumeManager(
                new ManagedVolumeOptions
                {
                    RootPath = tempRootA,
                    EnableXfsQuota = false,
                    SnapshotCompression = "zstd",
                    SnapshotCompressionLevel = 3,
                    SnapshotCompressionParallelism = 4,
                    S3MaxUploadConcurrency = 4
                },
                s3Client,
                ownsS3Client: false,
                NullLogger<LocalManagedVolumeManager>.Instance);
            using var nodeB = new LocalManagedVolumeManager(
                new ManagedVolumeOptions { RootPath = tempRootB, EnableXfsQuota = false },
                s3Client,
                ownsS3Client: false,
                NullLogger<LocalManagedVolumeManager>.Instance);

            var infoA = await nodeA.EnsureVolumeAsync("vol-big-zstd", 20, CancellationToken.None);

            // Write 6 MiB of incompressible random bytes + 4 MiB of compressible text so multiple
            // 2 MiB parallel Zstd frames and multiple 4 MiB AES-GCM chunks are exercised.
            var randomBlob = RandomNumberGenerator.GetBytes(6 * 1024 * 1024 + 123);
            var textBlob = new string('A', 4 * 1024 * 1024);
            await File.WriteAllBytesAsync(Path.Combine(infoA.HostPath, "random.bin"), randomBlob);
            await File.WriteAllTextAsync(Path.Combine(infoA.HostPath, "repeated.txt"), textBlob);

            var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var s3Target = new VolumeS3Target
            {
                Endpoint = "http://mock-s3.local",
                Bucket = "big-bucket",
                Region = "ap-east-1",
                AccessKeyId = "ak",
                SecretAccessKey = "sk",
                UsePathStyle = true,
                Prefix = "volumes"
            };

            var pushed = await nodeA.PushToS3Async("vol-big-zstd", new VolumeS3PushRequest
            {
                S3 = s3Target,
                ExpectedGeneration = 0,
                NextGeneration = 1,
                EncryptionKeyBase64 = key
            }, CancellationToken.None);

            Assert.Equal(2, pushed.FileCount);
            Assert.EndsWith(".tar.zst.enc", pushed.SnapshotKey, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(tempRootA, ".s3tmp")));

            // Also directly exercise parallel multipart streaming upload with a small part size (512 KiB)
            var multipartPayload = RandomNumberGenerator.GetBytes(2 * 1024 * 1024 + 77);
            await s3Client.PutObjectFromStreamAsync(
                s3Target,
                "volumes/multipart-test.bin",
                "application/octet-stream",
                async (sink, ct) => await sink.WriteAsync(multipartPayload, ct),
                CancellationToken.None,
                partSizeOverride: 512 * 1024,
                maxConcurrentParts: 4);
            Assert.Equal(multipartPayload, mockS3.Objects["/big-bucket/volumes/multipart-test.bin"]);
            Assert.True(mockS3.MultipartCompletedCount >= 1);

            var pulled = await nodeB.PullFromS3Async("vol-big-zstd", new VolumeS3PullRequest
            {
                S3 = s3Target,
                ExpectedGeneration = 1,
                SnapshotKey = pushed.SnapshotKey,
                ExpectedSha256 = pushed.Sha256,
                SizeGb = 20,
                EncryptionKeyBase64 = key
            }, CancellationToken.None);

            Assert.Equal(pushed.Sha256, pulled.Sha256);
            Assert.Equal(2, pulled.FileCount);
            Assert.False(Directory.Exists(Path.Combine(tempRootB, ".s3tmp")));
            Assert.Equal(randomBlob, await File.ReadAllBytesAsync(Path.Combine(nodeB.ResolveVolumeHostPath("vol-big-zstd"), "random.bin")));
            Assert.Equal(textBlob, await File.ReadAllTextAsync(Path.Combine(nodeB.ResolveVolumeHostPath("vol-big-zstd"), "repeated.txt")));
        }
        finally
        {
            if (Directory.Exists(tempRootA))
            {
                Directory.Delete(tempRootA, recursive: true);
            }

            if (Directory.Exists(tempRootB))
            {
                Directory.Delete(tempRootB, recursive: true);
            }
        }
    }

    private sealed class InMemoryS3Handler : HttpMessageHandler
    {
        public ConcurrentDictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<int, byte[]>> _uploads = new(StringComparer.Ordinal);
        public int MultipartCompletedCount;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = request.RequestUri.Query;

            // Initiate multipart upload: POST /bucket/key?uploads=
            if (request.Method == HttpMethod.Post && query.Contains("uploads=", StringComparison.Ordinal))
            {
                var uploadId = Guid.NewGuid().ToString("N");
                _uploads[uploadId] = new ConcurrentDictionary<int, byte[]>();
                var xml = $"<InitiateMultipartUploadResult><UploadId>{uploadId}</UploadId></InitiateMultipartUploadResult>";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(xml, Encoding.UTF8, "application/xml")
                };
            }

            // Complete multipart upload: POST /bucket/key?uploadId=...
            if (request.Method == HttpMethod.Post && query.Contains("uploadId=", StringComparison.Ordinal))
            {
                var uploadId = ExtractQueryParam(query, "uploadId");
                if (!_uploads.TryRemove(uploadId, out var parts))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
                var doc = XDocument.Parse(body);
                var partNumbers = doc.Descendants()
                    .Where(static e => e.Name.LocalName == "PartNumber")
                    .Select(static e => int.Parse(e.Value, CultureInfo.InvariantCulture))
                    .ToList();

                using var combined = new MemoryStream();
                foreach (var partNum in partNumbers)
                {
                    combined.Write(parts[partNum]);
                }

                Objects[path] = combined.ToArray();
                Interlocked.Increment(ref MultipartCompletedCount);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<CompleteMultipartUploadResult />", Encoding.UTF8, "application/xml")
                };
            }

            // Upload part: PUT /bucket/key?partNumber=N&uploadId=...
            if (request.Method == HttpMethod.Put && query.Contains("uploadId=", StringComparison.Ordinal))
            {
                var uploadId = ExtractQueryParam(query, "uploadId");
                var partNumber = int.Parse(ExtractQueryParam(query, "partNumber"), CultureInfo.InvariantCulture);
                var bytes = request.Content != null
                    ? await request.Content.ReadAsByteArrayAsync(cancellationToken)
                    : [];
                _uploads[uploadId][partNumber] = bytes;
                var resp = new HttpResponseMessage(HttpStatusCode.OK);
                resp.Headers.ETag = new EntityTagHeaderValue($"\"part-{partNumber}\"");
                return resp;
            }

            if (request.Method == HttpMethod.Put)
            {
                var bytes = request.Content != null
                    ? await request.Content.ReadAsByteArrayAsync(cancellationToken)
                    : [];
                Objects[path] = bytes;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (request.Method == HttpMethod.Get)
            {
                if (!Objects.TryGetValue(path, out var bytes))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes)
                };
            }

            if (request.Method == HttpMethod.Delete)
            {
                if (query.Contains("uploadId=", StringComparison.Ordinal))
                {
                    var uploadId = ExtractQueryParam(query, "uploadId");
                    _uploads.TryRemove(uploadId, out _);
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }

                Objects.TryRemove(path, out _);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
        }

        private static string ExtractQueryParam(string query, string key)
        {
            foreach (var segment in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = segment.IndexOf('=');
                if (eq > 0 && string.Equals(segment[..eq], key, StringComparison.Ordinal))
                {
                    return Uri.UnescapeDataString(segment[(eq + 1)..]);
                }
            }

            return string.Empty;
        }
    }
}
