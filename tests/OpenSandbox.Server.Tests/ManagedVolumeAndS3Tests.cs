using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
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
            Assert.Equal("cloud-vols/vol-user-1/generations/0000000001.tar.gz.enc", pushed.SnapshotKey);

            // Ciphertext stored in S3 must start with OSB1 magic and not expose plaintext
            var rawObject = mockS3.Objects["/cloud-bucket/cloud-vols/vol-user-1/generations/0000000001.tar.gz.enc"];
            Assert.Equal("OSB1", Encoding.ASCII.GetString(rawObject, 0, 4));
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

    private sealed class InMemoryS3Handler : HttpMessageHandler
    {
        public ConcurrentDictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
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
                Objects.TryRemove(path, out _);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
        }
    }
}
