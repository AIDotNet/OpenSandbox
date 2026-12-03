using System.Buffers.Binary;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OpenSandbox.Abstractions;
using OpenSandbox.Abstractions.Contracts;
using OpenSandbox.Runtime.Docker;
using OpenSandbox.Runtime.Docker.Engine;
using OpenSandbox.Runtime.Docker.Options;

namespace OpenSandbox.Server.Tests;

public sealed class DockerSandboxRuntimeTests
{
    [Fact]
    public async Task CreateAsync_AppliesSecurityHardening_AndAutoPullsMissingImage()
    {
        var createCalls = 0;
        var pulled = false;
        var started = false;
        JsonDocument? capturedCreateBody = null;

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Post && path.StartsWith("/v1.43/containers/create", StringComparison.Ordinal))
            {
                createCalls++;
                var body = await req.Content!.ReadAsStringAsync(ct);
                capturedCreateBody = JsonDocument.Parse(body);
                if (createCalls == 1)
                {
                    return JsonResponse(HttpStatusCode.NotFound, new { message = "No such image: alpine:latest" });
                }

                return JsonResponse(HttpStatusCode.Created, new { Id = "cid-12345" });
            }

            if (req.Method == HttpMethod.Post && path.StartsWith("/v1.43/images/create?fromImage=", StringComparison.Ordinal))
            {
                pulled = true;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"status\":\"Pull complete\"}\n", Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Post && path == "/v1.43/containers/cid-12345/start")
            {
                started = true;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            throw new InvalidOperationException($"Unexpected Docker API request: {req.Method} {path}");
        });

        var options = new DockerRuntimeOptions
        {
            Security = new DockerSecurityOptions
            {
                DropAllCapabilities = true,
                NoNewPrivileges = true,
                PidsLimit = 128,
                DisableSwap = true,
                Runtime = "runsc",
                DefaultUser = "1000:1000"
            }
        };

        using var client = new DockerEngineClient(handler);
        using var runtime = new DockerSandboxRuntime(options, NullLogger<DockerSandboxRuntime>.Instance, client);

        var id = await runtime.CreateAsync(new SandboxRecord
        {
            Id = "sb-1",
            ContainerName = "opensandbox-sb1",
            Image = "alpine:latest",
            ResourceLimits = new SandboxResourceLimits { Cpu = "500m", Memory = "256Mi" },
            NetworkPolicy = new SandboxNetworkPolicy { DefaultAction = "Allow" }
        }, CancellationToken.None);

        Assert.Equal("cid-12345", id);
        Assert.True(pulled);
        Assert.True(started);
        Assert.Equal(2, createCalls);
        Assert.NotNull(capturedCreateBody);

        var root = capturedCreateBody!.RootElement;
        Assert.Equal("1000:1000", root.GetProperty("User").GetString());
        var hostConfig = root.GetProperty("HostConfig");
        Assert.Equal(500_000_000L, hostConfig.GetProperty("NanoCpus").GetInt64());
        Assert.Equal(256L * 1024 * 1024, hostConfig.GetProperty("Memory").GetInt64());
        Assert.Equal(256L * 1024 * 1024, hostConfig.GetProperty("MemorySwap").GetInt64());
        Assert.Equal(128L, hostConfig.GetProperty("PidsLimit").GetInt64());
        Assert.Equal("runsc", hostConfig.GetProperty("Runtime").GetString());
        Assert.Contains("ALL", hostConfig.GetProperty("CapDrop").EnumerateArray().Select(static x => x.GetString()));
        Assert.Contains("no-new-privileges:true", hostConfig.GetProperty("SecurityOpt").EnumerateArray().Select(static x => x.GetString()));
    }

    [Fact]
    public void BuildValidatedBinds_EnforcesAllowlist_AndRejectsTraversal()
    {
        var allowedRoot = Path.Combine(Path.GetTempPath(), "opensandbox-allowed-root");
        var options = new DockerRuntimeOptions
        {
            AllowedHostVolumeRoots = [allowedRoot]
        };

        using var client = new DockerEngineClient(new StubHttpMessageHandler((_, _) => throw new NotImplementedException()));
        using var runtime = new DockerSandboxRuntime(options, NullLogger<DockerSandboxRuntime>.Instance, client);

        // Valid bind inside allowlist
        var binds = runtime.BuildValidatedBinds([
            new SandboxVolumeSpec
            {
                Name = "work",
                MountPath = "/workspace",
                ReadOnly = true,
                SubPath = "tenant-a",
                Host = new SandboxHostVolume { Path = allowedRoot }
            }
        ]);
        Assert.Single(binds);
        Assert.EndsWith(":/workspace:ro", binds[0], StringComparison.Ordinal);

        // Reject traversal in SubPath
        Assert.Throws<SandboxForbiddenException>(() => runtime.BuildValidatedBinds([
            new SandboxVolumeSpec
            {
                MountPath = "/workspace",
                SubPath = "../../etc",
                Host = new SandboxHostVolume { Path = allowedRoot }
            }
        ]));

        // Reject rooted SubPath
        Assert.Throws<SandboxValidationException>(() => runtime.BuildValidatedBinds([
            new SandboxVolumeSpec
            {
                MountPath = "/workspace",
                SubPath = "/etc/passwd",
                Host = new SandboxHostVolume { Path = allowedRoot }
            }
        ]));

        // Reject sibling prefix spoof (/tmp/opensandbox-allowed-root2)
        Assert.Throws<SandboxForbiddenException>(() => runtime.BuildValidatedBinds([
            new SandboxVolumeSpec
            {
                MountPath = "/workspace",
                Host = new SandboxHostVolume { Path = allowedRoot + "2" }
            }
        ]));

        // Empty allowlist disables host binds by default
        var strictRuntime = new DockerSandboxRuntime(new DockerRuntimeOptions(), NullLogger<DockerSandboxRuntime>.Instance, client);
        Assert.Throws<SandboxForbiddenException>(() => strictRuntime.BuildValidatedBinds([
            new SandboxVolumeSpec
            {
                MountPath = "/workspace",
                Host = new SandboxHostVolume { Path = allowedRoot }
            }
        ]));
    }

    [Fact]
    public async Task ResolveProxyTargetAsync_SupportsDynamicContainerIpFallback()
    {
        var inspectJson = new
        {
            Id = "cid-1",
            State = new { Status = "running", Running = true, Paused = false },
            NetworkSettings = new
            {
                IPAddress = "172.17.0.5",
                Ports = new Dictionary<string, object>
                {
                    ["80/tcp"] = new[] { new { HostIp = "0.0.0.0", HostPort = "32768" } }
                }
            }
        };

        var handler = new StubHttpMessageHandler((req, _) =>
            Task.FromResult(JsonResponse(HttpStatusCode.OK, inspectJson)));

        using var client = new DockerEngineClient(handler);
        using var runtime = new DockerSandboxRuntime(new DockerRuntimeOptions { ProxyResolutionMode = "Auto" }, NullLogger<DockerSandboxRuntime>.Instance, client);

        // Published port uses fallback host + hostPort
        var published = await runtime.ResolveProxyTargetAsync("opensandbox-1", 80, "127.0.0.1", CancellationToken.None);
        Assert.NotNull(published);
        Assert.Equal("http://127.0.0.1:32768", published!.BaseUri);
        Assert.False(published.IsContainerIp);

        // Dynamic unmapped port 9999 falls back to container IP!
        var dynamicTarget = await runtime.ResolveProxyTargetAsync("opensandbox-1", 9999, "127.0.0.1", CancellationToken.None);
        Assert.NotNull(dynamicTarget);
        Assert.Equal("http://172.17.0.5:9999", dynamicTarget!.BaseUri);
        Assert.True(dynamicTarget.IsContainerIp);

        // ContainerIp mode always routes directly to container IP even for port 80
        using var ipOnlyRuntime = new DockerSandboxRuntime(new DockerRuntimeOptions { ProxyResolutionMode = "ContainerIp" }, NullLogger<DockerSandboxRuntime>.Instance, client);
        var ipTarget = await ipOnlyRuntime.ResolveProxyTargetAsync("opensandbox-1", 80, "127.0.0.1", CancellationToken.None);
        Assert.Equal("http://172.17.0.5:80", ipTarget!.BaseUri);
    }

    [Fact]
    public async Task GetLogsAsync_DemuxesBothStdOutAndStdErr()
    {
        var framed = BuildMultiplexedStream((1, "stdout line 1\n"), (2, "stderr error line\n"), (1, "stdout line 2\n"));
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path.EndsWith("/json", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new { Id = "cid-1", Config = new { Tty = false } }));
            }

            if (path.Contains("/logs?", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(framed)
                });
            }

            throw new InvalidOperationException($"Unexpected path: {path}");
        });

        using var client = new DockerEngineClient(handler);
        using var runtime = new DockerSandboxRuntime(new DockerRuntimeOptions(), NullLogger<DockerSandboxRuntime>.Instance, client);

        var lines = await runtime.GetLogsAsync("opensandbox-1", 100, CancellationToken.None);
        Assert.NotNull(lines);
        Assert.Equal(["stdout line 1", "stderr error line", "stdout line 2"], lines);
    }

    [Fact]
    public async Task ExecuteAsync_DemuxesStdOutStdErr_AndReturnsExitCode()
    {
        var framed = BuildMultiplexedStream((1, "hello out\n"), (2, "hello err\n"));
        JsonDocument? execCreateBody = null;

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path == "/v1.43/containers/c1/exec")
            {
                execCreateBody = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
                return JsonResponse(HttpStatusCode.Created, new { Id = "exec-1" });
            }

            if (path == "/v1.43/exec/exec-1/start")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(framed) };
            }

            if (path == "/v1.43/exec/exec-1/json")
            {
                return JsonResponse(HttpStatusCode.OK, new { ID = "exec-1", Running = false, ExitCode = 42 });
            }

            throw new InvalidOperationException($"Unexpected path: {path}");
        });

        using var client = new DockerEngineClient(handler);
        using var runtime = new DockerSandboxRuntime(new DockerRuntimeOptions(), NullLogger<DockerSandboxRuntime>.Instance, client);

        var result = await runtime.ExecuteAsync("c1", new SandboxCommandRequest
        {
            Command = "echo hi",
            WorkingDirectory = "/app",
            User = "1000",
            Env = new Dictionary<string, string> { ["FOO"] = "BAR" }
        }, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(42, result!.ExitCode);
        Assert.Equal("hello out\n", result.StdOut);
        Assert.Equal("hello err\n", result.StdErr);
        Assert.Equal("/app", execCreateBody!.RootElement.GetProperty("WorkingDir").GetString());
        Assert.Equal("1000", execCreateBody.RootElement.GetProperty("User").GetString());
    }

    [Fact]
    public async Task ReadAndWriteFileAsync_UseInMemoryTarArchives_AndEnforceSizeLimit()
    {
        byte[]? uploadedTar = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Post && path == "/v1.43/containers/c1/exec")
            {
                return JsonResponse(HttpStatusCode.Created, new { Id = "exec-mkdir" });
            }

            if (req.Method == HttpMethod.Post && path == "/v1.43/exec/exec-mkdir/start")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
            }

            if (req.Method == HttpMethod.Get && path == "/v1.43/exec/exec-mkdir/json")
            {
                return JsonResponse(HttpStatusCode.OK, new { ID = "exec-mkdir", Running = false, ExitCode = 0 });
            }

            if (req.Method == HttpMethod.Put && path.StartsWith("/v1.43/containers/c1/archive?", StringComparison.Ordinal))
            {
                uploadedTar = await req.Content!.ReadAsByteArrayAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (req.Method == HttpMethod.Get && path.StartsWith("/v1.43/containers/c1/archive?", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(uploadedTar!)
                };
            }

            throw new InvalidOperationException($"Unexpected path: {req.Method} {path}");
        });

        using var client = new DockerEngineClient(handler);
        using var runtime = new DockerSandboxRuntime(new DockerRuntimeOptions { MaxFileSizeBytes = 1024 }, NullLogger<DockerSandboxRuntime>.Instance, client);

        var payload = Encoding.UTF8.GetBytes("hello tar engine api");
        await runtime.WriteFileAsync("c1", "/app/hello.txt", payload, CancellationToken.None);
        Assert.NotNull(uploadedTar);

        var read = await runtime.ReadFileAsync("c1", "/app/hello.txt", CancellationToken.None);
        Assert.NotNull(read);
        Assert.Equal("/app/hello.txt", read!.Path);
        Assert.Equal("hello.txt", read.FileName);
        Assert.Equal(payload, read.Content);

        // Oversized write rejected before hitting Docker Engine
        await Assert.ThrowsAsync<SandboxValidationException>(() =>
            runtime.WriteFileAsync("c1", "/app/big.bin", new byte[2048], CancellationToken.None));
    }

    [Fact]
    public async Task WatchEventsAsync_ParsesDockerEventStream()
    {
        var ndjson = string.Join('\n',
            JsonSerializer.Serialize(new { Type = "container", Action = "pause", id = "cid-1", time = 1700000001L, Actor = new { ID = "cid-1", Attributes = new Dictionary<string, string> { ["opensandbox.id"] = "sb-1", ["name"] = "opensandbox-1" } } }),
            JsonSerializer.Serialize(new { Type = "container", Action = "oom", id = "cid-1", time = 1700000002L, Actor = new { ID = "cid-1", Attributes = new Dictionary<string, string> { ["opensandbox.id"] = "sb-1", ["name"] = "opensandbox-1" } } }),
            JsonSerializer.Serialize(new { Type = "container", Action = "die", id = "cid-1", time = 1700000003L, Actor = new { ID = "cid-1", Attributes = new Dictionary<string, string> { ["opensandbox.id"] = "sb-1", ["name"] = "opensandbox-1", ["exitCode"] = "137" } } })) + "\n";

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            Assert.StartsWith("/v1.43/events?", req.RequestUri!.PathAndQuery, StringComparison.Ordinal);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ndjson, Encoding.UTF8, "application/x-ndjson")
            });
        });

        using var client = new DockerEngineClient(handler);
        using var runtime = new DockerSandboxRuntime(new DockerRuntimeOptions(), NullLogger<DockerSandboxRuntime>.Instance, client);

        var events = new List<SandboxRuntimeEvent>();
        await foreach (var evt in runtime.WatchEventsAsync(CancellationToken.None))
        {
            events.Add(evt);
        }

        Assert.Equal(3, events.Count);
        Assert.Equal(SandboxStateNames.Paused, events[0].State);
        Assert.Equal("oom", events[1].Reason);
        Assert.Equal(SandboxStateNames.Error, events[2].State);
        Assert.Contains("137", events[2].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunTerminalSessionAsync_SupportsCrossPlatformPtyResize()
    {
        var resizedTo = new List<(int Rows, int Cols)>();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Post && path == "/v1.43/containers/c1/exec")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.Created, new { Id = "exec-pty" }));
            }

            if (req.Method == HttpMethod.Post && path.StartsWith("/v1.43/exec/exec-pty/resize?", StringComparison.Ordinal))
            {
                var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(req.RequestUri.Query);
                resizedTo.Add((int.Parse(query["h"]!), int.Parse(query["w"]!)));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }

            throw new InvalidOperationException($"Unexpected path: {req.Method} {path}");
        });

        var ptyStream = new DuplexMemoryStream();
        using var client = new DockerEngineClient(
            handler,
            hijackedStreamFactory: (_, _) => Task.FromResult(new DockerHijackedStream(ptyStream)));
        using var runtime = new DockerSandboxRuntime(new DockerRuntimeOptions(), NullLogger<DockerSandboxRuntime>.Instance, client);

        var fakeWs = new FakeWebSocket([
            "{\"type\":\"resize\",\"cols\":160,\"rows\":45}",
            "{\"type\":\"input\",\"data\":\"ls -la\\n\"}"
        ]);

        await runtime.RunTerminalSessionAsync("c1", fakeWs, CancellationToken.None);

        Assert.Contains((45, 160), resizedTo);
        Assert.Equal("ls -la\n", ptyStream.GetWrittenText());
    }

    [Fact]
    public async Task ExecuteStreamAsync_YieldsRealTimeStdOutStdErrAndExitCode()
    {
        var framed = BuildMultiplexedStream((1, "step 1\n"), (2, "warn 1\n"), (1, "step 2\n"));
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path == "/v1.43/containers/c1/exec")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.Created, new { Id = "exec-stream" }));
            }

            if (path == "/v1.43/exec/exec-stream/start")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(framed) });
            }

            if (path == "/v1.43/exec/exec-stream/json")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new { ID = "exec-stream", Running = false, ExitCode = 0 }));
            }

            throw new InvalidOperationException($"Unexpected path: {path}");
        });

        using var client = new DockerEngineClient(handler);
        using var runtime = new DockerSandboxRuntime(new DockerRuntimeOptions(), NullLogger<DockerSandboxRuntime>.Instance, client);

        var events = new List<SandboxCommandStreamEvent>();
        await foreach (var evt in runtime.ExecuteStreamAsync("c1", new SandboxCommandRequest { Command = "build" }, CancellationToken.None))
        {
            events.Add(evt);
        }

        Assert.Equal(4, events.Count);
        Assert.Equal("stdout", events[0].Type);
        Assert.Equal("step 1\n", events[0].Data);
        Assert.Equal("stderr", events[1].Type);
        Assert.Equal("warn 1\n", events[1].Data);
        Assert.Equal("exit", events[3].Type);
        Assert.Equal(0, events[3].ExitCode);
    }

    [Fact]
    public async Task SearchFilesAsync_ParsesGrepContentMatches()
    {
        var framed = BuildMultiplexedStream((1, "/workspace/app.ts:12:export const PORT = 5173;\n/workspace/server.ts:3:const PORT = 8080;\n"));
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path == "/v1.43/containers/c1/exec")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.Created, new { Id = "exec-grep" }));
            }

            if (path == "/v1.43/exec/exec-grep/start")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(framed) });
            }

            if (path == "/v1.43/exec/exec-grep/json")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new { ID = "exec-grep", Running = false, ExitCode = 0 }));
            }

            throw new InvalidOperationException($"Unexpected path: {path}");
        });

        using var client = new DockerEngineClient(handler);
        using var runtime = new DockerSandboxRuntime(new DockerRuntimeOptions(), NullLogger<DockerSandboxRuntime>.Instance, client);

        var matches = await runtime.SearchFilesAsync("c1", new SandboxFileSearchRequest
        {
            RootPath = "/workspace",
            NamePattern = "*.ts",
            ContentPattern = "PORT"
        }, CancellationToken.None);

        Assert.Equal(2, matches.Count);
        Assert.Equal("/workspace/app.ts", matches[0].Path);
        Assert.Equal(12, matches[0].LineNumber);
        Assert.Contains("5173", matches[0].LineText, StringComparison.Ordinal);
    }

    [Fact]
    public void EgressPolicyEvaluator_BlocksCloudMetadata_AndEvaluatesOrderedRules()
    {
        var policy = new SandboxNetworkPolicy
        {
            DefaultAction = "Deny",
            BlockCloudMetadata = true,
            EgressRules =
            [
                new SandboxNetworkRule { Action = "Deny", Target = "10.0.0.0/8" },
                new SandboxNetworkRule { Action = "Allow", Target = "*.github.com" },
                new SandboxNetworkRule { Action = "Allow", Target = "pypi.org" }
            ]
        };

        EgressPolicyEvaluator.Validate(policy);
        Assert.False(EgressPolicyEvaluator.IsAllowed(policy, "169.254.169.254"));
        Assert.False(EgressPolicyEvaluator.IsAllowed(policy, "metadata.google.internal"));
        Assert.False(EgressPolicyEvaluator.IsAllowed(policy, "10.24.1.5"));
        Assert.True(EgressPolicyEvaluator.IsAllowed(policy, "api.github.com"));
        Assert.True(EgressPolicyEvaluator.IsAllowed(policy, "pypi.org"));
        Assert.False(EgressPolicyEvaluator.IsAllowed(policy, "evil.example.com"));
    }

    [Fact]
    public async Task CreateAndDeleteAsync_IsolateInternalNetworkPerSandbox_CreatesAndRemovesDedicatedNetwork()
    {
        var createdNetworks = new List<string>();
        var deletedNetworks = new List<string>();

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Get && path.StartsWith("/v1.43/networks/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (req.Method == HttpMethod.Post && path == "/v1.43/networks/create")
            {
                var doc = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
                createdNetworks.Add(doc.RootElement.GetProperty("Name").GetString()!);
                return JsonResponse(HttpStatusCode.Created, new { Id = "net-1" });
            }

            if (req.Method == HttpMethod.Post && path.StartsWith("/v1.43/containers/create", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.Created, new { Id = "cid-iso" });
            }

            if (req.Method == HttpMethod.Post && path == "/v1.43/containers/cid-iso/start")
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (req.Method == HttpMethod.Get && path == "/v1.43/containers/opensandbox-iso/json")
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    Id = "cid-iso",
                    Config = new { Labels = new Dictionary<string, string> { ["opensandbox.internal_network"] = "opensandbox-net-sb-iso" } }
                });
            }

            if (req.Method == HttpMethod.Delete && path.StartsWith("/v1.43/containers/opensandbox-iso", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (req.Method == HttpMethod.Delete && path.StartsWith("/v1.43/networks/", StringComparison.Ordinal))
            {
                deletedNetworks.Add(path["/v1.43/networks/".Length..]);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            throw new InvalidOperationException($"Unexpected path: {req.Method} {path}");
        });

        using var client = new DockerEngineClient(handler);
        using var runtime = new DockerSandboxRuntime(
            new DockerRuntimeOptions { IsolateInternalNetworkPerSandbox = true },
            NullLogger<DockerSandboxRuntime>.Instance,
            client);

        await runtime.CreateAsync(new SandboxRecord
        {
            Id = "sb-iso",
            ContainerName = "opensandbox-iso",
            Image = "alpine:latest",
            NetworkPolicy = new SandboxNetworkPolicy { DefaultAction = "Internal" }
        }, CancellationToken.None);

        await runtime.DeleteAsync("opensandbox-iso", CancellationToken.None);

        Assert.Contains("opensandbox-net-sb-iso", createdNetworks);
        Assert.Contains("opensandbox-net-sb-iso", deletedNetworks);
    }

    [Fact]
    public async Task SnapshotAsync_CallsDockerCommitApi_AndReturnsImageUri()
    {
        string? capturedPath = null;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            capturedPath = req.RequestUri!.PathAndQuery;
            return Task.FromResult(JsonResponse(HttpStatusCode.Created, new { Id = "sha256:snap12345" }));
        });

        using var client = new DockerEngineClient(handler);
        using var runtime = new DockerSandboxRuntime(new DockerRuntimeOptions(), NullLogger<DockerSandboxRuntime>.Instance, client);

        var result = await runtime.SnapshotAsync("opensandbox-1", new SandboxSnapshotRequest
        {
            Repository = "Corp/MyApp",
            Tag = "v2",
            Comment = "saved state",
            PauseContainer = true
        }, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("sha256:snap12345", result!.ImageId);
        Assert.Equal("corp/myapp:v2", result.ImageUri);
        Assert.Contains("/v1.43/commit?", capturedPath, StringComparison.Ordinal);
        Assert.Contains("container=opensandbox-1", capturedPath, StringComparison.Ordinal);
        Assert.Contains("repo=corp%2Fmyapp", capturedPath, StringComparison.Ordinal);
        Assert.Contains("tag=v2", capturedPath, StringComparison.Ordinal);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, object payload)
    {
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
    }

    private static byte[] BuildMultiplexedStream(params (byte Type, string Text)[] frames)
    {
        using var ms = new MemoryStream();
        foreach (var (type, text) in frames)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var header = new byte[8];
            header[0] = type;
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4, 4), bytes.Length);
            ms.Write(header);
            ms.Write(bytes);
        }

        return ms.ToArray();
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request, cancellationToken);
    }

    private sealed class DuplexMemoryStream : Stream
    {
        private readonly MemoryStream _written = new();
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string GetWrittenText() => Encoding.UTF8.GetString(_written.ToArray());

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => 0;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                await _closed.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }

            return 0;
        }

        public override void Write(byte[] buffer, int offset, int count) => _written.Write(buffer, offset, count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _written.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            _closed.TrySetResult();
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task StopStartUpdateResourcesAndEgressNetwork_UseDockerEngineApiProperly()
    {
        string? capturedCreateBody = null;
        string? capturedUpdateBody = null;
        var networkCreated = false;
        var stopCalled = false;
        var startCalled = false;

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Get && path == "/v1.43/networks/osb-cloud")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (req.Method == HttpMethod.Post && path == "/v1.43/networks/create")
            {
                networkCreated = true;
                var netBody = await req.Content!.ReadAsStringAsync(ct);
                Assert.Contains("\"osb-cloud\"", netBody, StringComparison.Ordinal);
                Assert.Contains("\"Internal\":false", netBody, StringComparison.Ordinal);
                return JsonResponse(HttpStatusCode.Created, new { Id = "net-cloud" });
            }

            if (req.Method == HttpMethod.Post && path.StartsWith("/v1.43/containers/create?", StringComparison.Ordinal))
            {
                capturedCreateBody = await req.Content!.ReadAsStringAsync(ct);
                return JsonResponse(HttpStatusCode.Created, new { Id = "cid-egress" });
            }

            if (req.Method == HttpMethod.Post && path == "/v1.43/containers/cid-egress/start")
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (req.Method == HttpMethod.Post && path == "/v1.43/containers/osb-cloud-1/stop?t=15")
            {
                stopCalled = true;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (req.Method == HttpMethod.Post && path == "/v1.43/containers/osb-cloud-1/start")
            {
                startCalled = true;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (req.Method == HttpMethod.Post && path == "/v1.43/containers/osb-cloud-1/update")
            {
                capturedUpdateBody = await req.Content!.ReadAsStringAsync(ct);
                return JsonResponse(HttpStatusCode.OK, new { Warnings = Array.Empty<string>() });
            }

            if (req.Method == HttpMethod.Get && path == "/v1.43/containers/osb-cloud-1/json")
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    Id = "cid-egress",
                    State = new { Status = "exited", Running = false, Paused = false, OOMKilled = false, ExitCode = 143 }
                });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new DockerEngineClient(handler);
        using var runtime = new DockerSandboxRuntime(new DockerRuntimeOptions(), NullLogger<DockerSandboxRuntime>.Instance, client);

        var id = await runtime.CreateAsync(new SandboxRecord
        {
            Id = "sb-cloud-1",
            ContainerName = "osb-cloud-1",
            Image = "octopus-cloud-host:dev",
            Runtime = "runsc",
            RestartPolicy = "unless-stopped",
            Hostname = "mauraahv8e",
            NetworkPolicy = new SandboxNetworkPolicy { DefaultAction = "Egress" },
            ResourceLimits = new SandboxResourceLimits
            {
                Cpu = "2000m",
                Memory = "4Gi",
                PidsLimit = 1024,
                StorageSize = "3G"
            }
        }, CancellationToken.None);

        Assert.Equal("cid-egress", id);
        Assert.True(networkCreated);
        Assert.NotNull(capturedCreateBody);
        using (var doc = JsonDocument.Parse(capturedCreateBody!))
        {
            var hostConfig = doc.RootElement.GetProperty("HostConfig");
            Assert.Equal("osb-cloud", hostConfig.GetProperty("NetworkMode").GetString());
            Assert.Equal("runsc", hostConfig.GetProperty("Runtime").GetString());
            Assert.Equal(1024, hostConfig.GetProperty("PidsLimit").GetInt64());
            Assert.Equal("3G", hostConfig.GetProperty("StorageOpt").GetProperty("size").GetString());
            Assert.Equal("unless-stopped", hostConfig.GetProperty("RestartPolicy").GetProperty("Name").GetString());
            Assert.Equal("mauraahv8e", doc.RootElement.GetProperty("Hostname").GetString());
            Assert.True(!hostConfig.TryGetProperty("PortBindings", out var pb) || pb.ValueKind == JsonValueKind.Null);
        }

        await runtime.StopAsync("osb-cloud-1", 15, CancellationToken.None);
        Assert.True(stopCalled);

        var inspected = await runtime.InspectAsync("osb-cloud-1", CancellationToken.None);
        Assert.NotNull(inspected);
        Assert.Equal(SandboxStateNames.Stopped, inspected!.State);

        await runtime.StartAsync("osb-cloud-1", CancellationToken.None);
        Assert.True(startCalled);

        await runtime.UpdateResourcesAsync("osb-cloud-1", new SandboxResourceLimits
        {
            Cpu = "4000m",
            Memory = "8Gi",
            PidsLimit = 2048
        }, CancellationToken.None);
        Assert.NotNull(capturedUpdateBody);
        using (var doc = JsonDocument.Parse(capturedUpdateBody!))
        {
            Assert.Equal(4_000_000_000L, doc.RootElement.GetProperty("NanoCpus").GetInt64());
            Assert.Equal(8L * 1024 * 1024 * 1024, doc.RootElement.GetProperty("Memory").GetInt64());
            Assert.Equal(8L * 1024 * 1024 * 1024, doc.RootElement.GetProperty("MemorySwap").GetInt64());
            Assert.Equal(2048, doc.RootElement.GetProperty("PidsLimit").GetInt64());
        }
    }

    [Fact]
    public async Task CreateAsync_MasksHostHardwarePaths_AndAppendsLxcfsBinds_WhenEnabled()
    {
        string? capturedCreateBody = null;
        using var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Post && path.Contains("/containers/create", StringComparison.Ordinal))
            {
                capturedCreateBody = await req.Content!.ReadAsStringAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("""{"Id":"cid-isolated"}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Post && path.Contains("/start", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var options = new DockerRuntimeOptions();
        options.Security.EnableLxcfs = true;
        options.Security.LxcfsRootPath = "/var/lib/lxcfs";
        options.Security.MaskHostHardwarePaths = true;

        using var client = new DockerEngineClient(handler);
        var runtime = new DockerSandboxRuntime(options, NullLogger<DockerSandboxRuntime>.Instance, client);

        var id = await runtime.CreateAsync(new SandboxRecord
        {
            Id = "sb-iso-1",
            ContainerName = "osb-iso-1",
            Image = "octopus-cloud-host:latest",
            NetworkPolicy = new SandboxNetworkPolicy { DefaultAction = "Deny" }
        }, CancellationToken.None);

        Assert.Equal("cid-isolated", id);
        Assert.NotNull(capturedCreateBody);
        using var doc = JsonDocument.Parse(capturedCreateBody!);
        var hostConfig = doc.RootElement.GetProperty("HostConfig");

        var binds = hostConfig.GetProperty("Binds").EnumerateArray().Select(static x => x.GetString()!).ToList();
        Assert.Contains("/var/lib/lxcfs/proc/cpuinfo:/proc/cpuinfo:ro", binds);
        Assert.Contains("/var/lib/lxcfs/proc/meminfo:/proc/meminfo:ro", binds);
        Assert.Contains("/var/lib/lxcfs/proc/stat:/proc/stat:ro", binds);
        Assert.Contains("/var/lib/lxcfs/proc/uptime:/proc/uptime:ro", binds);
        Assert.Contains("/var/lib/lxcfs/proc/loadavg:/proc/loadavg:ro", binds);
        Assert.Contains("/var/lib/lxcfs/sys/devices/system/cpu/online:/sys/devices/system/cpu/online:ro", binds);

        var mounts = hostConfig.GetProperty("Mounts").EnumerateArray().ToList();
        var targets = mounts.Select(static m => m.GetProperty("Target").GetString()!).ToList();
        Assert.Contains("/sys/devices/virtual/dmi", targets);
        Assert.Contains("/sys/devices/system/node", targets);
        Assert.Contains("/sys/bus/pci", targets);
        Assert.Contains("/sys/block", targets);
        Assert.Contains("/sys/firmware", targets);
        Assert.All(mounts, static m =>
        {
            Assert.Equal("tmpfs", m.GetProperty("Type").GetString());
            Assert.True(m.GetProperty("ReadOnly").GetBoolean());
        });
    }

    [Fact]
    public async Task CreateAsync_AppliesTieredQoS_OomScoreAdj_AndFreePoolZramSwap()
    {
        var capturedBodies = new List<string>();
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Post && path.StartsWith("/v1.43/containers/create", StringComparison.Ordinal))
            {
                capturedBodies.Add(await req.Content!.ReadAsStringAsync(ct));
                return JsonResponse(HttpStatusCode.Created, new { Id = $"cid-{capturedBodies.Count}" });
            }

            if (req.Method == HttpMethod.Post && path.EndsWith("/start", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            throw new InvalidOperationException($"Unexpected request: {req.Method} {path}");
        });

        var options = new DockerRuntimeOptions
        {
            QoS = new DockerQoSOptions
            {
                Enabled = true,
                FreePoolCpuShares = 256,
                PaidPoolCpuShares = 2048,
                FreePoolOomScoreAdj = 500,
                PaidPoolOomScoreAdj = 0,
                FreePoolMemoryReservationRatio = 0.25,
                FreePoolSwapMultiplier = 1.5
            }
        };

        using var client = new DockerEngineClient(handler);
        using var runtime = new DockerSandboxRuntime(options, NullLogger<DockerSandboxRuntime>.Instance, client);

        await runtime.CreateAsync(new SandboxRecord
        {
            Id = "sb-free",
            ContainerName = "osb-free",
            Image = "octopus-cloud-host:latest",
            ResourceLimits = new SandboxResourceLimits { Cpu = "2000m", Memory = "4Gi" },
            Metadata = new Dictionary<string, string> { ["pool"] = "free" },
            NetworkPolicy = new SandboxNetworkPolicy { DefaultAction = "Deny" }
        }, CancellationToken.None);

        await runtime.CreateAsync(new SandboxRecord
        {
            Id = "sb-paid",
            ContainerName = "osb-paid",
            Image = "octopus-cloud-host:latest",
            ResourceLimits = new SandboxResourceLimits { Cpu = "4000m", Memory = "8Gi" },
            Metadata = new Dictionary<string, string> { ["pool"] = "paid" },
            NetworkPolicy = new SandboxNetworkPolicy { DefaultAction = "Deny" }
        }, CancellationToken.None);

        Assert.Equal(2, capturedBodies.Count);

        using var freeDoc = JsonDocument.Parse(capturedBodies[0]);
        var freeHc = freeDoc.RootElement.GetProperty("HostConfig");
        Assert.Equal(256, freeHc.GetProperty("CpuShares").GetInt64());
        Assert.Equal(500, freeHc.GetProperty("OomScoreAdj").GetInt32());
        Assert.Equal(1024L * 1024L * 1024L, freeHc.GetProperty("MemoryReservation").GetInt64());
        Assert.Equal(6L * 1024L * 1024L * 1024L, freeHc.GetProperty("MemorySwap").GetInt64());

        using var paidDoc = JsonDocument.Parse(capturedBodies[1]);
        var paidHc = paidDoc.RootElement.GetProperty("HostConfig");
        Assert.Equal(2048, paidHc.GetProperty("CpuShares").GetInt64());
        Assert.Equal(0, paidHc.GetProperty("OomScoreAdj").GetInt32());
        Assert.Equal(JsonValueKind.Null, paidHc.GetProperty("MemoryReservation").ValueKind);
        Assert.Equal(8L * 1024L * 1024L * 1024L, paidHc.GetProperty("MemorySwap").GetInt64());
    }

    private sealed class FakeWebSocket(IEnumerable<string> incomingMessages) : WebSocket
    {
        private readonly Queue<string> _queue = new(incomingMessages);
        private WebSocketState _state = WebSocketState.Open;

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort() => _state = WebSocketState.Aborted;

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override void Dispose() => _state = WebSocketState.Closed;

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (_queue.Count == 0)
            {
                return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
            }

            var next = Encoding.UTF8.GetBytes(_queue.Dequeue());
            next.CopyTo(buffer.Array!, buffer.Offset);
            return Task.FromResult(new WebSocketReceiveResult(next.Length, WebSocketMessageType.Text, true));
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
}
