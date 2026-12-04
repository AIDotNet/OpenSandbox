using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenSandbox.Contracts;
using OpenSandbox.ControlPlane.Contracts;
using OpenSandbox.ControlPlane.Data;
using OpenSandbox.ControlPlane.Endpoints;
using OpenSandbox.ControlPlane.Middleware;
using OpenSandbox.ControlPlane.Options;
using OpenSandbox.ControlPlane.Services;
using Yarp.ReverseProxy.Forwarder;

namespace OpenSandbox.ControlPlane.Tests;

public sealed class ControlPlaneEndToEndTests
{
    private const string AdminKey = "osp_admin_test_key";

    [Fact]
    public async Task FullMultiTenantWorkflow_SchedulingTemplatesQuotasRbacAndSubdomainPreview()
    {
        var fakeGateway = new FakeNodeGateway();
        string? capturedPreviewForwardPath = null;
        string? capturedPreviewForwardToken = null;

        using var upstreamProxyHandler = new StubProxyMessageHandler((req, _) =>
        {
            capturedPreviewForwardPath = req.RequestUri!.PathAndQuery;
            capturedPreviewForwardToken = req.Headers.TryGetValues("OPEN-SANDBOX-API-KEY", out var vals)
                ? vals.FirstOrDefault()
                : null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<h1>Preview OK</h1>", Encoding.UTF8, "text/html")
            });
        });

        await using var harness = await TestControlPlaneHarness.CreateAsync(
            fakeGateway,
            upstreamProxyHandler,
            configureOptions: o =>
            {
                o.CpuOvercommitRatio = 1.0;
                o.MemoryOvercommitRatio = 1.0;
            });
        var client = harness.Client;

        // 1. Unauthenticated request -> 401
        var unauth = await client.GetAsync("/api/v1/nodes");
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        // 2. Register 2 nodes (standard + gvisor) as PlatformAdmin, verify ApiToken is never returned
        var nodeAResp = await SendJsonAsync(client, HttpMethod.Post, "/api/v1/nodes", AdminKey, new RegisterNodeRequest
        {
            Name = "node-standard",
            BaseUrl = "http://node-a.internal:5237",
            ApiToken = "node-a-secret-token",
            Region = "hk",
            Labels = new Dictionary<string, string> { ["runtime"] = "docker" },
            CapacityCpu = "4",
            CapacityMemory = "8Gi",
            MaxSandboxes = 10
        });
        Assert.Equal(HttpStatusCode.OK, nodeAResp.StatusCode);
        var nodeAJson = await nodeAResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("node-a-secret-token", nodeAJson, StringComparison.Ordinal);

        var nodeBResp = await SendJsonAsync(client, HttpMethod.Post, "/api/v1/nodes", AdminKey, new RegisterNodeRequest
        {
            Name = "node-gvisor",
            BaseUrl = "http://node-b.internal:5237",
            ApiToken = "node-b-secret-token",
            Region = "sg",
            Labels = new Dictionary<string, string> { ["runtime"] = "gvisor" },
            CapacityCpu = "4",
            CapacityMemory = "8Gi",
            MaxSandboxes = 10
        });
        Assert.Equal(HttpStatusCode.OK, nodeBResp.StatusCode);

        // 3. Create two tenants with strict quotas
        var tenantAlpha = await PostAndReadJsonAsync(client, "/api/v1/tenants", AdminKey, new CreateTenantRequest
        {
            Slug = "team-alpha",
            Name = "Team Alpha",
            MaxConcurrentSandboxes = 1,
            MaxTotalCpu = "1",
            MaxTotalMemory = "1Gi",
            MaxSandboxCpu = "1",
            MaxSandboxMemory = "1Gi"
        });
        var alphaId = tenantAlpha.GetProperty("id").GetGuid();

        var tenantBeta = await PostAndReadJsonAsync(client, "/api/v1/tenants", AdminKey, new CreateTenantRequest
        {
            Slug = "team-beta",
            Name = "Team Beta"
        });
        var betaId = tenantBeta.GetProperty("id").GetGuid();

        // Issue scoped API keys
        var alphaDevKeyDoc = await PostAndReadJsonAsync(client, $"/api/v1/tenants/{alphaId}/api-keys", AdminKey, new CreateApiKeyRequest
        {
            Name = "alpha-dev",
            Role = "Developer"
        });
        var alphaDevKey = alphaDevKeyDoc.GetProperty("apiKey").GetString()!;
        var alphaDevKeyId = alphaDevKeyDoc.GetProperty("id").GetGuid();

        var alphaViewerKey = (await PostAndReadJsonAsync(client, $"/api/v1/tenants/{alphaId}/api-keys", AdminKey, new CreateApiKeyRequest
        {
            Name = "alpha-viewer",
            Role = "Viewer"
        })).GetProperty("apiKey").GetString()!;

        var betaDevKey = (await PostAndReadJsonAsync(client, $"/api/v1/tenants/{betaId}/api-keys", AdminKey, new CreateApiKeyRequest
        {
            Name = "beta-dev",
            Role = "Developer"
        })).GetProperty("apiKey").GetString()!;

        // 4. Create generic global template targeting gvisor nodes with file injection + secret param
        var tpl = await PostAndReadJsonAsync(client, "/api/v1/templates", AdminKey, new CreateTemplateRequest
        {
            Slug = "vite-workspace",
            Name = "Vite Workspace"
        });
        var tplId = tpl.GetProperty("id").GetGuid();

        var verResp = await SendJsonAsync(client, HttpMethod.Post, $"/api/v1/templates/{tplId}/versions", AdminKey, new CreateTemplateVersionRequest
        {
            Version = "v1",
            Image = "node:22-alpine",
            DefaultCpu = "500m",
            DefaultMemory = "512Mi",
            NodeSelector = new Dictionary<string, string> { ["runtime"] = "gvisor" },
            Ports = [new TemplatePortSpec { Name = "vite", Port = 5173, Protocol = "http", PublicPreview = true }],
            Parameters =
            [
                new TemplateParameterSpec { Name = "APP_NAME", Required = true },
                new TemplateParameterSpec { Name = "API_SECRET", Required = true, IsSecret = true }
            ],
            EnvTemplates = new Dictionary<string, string> { ["VITE_APP_NAME"] = "{{APP_NAME}}" },
            FileTemplates =
            [
                new TemplateFileSpec { Path = "/workspace/.env.local", ContentTemplate = "APP={{APP_NAME}}\nSLUG={{INSTANCE_SLUG}}" }
            ]
        });
        Assert.Equal(HttpStatusCode.OK, verResp.StatusCode);

        // 5. Viewer cannot create instance -> 403
        var viewerCreate = await SendJsonAsync(client, HttpMethod.Post, "/api/v1/instances", alphaViewerKey, new CreateInstanceRequest
        {
            Name = "blocked",
            TemplateSlug = "vite-workspace",
            Parameters = new Dictionary<string, string> { ["APP_NAME"] = "x", ["API_SECRET"] = "y" }
        });
        Assert.Equal(HttpStatusCode.Forbidden, viewerCreate.StatusCode);

        // 6. Alpha Developer creates instance -> scheduled to node-gvisor, remote file written
        var inst = await PostAndReadJsonAsync(client, "/api/v1/instances", alphaDevKey, new CreateInstanceRequest
        {
            Name = "my-vite-app",
            Slug = "alpha-vite",
            TemplateSlug = "vite-workspace",
            Parameters = new Dictionary<string, string> { ["APP_NAME"] = "Portal", ["API_SECRET"] = "top-secret-99" }
        });
        var instanceId = inst.GetProperty("id").GetGuid();
        Assert.Equal("node-gvisor", inst.GetProperty("nodeName").GetString());
        Assert.Equal("alpha-vite", inst.GetProperty("slug").GetString());
        Assert.Single(fakeGateway.WrittenFiles);
        Assert.Equal("/workspace/.env.local", fakeGateway.WrittenFiles[0].Path);
        Assert.Equal("APP=Portal\nSLUG=alpha-vite", Encoding.UTF8.GetString(Convert.FromBase64String(fakeGateway.WrittenFiles[0].ContentBase64)));

        // 7. Quota exceeded when Alpha tries to create a 2nd concurrent sandbox -> 403 QuotaExceeded
        var quotaFail = await SendJsonAsync(client, HttpMethod.Post, "/api/v1/instances", alphaDevKey, new CreateInstanceRequest
        {
            Name = "second-app",
            Image = "nginx:alpine"
        });
        Assert.Equal(HttpStatusCode.Forbidden, quotaFail.StatusCode);
        var quotaBody = await quotaFail.Content.ReadAsStringAsync();
        Assert.Contains("QuotaExceeded", quotaBody, StringComparison.Ordinal);

        // 8. Cross-tenant isolation: Team Beta cannot access Team Alpha's instance -> 403
        var crossTenant = await SendAsync(client, HttpMethod.Get, $"/api/v1/instances/{instanceId}", betaDevKey);
        Assert.Equal(HttpStatusCode.Forbidden, crossTenant.StatusCode);

        // 9. Multi-node subdomain preview gateway routing
        var previewInfo = await GetJsonAsync(client, $"/api/v1/instances/{instanceId}/previews/5173", alphaDevKey);
        var previewUrl = previewInfo.GetProperty("url").GetString()!;
        Assert.StartsWith("https://5173-alpha-vite.sandbox.corp.internal/?ose=", previewUrl, StringComparison.Ordinal);

        // Unauthenticated subdomain request -> 401
        using var unauthSubReq = new HttpRequestMessage(HttpMethod.Get, "/assets/app.js");
        unauthSubReq.Headers.Host = "5173-alpha-vite.sandbox.corp.internal";
        var unauthSubResp = await client.SendAsync(unauthSubReq);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthSubResp.StatusCode);

        // Signed subdomain request -> forwarded to node-gvisor's /v1/sandboxes/{sbId}/proxy/5173/ with node-b's decrypted token!
        var parsedPreview = new Uri(previewUrl);
        using var signedSubReq = new HttpRequestMessage(HttpMethod.Get, parsedPreview.PathAndQuery);
        signedSubReq.Headers.Host = "5173-alpha-vite.sandbox.corp.internal";
        var signedSubResp = await client.SendAsync(signedSubReq);
        Assert.Equal(HttpStatusCode.OK, signedSubResp.StatusCode);
        Assert.Equal("<h1>Preview OK</h1>", await signedSubResp.Content.ReadAsStringAsync());
        Assert.Equal("/v1/sandboxes/sb-node-1/proxy/5173/", capturedPreviewForwardPath);
        Assert.Equal("node-b-secret-token", capturedPreviewForwardToken);

        // 10. Audit logs recorded creation & governance actions
        var auditLogs = await GetJsonAsync(client, "/api/v1/audit-logs?limit=20", AdminKey);
        var actions = auditLogs.EnumerateArray().Select(static x => x.GetProperty("action").GetString()).ToList();
        Assert.Contains("node.register", actions);
        Assert.Contains("instance.create", actions);

        // 11. Delete instance frees quota & evicts preview route -> 404
        var delResp = await SendAsync(client, HttpMethod.Delete, $"/api/v1/instances/{instanceId}", alphaDevKey);
        Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);

        using var evictedReq = new HttpRequestMessage(HttpMethod.Get, "/");
        evictedReq.Headers.Host = "5173-alpha-vite.sandbox.corp.internal";
        var evictedResp = await client.SendAsync(evictedReq);
        Assert.Equal(HttpStatusCode.NotFound, evictedResp.StatusCode);

        // 12. Revoking API key immediately blocks subsequent calls -> 401
        var revokeResp = await SendAsync(client, HttpMethod.Post, $"/api/v1/tenants/{alphaId}/api-keys/{alphaDevKeyId}/revoke", AdminKey);
        Assert.Equal(HttpStatusCode.OK, revokeResp.StatusCode);

        var afterRevoke = await SendAsync(client, HttpMethod.Get, "/api/v1/instances", alphaDevKey);
        Assert.Equal(HttpStatusCode.Unauthorized, afterRevoke.StatusCode);
    }

    [Fact]
    public async Task OidcJwtAuth_IdleAutoPause_AutoWakePreview_StreamingExec_AndPrometheusMetrics()
    {
        const string jwtSecret = "super-secret-oidc-signing-key-at-least-32-bytes!";
        var fakeGateway = new FakeNodeGateway();
        using var upstreamProxyHandler = new StubProxyMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("awake-ok", Encoding.UTF8, "text/plain")
            }));

        await using var harness = await TestControlPlaneHarness.CreateAsync(fakeGateway, upstreamProxyHandler, jwtSecret);
        var client = harness.Client;

        // Register healthy node & configure idle auto-pause on default tenant
        await PostAndReadJsonAsync(client, "/api/v1/nodes", AdminKey, new RegisterNodeRequest
        {
            Name = "node-oidc",
            BaseUrl = "http://node-oidc.internal:5237",
            ApiToken = "node-tok",
            Region = "hk"
        });

        var tenants = await GetJsonAsync(client, "/api/v1/tenants", AdminKey);
        var defaultTenantId = tenants[0].GetProperty("id").GetGuid();
        using var updateTenantResp = await SendJsonAsync(client, HttpMethod.Put, $"/api/v1/tenants/{defaultTenantId}", AdminKey, new UpdateTenantQuotaRequest
        {
            IdleAutoPauseMinutes = 5
        });
        Assert.Equal(HttpStatusCode.OK, updateTenantResp.StatusCode);

        // Mint an OIDC HS256 JWT for Developer in "default" tenant and create an instance via Bearer JWT!
        var jwt = MintJwt(jwtSecret, "alice@corp.internal", "Developer", "default");
        using var createReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/instances")
        {
            Content = JsonContent.Create(new CreateInstanceRequest
            {
                Name = "oidc-app",
                Slug = "oidc-app",
                Image = "nginx:alpine"
            })
        };
        createReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        var createResp = await client.SendAsync(createReq);
        Assert.Equal(HttpStatusCode.OK, createResp.StatusCode);
        var createdDoc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync()).RootElement;
        var instanceId = createdDoc.GetProperty("id").GetGuid();
        Assert.Equal("oidc:alice@corp.internal", createdDoc.GetProperty("createdBy").GetString());

        // Test SSE streaming exec passthrough via OIDC Bearer JWT
        using var sseReq = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/instances/{instanceId}/exec/stream")
        {
            Content = JsonContent.Create(new ExecuteCommandRequest { Command = "echo stream" })
        };
        sseReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        var sseResp = await client.SendAsync(sseReq);
        Assert.Equal(HttpStatusCode.OK, sseResp.StatusCode);
        var sseBody = await sseResp.Content.ReadAsStringAsync();
        Assert.Contains("event: stdout", sseBody, StringComparison.Ordinal);
        Assert.Contains("event: exit", sseBody, StringComparison.Ordinal);

        // Simulate 10 minutes of inactivity, run lifecycle sweep -> auto-paused!
        await harness.ForceLastActivityAsync(instanceId, DateTimeOffset.UtcNow.AddMinutes(-10));
        await harness.RunLifecycleSweepAsync();
        Assert.Equal(1, fakeGateway.PauseCount);

        var pausedView = await GetJsonAsync(client, $"/api/v1/instances/{instanceId}", AdminKey);
        Assert.Equal("Paused", pausedView.GetProperty("state").GetString());
        Assert.Equal("idle_auto_pause", pausedView.GetProperty("statusReason").GetString());

        // Incoming preview request auto-wakes the paused instance before forwarding!
        var previewInfo = await GetJsonAsync(client, $"/api/v1/instances/{instanceId}/previews/80", AdminKey);
        var previewUri = new Uri(previewInfo.GetProperty("url").GetString()!);
        using var wakeReq = new HttpRequestMessage(HttpMethod.Get, previewUri.PathAndQuery);
        wakeReq.Headers.Host = "80-oidc-app.sandbox.corp.internal";
        var wakeResp = await client.SendAsync(wakeReq);
        Assert.Equal(HttpStatusCode.OK, wakeResp.StatusCode);
        Assert.Equal("awake-ok", await wakeResp.Content.ReadAsStringAsync());
        Assert.Equal(1, fakeGateway.ResumeCount);

        // Prometheus /metrics reports node capacity and active instance
        var metricsResp = await client.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.OK, metricsResp.StatusCode);
        var metrics = await metricsResp.Content.ReadAsStringAsync();
        Assert.Contains("opensandbox_cp_nodes_total 1", metrics, StringComparison.Ordinal);
        Assert.Contains("opensandbox_cp_instances_total 1", metrics, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WarmPool_PreProvisionsSlots_ClaimsInstantlyWithoutColdCreate_AndSupportsSnapshotToTemplateVersion()
    {
        var fakeGateway = new FakeNodeGateway();
        using var upstreamProxyHandler = new StubProxyMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        await using var harness = await TestControlPlaneHarness.CreateAsync(
            fakeGateway,
            upstreamProxyHandler,
            configureOptions: o =>
            {
                o.CpuOvercommitRatio = 1.0;
                o.MemoryOvercommitRatio = 1.0;
            });
        var client = harness.Client;

        // Register node
        await PostAndReadJsonAsync(client, "/api/v1/nodes", AdminKey, new RegisterNodeRequest
        {
            Name = "node-warm",
            BaseUrl = "http://node-warm.internal:5237",
            ApiToken = "tok",
            Region = "hk",
            CapacityCpu = "8",
            CapacityMemory = "16Gi",
            MaxSandboxes = 20
        });

        var tenants = await GetJsonAsync(client, "/api/v1/tenants", AdminKey);
        var defaultTenantId = tenants[0].GetProperty("id").GetGuid();

        // Create Warm Pool of size 2 for the seeded "nginx-static-web" template
        var pool = await PostAndReadJsonAsync(client, "/api/v1/warm-pools", AdminKey, new CreateWarmPoolRequest
        {
            Name = "nginx-pool-hk",
            TemplateSlug = "nginx-static-web",
            DesiredSize = 2,
            Region = "hk"
        });
        var poolId = pool.GetProperty("id").GetGuid();
        Assert.Equal(2, pool.GetProperty("readyCount").GetInt32());
        Assert.Equal(2, fakeGateway.CreateCount);

        // Deploy instance from "nginx-static-web" -> claims a warm slot instantaneously (CreateCount stays 2!)
        var instance = await PostAndReadJsonAsync(client, "/api/v1/instances", AdminKey, new CreateInstanceRequest
        {
            TenantId = defaultTenantId,
            Name = "instant-web",
            Slug = "instant-web",
            TemplateSlug = "nginx-static-web",
            PreferredRegion = "hk"
        });
        var instanceId = instance.GetProperty("id").GetGuid();
        Assert.Equal(2, fakeGateway.CreateCount);
        Assert.Equal("warm_pool_claimed", instance.GetProperty("statusReason").GetString());
        Assert.Single(fakeGateway.WrittenFiles);

        // Reconcile replenishes pool back to 2 (CreateCount becomes 3)
        using var reconcileResp = await SendAsync(client, HttpMethod.Post, $"/api/v1/warm-pools/{poolId}/reconcile", AdminKey);
        Assert.Equal(HttpStatusCode.OK, reconcileResp.StatusCode);
        var replenished = JsonDocument.Parse(await reconcileResp.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(2, replenished.GetProperty("readyCount").GetInt32());
        Assert.Equal(3, fakeGateway.CreateCount);

        // Snapshot instance and save directly as a new template version!
        var snap = await PostAndReadJsonAsync(client, $"/api/v1/instances/{instanceId}/snapshot", AdminKey, new CreateInstanceSnapshotRequest
        {
            Repository = "corp/nginx-custom",
            Tag = "v2",
            SaveAsTemplateVersion = true,
            NewTemplateVersion = "v2-snap"
        });
        Assert.Equal("corp/nginx-custom:v2", snap.GetProperty("imageUri").GetString());
        Assert.True(snap.GetProperty("templateVersionId").ValueKind == JsonValueKind.String);

        // Delete pool drains its 2 remaining slots
        var delPoolResp = await SendAsync(client, HttpMethod.Delete, $"/api/v1/warm-pools/{poolId}", AdminKey);
        Assert.Equal(HttpStatusCode.NoContent, delPoolResp.StatusCode);
        Assert.Equal(2, fakeGateway.DeleteCount);
    }

    [Fact]
    public async Task HibernationStopReleasesComputeCapacityAndStartEnforcesNodeCapacity()
    {
        var fakeGateway = new FakeNodeGateway();
        using var upstreamProxyHandler = new StubProxyMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") }));
        await using var harness = await TestControlPlaneHarness.CreateAsync(
            fakeGateway,
            upstreamProxyHandler,
            configureOptions: o =>
            {
                o.CpuOvercommitRatio = 1.0;
                o.MemoryOvercommitRatio = 1.0;
            });
        var client = harness.Client;

        // Register a tight free-pool node that holds exactly 1x 2c4g machine (2000m / 4096Mi).
        var node = await PostAndReadJsonAsync(client, "/api/v1/nodes", AdminKey, new RegisterNodeRequest
        {
            Name = "free-node-1",
            BaseUrl = "http://free-node-1.internal:5237",
            ApiToken = "tok-free",
            Region = "hk",
            Labels = new Dictionary<string, string> { ["pool"] = "free" },
            CapacityCpu = "2000m",
            CapacityMemory = "4096Mi",
            MaxSandboxes = 5
        });
        var nodeId = node.GetProperty("id").GetGuid();

        var tenant = await PostAndReadJsonAsync(client, "/api/v1/tenants", AdminKey, new CreateTenantRequest
        {
            Slug = "cloud-free",
            Name = "Cloud Free",
            MaxConcurrentSandboxes = 2,
            MaxTotalCpu = "4000m",
            MaxTotalMemory = "8192Mi",
            MaxSandboxCpu = "4000m",
            MaxSandboxMemory = "8192Mi",
            AllowNeverExpires = true
        });
        var tenantId = tenant.GetProperty("id").GetGuid();

        // 1. Create first 2c4g instance -> fills node capacity completely.
        var first = await PostAndReadJsonAsync(client, "/api/v1/instances", AdminKey, new CreateInstanceRequest
        {
            TenantId = tenantId,
            Name = "cloud-a",
            Image = "octopus-cloud-host:dev",
            Cpu = "2000m",
            Memory = "4096Mi",
            NeverExpires = true,
            NodeSelector = new Dictionary<string, string> { ["pool"] = "free" }
        });
        var firstId = first.GetProperty("id").GetGuid();

        // 2. Stop (hibernate) first instance -> state becomes Stopped and node compute drops to 0.
        var stoppedFirst = await PostAndReadJsonAsync(client, $"/api/v1/instances/{firstId}/stop", AdminKey, new { });
        Assert.Equal("Stopped", stoppedFirst.GetProperty("state").GetString());
        Assert.Equal(1, fakeGateway.StopCount);

        var nodesAfterStop = await GetJsonAsync(client, "/api/v1/nodes", AdminKey);
        var nodeSnapshot = nodesAfterStop.EnumerateArray().Single(n => n.GetProperty("id").GetGuid() == nodeId);
        Assert.Equal("0m", nodeSnapshot.GetProperty("allocatedCpu").GetString());
        Assert.Equal("0Gi", nodeSnapshot.GetProperty("allocatedMemory").GetString());
        Assert.Equal(0, nodeSnapshot.GetProperty("activeSandboxes").GetInt32());

        // 3. Create second 2c4g instance on the same node -> succeeds because stopped instance released compute!
        var second = await PostAndReadJsonAsync(client, "/api/v1/instances", AdminKey, new CreateInstanceRequest
        {
            TenantId = tenantId,
            Name = "cloud-b",
            Image = "octopus-cloud-host:dev",
            Cpu = "2000m",
            Memory = "4096Mi",
            NeverExpires = true,
            NodeSelector = new Dictionary<string, string> { ["pool"] = "free" }
        });
        var secondId = second.GetProperty("id").GetGuid();

        // 4. Attempting to wake first while second occupies the node must return 409 Conflict (InsufficientNodeCapacity).
        using var wakeBlocked = await SendAsync(client, HttpMethod.Post, $"/api/v1/instances/{firstId}/start", AdminKey);
        Assert.Equal(HttpStatusCode.Conflict, wakeBlocked.StatusCode);
        var blockedText = await wakeBlocked.Content.ReadAsStringAsync();
        Assert.Contains("InsufficientNodeCapacity", blockedText, StringComparison.Ordinal);

        // 5. Stop second, then wake first -> succeeds and re-reserves capacity.
        await PostAndReadJsonAsync(client, $"/api/v1/instances/{secondId}/stop", AdminKey, new { });
        var wokeFirst = await PostAndReadJsonAsync(client, $"/api/v1/instances/{firstId}/start", AdminKey, new { });
        Assert.Equal("Running", wokeFirst.GetProperty("state").GetString());
        Assert.Equal(1, fakeGateway.StartCount);

        // 6. Online resource update within node & tenant capacity updates instance and node ledger.
        using var resizeResp = await SendJsonAsync(client, HttpMethod.Patch, $"/api/v1/instances/{firstId}/resources", AdminKey, new UpdateInstanceResourcesRequest
        {
            Cpu = "1000m",
            Memory = "2048Mi"
        });
        Assert.Equal(HttpStatusCode.OK, resizeResp.StatusCode);
        Assert.Equal(1, fakeGateway.UpdateResourcesCount);

        var nodesAfterResize = await GetJsonAsync(client, "/api/v1/nodes", AdminKey);
        var resizedNode = nodesAfterResize.EnumerateArray().Single(n => n.GetProperty("id").GetGuid() == nodeId);
        Assert.Equal("1000m", resizedNode.GetProperty("allocatedCpu").GetString());
        Assert.Equal("2Gi", resizedNode.GetProperty("allocatedMemory").GetString());
    }

    private static string MintJwt(string secret, string username, string role, string tenantSlug)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer: "https://sso.corp.internal",
            audience: "opensandbox-cp",
            claims:
            [
                new Claim("preferred_username", username),
                new Claim("role", role),
                new Claim("tenant", tenantSlug)
            ],
            expires: DateTime.UtcNow.AddMinutes(30),
            signingCredentials: creds);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, string apiKey)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Add("OPEN-SANDBOX-API-KEY", apiKey);
        return client.SendAsync(req);
    }

    private static Task<HttpResponseMessage> SendJsonAsync(HttpClient client, HttpMethod method, string path, string apiKey, object body)
    {
        var req = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        req.Headers.Add("OPEN-SANDBOX-API-KEY", apiKey);
        return client.SendAsync(req);
    }

    [Fact]
    public async Task FreePool_HibernateToS3_AndCrossNodeColdWake_WhenOriginalNodeFull()
    {
        var fakeGateway = new FakeNodeGateway();
        using var proxyHandler = new StubProxyMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var masterKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

        await using var harness = await TestControlPlaneHarness.CreateAsync(
            fakeGateway,
            proxyHandler,
            configureOptions: o =>
            {
                o.S3.Enabled = true;
                o.S3.Endpoint = "http://s3.internal:9000";
                o.S3.Bucket = "octopus-cloud";
                o.S3.Region = "ap-east-1";
                o.S3.AccessKeyId = "ak";
                o.S3.SecretAccessKey = "sk";
                o.S3.MasterEncryptionKeyBase64 = masterKey;
                o.S3.HibernateToS3Pools = ["free"];
            });
        var client = harness.Client;

        var node1 = await PostAndReadJsonAsync(client, "/api/v1/nodes", AdminKey, new RegisterNodeRequest
        {
            Name = "node-free-1",
            BaseUrl = "http://free-1.internal:5237",
            ApiToken = "tok-1",
            Region = "hk",
            Labels = new Dictionary<string, string> { ["pool"] = "free" },
            CapacityCpu = "2",
            CapacityMemory = "4Gi",
            MaxSandboxes = 1
        });
        var node1Id = node1.GetProperty("id").GetGuid();

        var node2 = await PostAndReadJsonAsync(client, "/api/v1/nodes", AdminKey, new RegisterNodeRequest
        {
            Name = "node-free-2",
            BaseUrl = "http://free-2.internal:5237",
            ApiToken = "tok-2",
            Region = "hk",
            Labels = new Dictionary<string, string> { ["pool"] = "free" },
            CapacityCpu = "2",
            CapacityMemory = "4Gi",
            MaxSandboxes = 1
        });
        var node2Id = node2.GetProperty("id").GetGuid();

        var tenant = await PostAndReadJsonAsync(client, "/api/v1/tenants", AdminKey, new CreateTenantRequest
        {
            Slug = "cloud-free",
            Name = "Cloud Free",
            MaxConcurrentSandboxes = 4,
            MaxTotalCpu = "8",
            MaxTotalMemory = "16Gi",
            MaxSandboxCpu = "4",
            MaxSandboxMemory = "8Gi",
            AllowNeverExpires = true
        });
        var tenantId = tenant.GetProperty("id").GetGuid();
        var devKey = (await PostAndReadJsonAsync(client, $"/api/v1/tenants/{tenantId}/api-keys", AdminKey, new CreateApiKeyRequest
        {
            Name = "cloud-svc",
            Role = "Developer"
        })).GetProperty("apiKey").GetString()!;

        // 1. Create instance A on node-free-1 with managed volume and runtime security limits
        var instA = await PostAndReadJsonAsync(client, "/api/v1/instances", devKey, new CreateInstanceRequest
        {
            Name = "octo-user-a",
            Slug = "octo-user-a",
            Image = "octopus-cloud-host:latest",
            Cpu = "2000m",
            Memory = "4Gi",
            PidsLimit = 512,
            StorageSize = "4G",
            Runtime = "runsc",
            RestartPolicy = "no",
            Pool = "free",
            ManagedVolumeSizeGb = 20,
            ManagedVolumeMountPath = "/home/octo",
            ManagedVolumeName = "octo-home-a",
            NeverExpires = true,
            NetworkPolicyAction = "Egress",
            NodeSelector = new Dictionary<string, string> { ["pool"] = "free" },
            PreferredNodeId = node1Id,
            Env = new Dictionary<string, string> { ["OCTOPUS_MACHINE_ID"] = "m-a" }
        });
        var instAId = instA.GetProperty("id").GetGuid();
        Assert.Equal(node1Id, instA.GetProperty("nodeId").GetGuid());
        Assert.Equal("octo-home-a", instA.GetProperty("volume").GetProperty("volumeName").GetString());

        var firstCreate = fakeGateway.CreatedRequests[0].Request;
        Assert.Equal("runsc", firstCreate.Runtime);
        Assert.Equal("no", firstCreate.RestartPolicy);
        Assert.Equal(512, firstCreate.ResourceLimits!.PidsLimit);
        Assert.Equal("4G", firstCreate.ResourceLimits.StorageSize);
        Assert.Single(firstCreate.Volumes!);
        Assert.Equal("octo-home-a", firstCreate.Volumes![0].Managed!.Name);

        // 2. Stop instance A -> pushes encrypted volume generation 1 to S3 & releases lease and compute
        var stoppedA = await PostAndReadJsonAsync(client, $"/api/v1/instances/{instAId}/stop", devKey, new { });
        Assert.Equal("Stopped", stoppedA.GetProperty("state").GetString());
        Assert.Equal(1, stoppedA.GetProperty("volume").GetProperty("generation").GetInt64());
        Assert.Equal(1, stoppedA.GetProperty("volume").GetProperty("syncedGeneration").GetInt64());
        Assert.Equal(JsonValueKind.Null, stoppedA.GetProperty("volume").GetProperty("leaseNodeId").ValueKind);
        Assert.Equal("Cached", stoppedA.GetProperty("volume").GetProperty("state").GetString());
        Assert.Single(fakeGateway.PushS3Calls);
        Assert.Equal("http://free-1.internal:5237", fakeGateway.PushS3Calls[0].BaseUrl);
        Assert.Equal("octo-home-a", fakeGateway.PushS3Calls[0].VolumeId);
        Assert.False(string.IsNullOrWhiteSpace(fakeGateway.PushS3Calls[0].Request.EncryptionKeyBase64));

        // 3. Occupy node-free-1 with another sandbox B
        _ = await PostAndReadJsonAsync(client, "/api/v1/instances", devKey, new CreateInstanceRequest
        {
            Name = "octo-user-b",
            Slug = "octo-user-b",
            Image = "octopus-cloud-host:latest",
            Cpu = "2000m",
            Memory = "4Gi",
            Pool = "free",
            NeverExpires = true,
            NodeSelector = new Dictionary<string, string> { ["pool"] = "free" },
            PreferredNodeId = node1Id
        });

        // 4. Start instance A -> node-free-1 is full, so ControlPlane automatically cold-wakes A onto node-free-2 from S3!
        var wokenA = await PostAndReadJsonAsync(client, $"/api/v1/instances/{instAId}/start", devKey, new { });
        Assert.Equal("Running", wokenA.GetProperty("state").GetString());
        Assert.Equal("cold_woken_from_s3", wokenA.GetProperty("statusReason").GetString());
        Assert.Equal(node2Id, wokenA.GetProperty("nodeId").GetGuid());
        Assert.Equal("node-free-2", wokenA.GetProperty("nodeName").GetString());
        Assert.Equal(node2Id, wokenA.GetProperty("volume").GetProperty("leaseNodeId").GetGuid());
        Assert.Equal("Attached", wokenA.GetProperty("volume").GetProperty("state").GetString());

        Assert.Single(fakeGateway.PullS3Calls);
        Assert.Equal("http://free-2.internal:5237", fakeGateway.PullS3Calls[0].BaseUrl);
        Assert.Equal(1, fakeGateway.PullS3Calls[0].Request.ExpectedGeneration);
        Assert.Equal(fakeGateway.PushS3Calls[0].Request.EncryptionKeyBase64, fakeGateway.PullS3Calls[0].Request.EncryptionKeyBase64);

        var coldWakeCreate = fakeGateway.CreatedRequests[^1];
        Assert.Equal("http://free-2.internal:5237", coldWakeCreate.BaseUrl);
        Assert.Equal("m-a", coldWakeCreate.Request.Env!["OCTOPUS_MACHINE_ID"]);
        Assert.Equal("runsc", coldWakeCreate.Request.Runtime);
        Assert.Equal(1, fakeGateway.DeleteCount); // old stopped container cleaned on node-free-1
    }

    [Fact]
    public async Task Reset_RecreatesContainerOnSameNode_KeepsVolume_AndRestoreAdoptsSnapshotGeneration()
    {
        var fakeGateway = new FakeNodeGateway();
        using var proxyHandler = new StubProxyMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var masterKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

        await using var harness = await TestControlPlaneHarness.CreateAsync(
            fakeGateway,
            proxyHandler,
            configureOptions: o =>
            {
                o.S3.Enabled = true;
                o.S3.Endpoint = "http://s3.internal:9000";
                o.S3.Bucket = "octopus-cloud";
                o.S3.AccessKeyId = "ak";
                o.S3.SecretAccessKey = "sk";
                o.S3.MasterEncryptionKeyBase64 = masterKey;
                o.S3.HibernateToS3Pools = ["free"];
            });
        var client = harness.Client;

        var node1 = await PostAndReadJsonAsync(client, "/api/v1/nodes", AdminKey, new RegisterNodeRequest
        {
            Name = "node-free-1",
            BaseUrl = "http://free-1.internal:5237",
            ApiToken = "tok-1",
            Region = "hk",
            Labels = new Dictionary<string, string> { ["pool"] = "free" },
            CapacityCpu = "4",
            CapacityMemory = "8Gi",
            MaxSandboxes = 2
        });
        var node1Id = node1.GetProperty("id").GetGuid();
        _ = await PostAndReadJsonAsync(client, "/api/v1/nodes", AdminKey, new RegisterNodeRequest
        {
            Name = "node-free-2",
            BaseUrl = "http://free-2.internal:5237",
            ApiToken = "tok-2",
            Region = "hk",
            Labels = new Dictionary<string, string> { ["pool"] = "free" },
            CapacityCpu = "4",
            CapacityMemory = "8Gi",
            MaxSandboxes = 2
        });

        var tenant = await PostAndReadJsonAsync(client, "/api/v1/tenants", AdminKey, new CreateTenantRequest
        {
            Slug = "cloud-reset",
            Name = "Cloud Reset",
            MaxConcurrentSandboxes = 4,
            MaxTotalCpu = "8",
            MaxTotalMemory = "16Gi",
            MaxSandboxCpu = "4",
            MaxSandboxMemory = "8Gi",
            AllowNeverExpires = true
        });
        var tenantId = tenant.GetProperty("id").GetGuid();
        var devKey = (await PostAndReadJsonAsync(client, $"/api/v1/tenants/{tenantId}/api-keys", AdminKey, new CreateApiKeyRequest
        {
            Name = "cloud-svc",
            Role = "Developer"
        })).GetProperty("apiKey").GetString()!;

        var created = await PostAndReadJsonAsync(client, "/api/v1/instances", devKey, new CreateInstanceRequest
        {
            Name = "octo-reset",
            Slug = "octo-reset",
            Image = "octopus-cloud-host:v1",
            Cpu = "2000m",
            Memory = "4Gi",
            Pool = "free",
            ManagedVolumeSizeGb = 20,
            ManagedVolumeMountPath = "/home/octo",
            ManagedVolumeName = "octo-home-reset",
            NeverExpires = true,
            NodeSelector = new Dictionary<string, string> { ["pool"] = "free" },
            PreferredNodeId = node1Id,
            Env = new Dictionary<string, string> { ["OCTOPUS_MACHINE_ID"] = "m-r", ["OCTOPUS_ENROLL_TOKEN"] = "old" }
        });
        var instanceId = created.GetProperty("id").GetGuid();
        var firstSandbox = created.GetProperty("sandboxId").GetString();

        // Hibernate once so the volume has an S3 generation.
        _ = await PostAndReadJsonAsync(client, $"/api/v1/instances/{instanceId}/stop", devKey, new { });

        // Reset with a new image and a fresh enrollment token: same node, same volume, no volume deletion.
        var reset = await PostAndReadJsonAsync(client, $"/api/v1/instances/{instanceId}/reset", devKey, new ResetInstanceRequest
        {
            Image = "octopus-cloud-host:v2",
            EnvOverrides = new Dictionary<string, string> { ["OCTOPUS_ENROLL_TOKEN"] = "new" }
        });
        Assert.Equal("Running", reset.GetProperty("state").GetString());
        Assert.Equal("reset", reset.GetProperty("statusReason").GetString());
        Assert.Equal(node1Id, reset.GetProperty("nodeId").GetGuid());
        Assert.NotEqual(firstSandbox, reset.GetProperty("sandboxId").GetString());
        Assert.Equal("octo-home-reset", reset.GetProperty("volume").GetProperty("volumeName").GetString());
        Assert.Equal(1, reset.GetProperty("volume").GetProperty("generation").GetInt64());
        Assert.Empty(fakeGateway.DeletedVolumes);
        Assert.Empty(fakeGateway.PullS3Calls);

        var recreate = fakeGateway.CreatedRequests[^1];
        Assert.Equal("http://free-1.internal:5237", recreate.BaseUrl);
        Assert.Equal("octopus-cloud-host:v2", recreate.Request.Image!.Uri);
        Assert.Equal("octo-home-reset", Assert.Single(recreate.Request.Volumes!).Managed!.Name);
        Assert.Equal("new", recreate.Request.Env!["OCTOPUS_ENROLL_TOKEN"]);
        Assert.Equal("m-r", recreate.Request.Env!["OCTOPUS_MACHINE_ID"]);

        // Resetting a running instance must not double-count its allocation.
        _ = await PostAndReadJsonAsync(client, $"/api/v1/instances/{instanceId}/reset", devKey, new { });
        var nodes = await GetJsonAsync(client, "/api/v1/nodes", AdminKey);
        var node1View = nodes.EnumerateArray().Single(n => n.GetProperty("id").GetGuid() == node1Id);
        Assert.Equal(1, node1View.GetProperty("activeSandboxes").GetInt32());

        // Starting an ALREADY-RUNNING instance with EnvOverrides (for example re-enrolling a signed-out host)
        // must recreate the container in-place with the new env vars, keep the volume, and not double-count capacity.
        var beforeEnvStartSandbox = (await GetJsonAsync(client, $"/api/v1/instances/{instanceId}", devKey)).GetProperty("sandboxId").GetString();
        var envRestarted = await PostAndReadJsonAsync(client, $"/api/v1/instances/{instanceId}/start", devKey, new StartInstanceRequest
        {
            EnvOverrides = new Dictionary<string, string> { ["OCTOPUS_ENROLL_TOKEN"] = "re-enrolled-while-running" }
        });
        Assert.Equal("Running", envRestarted.GetProperty("state").GetString());
        Assert.Equal("started_with_env_overrides", envRestarted.GetProperty("statusReason").GetString());
        Assert.NotEqual(beforeEnvStartSandbox, envRestarted.GetProperty("sandboxId").GetString());
        Assert.Equal("octo-home-reset", envRestarted.GetProperty("volume").GetProperty("volumeName").GetString());
        Assert.Empty(fakeGateway.DeletedVolumes);
        var envRecreate = fakeGateway.CreatedRequests[^1];
        Assert.Equal("re-enrolled-while-running", envRecreate.Request.Env!["OCTOPUS_ENROLL_TOKEN"]);
        Assert.Equal("m-r", envRecreate.Request.Env!["OCTOPUS_MACHINE_ID"]);
        var nodesAfterEnvStart = await GetJsonAsync(client, "/api/v1/nodes", AdminKey);
        var node1AfterEnvStart = nodesAfterEnvStart.EnumerateArray().Single(n => n.GetProperty("id").GetGuid() == node1Id);
        Assert.Equal(1, node1AfterEnvStart.GetProperty("activeSandboxes").GetInt32());
        Assert.Equal("2000m", node1AfterEnvStart.GetProperty("allocatedCpu").GetString());
        Assert.Equal("4Gi", node1AfterEnvStart.GetProperty("allocatedMemory").GetString());

        // Operator restore of an older snapshot generation.
        var restored = await PostAndReadJsonAsync(client, $"/api/v1/instances/{instanceId}/volume/restore", devKey, new RestoreVolumeRequest { Generation = 7 });
        Assert.Equal("volume_restored", restored.GetProperty("statusReason").GetString());
        Assert.Equal(7, restored.GetProperty("volume").GetProperty("generation").GetInt64());
        var pull = Assert.Single(fakeGateway.PullS3Calls);
        Assert.Equal("octo-home-reset", pull.VolumeId);
        Assert.Equal(7, pull.Request.ExpectedGeneration);

        // A fresh volume row over surviving local data adopts the node's generation instead of failing the push.
        fakeGateway.LocalVolumeGeneration = 39;
        var other = await PostAndReadJsonAsync(client, "/api/v1/instances", devKey, new CreateInstanceRequest
        {
            Name = "octo-adopt",
            Slug = "octo-adopt",
            Image = "octopus-cloud-host:v1",
            Cpu = "1000m",
            Memory = "1Gi",
            Pool = "free",
            ManagedVolumeSizeGb = 20,
            ManagedVolumeMountPath = "/home/octo",
            ManagedVolumeName = "octo-home-adopt",
            NeverExpires = true,
            NodeSelector = new Dictionary<string, string> { ["pool"] = "free" }
        });
        var stopped = await PostAndReadJsonAsync(client, $"/api/v1/instances/{other.GetProperty("id").GetGuid()}/stop", devKey, new { });
        Assert.Equal(40, stopped.GetProperty("volume").GetProperty("generation").GetInt64());
        Assert.Equal(39, fakeGateway.PushS3Calls[^1].Request.ExpectedGeneration);
    }

    [Fact]
    public async Task PaidPool_UnhealthyNode_RefusesAutomaticSnapshotFallback_UnlessExplicitlyAllowed()
    {
        var fakeGateway = new FakeNodeGateway();
        using var proxyHandler = new StubProxyMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        await using var harness = await TestControlPlaneHarness.CreateAsync(
            fakeGateway,
            proxyHandler,
            configureOptions: o =>
            {
                o.S3.Enabled = true;
                o.S3.Endpoint = "http://s3.internal:9000";
                o.S3.Bucket = "octopus-cloud";
                o.S3.AccessKeyId = "ak";
                o.S3.SecretAccessKey = "sk";
                o.S3.HibernateToS3Pools = ["free", "paid"];
            });
        var client = harness.Client;

        var node1 = await PostAndReadJsonAsync(client, "/api/v1/nodes", AdminKey, new RegisterNodeRequest
        {
            Name = "node-paid-1",
            BaseUrl = "http://paid-1.internal:5237",
            ApiToken = "tok-1",
            Region = "hk",
            Labels = new Dictionary<string, string> { ["pool"] = "paid" },
            CapacityCpu = "8",
            CapacityMemory = "16Gi",
            MaxSandboxes = 4
        });
        var node1Id = node1.GetProperty("id").GetGuid();

        var node2 = await PostAndReadJsonAsync(client, "/api/v1/nodes", AdminKey, new RegisterNodeRequest
        {
            Name = "node-paid-2",
            BaseUrl = "http://paid-2.internal:5237",
            ApiToken = "tok-2",
            Region = "hk",
            Labels = new Dictionary<string, string> { ["pool"] = "paid" },
            CapacityCpu = "8",
            CapacityMemory = "16Gi",
            MaxSandboxes = 4
        });
        var node2Id = node2.GetProperty("id").GetGuid();

        var tenant = await PostAndReadJsonAsync(client, "/api/v1/tenants", AdminKey, new CreateTenantRequest
        {
            Slug = "cloud-paid",
            Name = "Cloud Paid",
            AllowNeverExpires = true
        });
        var tenantId = tenant.GetProperty("id").GetGuid();
        var devKey = (await PostAndReadJsonAsync(client, $"/api/v1/tenants/{tenantId}/api-keys", AdminKey, new CreateApiKeyRequest
        {
            Name = "paid-svc",
            Role = "Developer"
        })).GetProperty("apiKey").GetString()!;

        var inst = await PostAndReadJsonAsync(client, "/api/v1/instances", devKey, new CreateInstanceRequest
        {
            Name = "octo-pro-1",
            Slug = "octo-pro-1",
            Image = "octopus-cloud-host:latest",
            Cpu = "4000m",
            Memory = "8Gi",
            Pool = "paid",
            ManagedVolumeSizeGb = 50,
            ManagedVolumeMountPath = "/home/octo",
            NeverExpires = true,
            NodeSelector = new Dictionary<string, string> { ["pool"] = "paid" },
            PreferredNodeId = node1Id
        });
        var instId = inst.GetProperty("id").GetGuid();

        // Stop so an S3 snapshot exists, then simulate node-paid-1 going Unhealthy
        _ = await PostAndReadJsonAsync(client, $"/api/v1/instances/{instId}/stop", devKey, new { });
        await harness.SetNodeHealthAsync(node1Id, Domain.NodeHealthStatus.Unhealthy);

        // Default start must refuse automatic fallback to S3 snapshot -> 409 NodeUnavailable
        using var blockedResp = await SendJsonAsync(client, HttpMethod.Post, $"/api/v1/instances/{instId}/start", devKey, new { });
        Assert.Equal(HttpStatusCode.Conflict, blockedResp.StatusCode);
        var blockedBody = await blockedResp.Content.ReadAsStringAsync();
        Assert.Contains("NodeUnavailable", blockedBody, StringComparison.Ordinal);
        Assert.Empty(fakeGateway.PullS3Calls);

        // Explicit opt-in allowFallbackSnapshot=true recovers onto node-paid-2
        var recovered = await PostAndReadJsonAsync(client, $"/api/v1/instances/{instId}/start", devKey, new StartInstanceRequest
        {
            AllowFallbackSnapshot = true
        });
        Assert.Equal("Running", recovered.GetProperty("state").GetString());
        Assert.Equal(node2Id, recovered.GetProperty("nodeId").GetGuid());
        Assert.Single(fakeGateway.PullS3Calls);
    }

    [Fact]
    public async Task FreePool_LruEvictsOldestCachedVolume_AndRehydratesFromS3WithPersistedThrottle()
    {
        var fakeGateway = new FakeNodeGateway();
        using var proxyHandler = new StubProxyMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        await using var harness = await TestControlPlaneHarness.CreateAsync(
            fakeGateway,
            proxyHandler,
            configureOptions: o =>
            {
                o.S3.Enabled = true;
                o.S3.Endpoint = "http://s3.internal:9000";
                o.S3.Bucket = "octopus-cloud";
                o.S3.AccessKeyId = "ak";
                o.S3.SecretAccessKey = "sk";
                o.S3.HibernateToS3Pools = ["free"];
                o.VolumeEviction.Enabled = true;
                o.VolumeEviction.MaxCachedVolumesPerNode = 1;
                o.VolumeEviction.MaxCachedVolumeAgeMinutes = 0;
            });
        var client = harness.Client;

        var node1 = await PostAndReadJsonAsync(client, "/api/v1/nodes", AdminKey, new RegisterNodeRequest
        {
            Name = "node-lru-1",
            BaseUrl = "http://lru-1.internal:5237",
            ApiToken = "tok-1",
            Region = "hk",
            Labels = new Dictionary<string, string> { ["pool"] = "free" },
            CapacityCpu = "8",
            CapacityMemory = "16Gi",
            MaxSandboxes = 4
        });
        var node1Id = node1.GetProperty("id").GetGuid();

        var tenant = await PostAndReadJsonAsync(client, "/api/v1/tenants", AdminKey, new CreateTenantRequest
        {
            Slug = "lru-tenant",
            Name = "LRU Tenant",
            AllowNeverExpires = true
        });
        var tenantId = tenant.GetProperty("id").GetGuid();
        var devKey = (await PostAndReadJsonAsync(client, $"/api/v1/tenants/{tenantId}/api-keys", AdminKey, new CreateApiKeyRequest
        {
            Name = "lru-dev",
            Role = "Developer"
        })).GetProperty("apiKey").GetString()!;

        // 1. Create two free instances on node-lru-1 with managed volumes
        var inst1 = await PostAndReadJsonAsync(client, "/api/v1/instances", devKey, new CreateInstanceRequest
        {
            Name = "octo-old",
            Slug = "octo-old",
            Image = "octopus-cloud-host:latest",
            Cpu = "2000m",
            Memory = "4Gi",
            Pool = "free",
            ManagedVolumeSizeGb = 20,
            ManagedVolumeMountPath = "/home/octo",
            ManagedVolumeName = "vol-old",
            NeverExpires = true,
            NodeSelector = new Dictionary<string, string> { ["pool"] = "free" },
            PreferredNodeId = node1Id
        });
        var inst1Id = inst1.GetProperty("id").GetGuid();

        // Throttle inst1 to 2 Mbps while running
        var throttled = await PostAndReadJsonAsync(client, $"/api/v1/instances/{inst1Id}/throttle", devKey, new ThrottleInstanceRequest
        {
            BandwidthMbps = 2
        });
        Assert.Equal(2, throttled.GetProperty("throttledMbps").GetInt32());
        Assert.Single(fakeGateway.ThrottleCalls);
        Assert.Equal(2, fakeGateway.ThrottleCalls[0].BandwidthMbps);

        var inst2 = await PostAndReadJsonAsync(client, "/api/v1/instances", devKey, new CreateInstanceRequest
        {
            Name = "octo-new",
            Slug = "octo-new",
            Image = "octopus-cloud-host:latest",
            Cpu = "2000m",
            Memory = "4Gi",
            Pool = "free",
            ManagedVolumeSizeGb = 20,
            ManagedVolumeMountPath = "/home/octo",
            ManagedVolumeName = "vol-new",
            NeverExpires = true,
            NodeSelector = new Dictionary<string, string> { ["pool"] = "free" },
            PreferredNodeId = node1Id
        });
        var inst2Id = inst2.GetProperty("id").GetGuid();

        // Stop both -> both push to S3 and enter Cached state
        _ = await PostAndReadJsonAsync(client, $"/api/v1/instances/{inst1Id}/stop", devKey, new { });
        _ = await PostAndReadJsonAsync(client, $"/api/v1/instances/{inst2Id}/stop", devKey, new { });
        await harness.ForceLastActivityAsync(inst1Id, DateTimeOffset.UtcNow.AddHours(-3));
        await harness.ForceLastActivityAsync(inst2Id, DateTimeOffset.UtcNow.AddMinutes(-5));

        // 2. Lifecycle sweep enforces MaxCachedVolumesPerNode=1 -> evicts oldest (vol-old), keeps newest (vol-new)
        await harness.RunLifecycleSweepAsync();

        var afterEvict1 = await GetJsonAsync(client, $"/api/v1/instances/{inst1Id}", devKey);
        var afterEvict2 = await GetJsonAsync(client, $"/api/v1/instances/{inst2Id}", devKey);
        Assert.Equal("ArchivedOnly", afterEvict1.GetProperty("volume").GetProperty("state").GetString());
        Assert.Equal("evicted_to_s3", afterEvict1.GetProperty("statusReason").GetString());
        Assert.Equal("Cached", afterEvict2.GetProperty("volume").GetProperty("state").GetString());
        Assert.Single(fakeGateway.DeletedVolumes);
        Assert.Equal("vol-old", fakeGateway.DeletedVolumes[0].VolumeId);

        // 3. Starting evicted instance rehydrates from S3 (even on same node) and re-applies persisted 2 Mbps throttle!
        var rehydrated = await PostAndReadJsonAsync(client, $"/api/v1/instances/{inst1Id}/start", devKey, new { });
        Assert.Equal("Running", rehydrated.GetProperty("state").GetString());
        Assert.Equal("Attached", rehydrated.GetProperty("volume").GetProperty("state").GetString());
        Assert.Single(fakeGateway.PullS3Calls);
        Assert.Equal("vol-old", fakeGateway.PullS3Calls[0].VolumeId);
        Assert.Equal(2, fakeGateway.ThrottleCalls.Count);
        Assert.Equal(2, fakeGateway.ThrottleCalls[1].BandwidthMbps);
    }

    [Fact]
    public async Task IndependentVolumes_RwoAttach_DeleteKeepsVolume_Resize_Archive_AndColdStartEnvOverrides()
    {
        var fakeGateway = new FakeNodeGateway();
        using var proxyHandler = new StubProxyMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        await using var harness = await TestControlPlaneHarness.CreateAsync(
            fakeGateway,
            proxyHandler,
            configureOptions: o =>
            {
                o.S3.Enabled = true;
                o.S3.Endpoint = "http://s3.internal:9000";
                o.S3.Bucket = "octopus-cloud";
                o.S3.AccessKeyId = "ak";
                o.S3.SecretAccessKey = "sk";
                o.S3.HibernateToS3Pools = ["free", "paid"];
            });
        var client = harness.Client;

        var node1 = await PostAndReadJsonAsync(client, "/api/v1/nodes", AdminKey, new RegisterNodeRequest
        {
            Name = "node-vol-1",
            BaseUrl = "http://vol-1.internal:5237",
            ApiToken = "tok-1",
            Region = "hk",
            Labels = new Dictionary<string, string> { ["pool"] = "free" },
            CapacityCpu = "4",
            CapacityMemory = "8Gi",
            MaxSandboxes = 4
        });
        var node1Id = node1.GetProperty("id").GetGuid();

        var node2 = await PostAndReadJsonAsync(client, "/api/v1/nodes", AdminKey, new RegisterNodeRequest
        {
            Name = "node-vol-2",
            BaseUrl = "http://vol-2.internal:5237",
            ApiToken = "tok-2",
            Region = "hk",
            Labels = new Dictionary<string, string> { ["pool"] = "free" },
            CapacityCpu = "4",
            CapacityMemory = "8Gi",
            MaxSandboxes = 4
        });
        var node2Id = node2.GetProperty("id").GetGuid();

        var tenant = await PostAndReadJsonAsync(client, "/api/v1/tenants", AdminKey, new CreateTenantRequest
        {
            Slug = "storage-tenant",
            Name = "Storage Tenant",
            AllowNeverExpires = true
        });
        var tenantId = tenant.GetProperty("id").GetGuid();
        var devKey = (await PostAndReadJsonAsync(client, $"/api/v1/tenants/{tenantId}/api-keys", AdminKey, new CreateApiKeyRequest
        {
            Name = "storage-dev",
            Role = "Developer"
        })).GetProperty("apiKey").GetString()!;

        // 1. Create an independent volume first (lazy Detached state).
        var vol = await PostAndReadJsonAsync(client, "/api/v1/volumes", devKey, new CreateControlPlaneVolumeRequest
        {
            VolumeName = "osb-sto-user1",
            ExternalRef = "sto_abc123",
            Pool = "free",
            MountPath = "/home/octo",
            SizeGb = 20
        });
        var volId = vol.GetProperty("id").GetGuid();
        Assert.Equal("Detached", vol.GetProperty("state").GetString());
        Assert.Equal("sto_abc123", vol.GetProperty("externalRef").GetString());

        // 2. Attach volume to instance 1 on node-vol-1.
        var inst1 = await PostAndReadJsonAsync(client, "/api/v1/instances", devKey, new CreateInstanceRequest
        {
            Name = "sbx-1",
            Slug = "sbx-1",
            Image = "octopus-cloud-host:v1",
            Cpu = "2000m",
            Memory = "4Gi",
            Pool = "free",
            VolumeId = volId,
            VolumeMountPath = "/home/octo",
            NeverExpires = true,
            NodeSelector = new Dictionary<string, string> { ["pool"] = "free" },
            PreferredNodeId = node1Id,
            Env = new Dictionary<string, string> { ["OCTOPUS_DATA_DIR"] = "/var/lib/octopus" }
        });
        var inst1Id = inst1.GetProperty("id").GetGuid();
        Assert.Equal(volId, inst1.GetProperty("volume").GetProperty("id").GetGuid());
        Assert.Equal("osb-sto-user1", fakeGateway.CreatedRequests[0].Request.Metadata!["volumeName"]);
        Assert.Equal("sto_abc123", fakeGateway.CreatedRequests[0].Request.Metadata!["storageId"]);

        // 3. RWO: trying to attach the same volume to a 2nd instance fails with 409 VolumeInUse.
        using var rwoFail = await SendJsonAsync(client, HttpMethod.Post, "/api/v1/instances", devKey, new CreateInstanceRequest
        {
            Name = "sbx-conflict",
            Slug = "sbx-conflict",
            Image = "octopus-cloud-host:v1",
            Pool = "free",
            VolumeId = volId,
            NeverExpires = true,
            NodeSelector = new Dictionary<string, string> { ["pool"] = "free" }
        });
        Assert.Equal(HttpStatusCode.Conflict, rwoFail.StatusCode);
        Assert.Contains("VolumeInUse", await rwoFail.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // 4. Online resize propagates to the hosting node's XFS volume.
        using var resizeResp = await SendJsonAsync(client, HttpMethod.Patch, $"/api/v1/volumes/{volId}", devKey, new ResizeControlPlaneVolumeRequest
        {
            SizeGb = 50
        });
        Assert.Equal(HttpStatusCode.OK, resizeResp.StatusCode);
        Assert.Single(fakeGateway.ResizedVolumes);
        Assert.Equal(50, fakeGateway.ResizedVolumes[0].SizeGb);

        // 5. ColdStartEnvOverrides is IGNORED on a fast hot start (no container recreation),
        //    but IS applied on cold wake after archiving!
        _ = await PostAndReadJsonAsync(client, $"/api/v1/instances/{inst1Id}/stop", devKey, new { });
        var createsBeforeHotStart = fakeGateway.CreateCount;
        var hotStarted = await PostAndReadJsonAsync(client, $"/api/v1/instances/{inst1Id}/start", devKey, new StartInstanceRequest
        {
            ColdStartEnvOverrides = new Dictionary<string, string> { ["OCTOPUS_ENROLL_TOKEN"] = "cold-only-tok" }
        });
        Assert.Equal("Running", hotStarted.GetProperty("state").GetString());
        Assert.Equal(createsBeforeHotStart, fakeGateway.CreateCount); // fast docker start, not recreated

        // 6. Archive volume (e.g. subscription freeze): stops running instance, pushes S3, deletes local volume!
        var archived = await PostAndReadJsonAsync(client, $"/api/v1/volumes/{volId}/archive", devKey, new ArchiveControlPlaneVolumeRequest
        {
            StopAttachedInstance = true
        });
        Assert.Equal("ArchivedOnly", archived.GetProperty("state").GetString());
        Assert.Single(fakeGateway.DeletedVolumes);
        Assert.Equal("osb-sto-user1", fakeGateway.DeletedVolumes[0].VolumeId);

        // Cold wake after archive rehydrates from S3 AND injects ColdStartEnvOverrides!
        var coldWoken = await PostAndReadJsonAsync(client, $"/api/v1/instances/{inst1Id}/start", devKey, new StartInstanceRequest
        {
            ColdStartEnvOverrides = new Dictionary<string, string> { ["OCTOPUS_ENROLL_TOKEN"] = "rehydrate-enroll-tok" }
        });
        Assert.Equal("Running", coldWoken.GetProperty("state").GetString());
        Assert.Single(fakeGateway.PullS3Calls);
        Assert.Equal("rehydrate-enroll-tok", fakeGateway.CreatedRequests[^1].Request.Env!["OCTOPUS_ENROLL_TOKEN"]);

        // 7. Deleting an attached volume directly fails with 409 VolumeInUse.
        using var delAttachedVol = await SendAsync(client, HttpMethod.Delete, $"/api/v1/volumes/{volId}", devKey);
        Assert.Equal(HttpStatusCode.Conflict, delAttachedVol.StatusCode);

        // 8. Deleting instance 1 (default deleteVolume=false) keeps the volume and syncs S3!
        using var delInst1 = await SendAsync(client, HttpMethod.Delete, $"/api/v1/instances/{inst1Id}", devKey);
        Assert.Equal(HttpStatusCode.NoContent, delInst1.StatusCode);

        var survivingVol = await GetJsonAsync(client, $"/api/v1/volumes/{volId}", devKey);
        Assert.Equal("Cached", survivingVol.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, survivingVol.GetProperty("leaseNodeId").ValueKind);

        // 9. New instance 2 attaches the SAME volume on node-vol-2 -> automatically pulls S3 snapshot!
        var inst2 = await PostAndReadJsonAsync(client, "/api/v1/instances", devKey, new CreateInstanceRequest
        {
            Name = "sbx-2",
            Slug = "sbx-2",
            Image = "octopus-cloud-host:v1",
            Cpu = "2000m",
            Memory = "4Gi",
            Pool = "free",
            VolumeId = volId,
            NeverExpires = true,
            NodeSelector = new Dictionary<string, string> { ["pool"] = "free" },
            PreferredNodeId = node2Id
        });
        var inst2Id = inst2.GetProperty("id").GetGuid();
        Assert.Equal(node2Id, inst2.GetProperty("nodeId").GetGuid());
        Assert.Equal(2, fakeGateway.PullS3Calls.Count);
        Assert.Equal("http://vol-2.internal:5237", fakeGateway.PullS3Calls[^1].BaseUrl);

        // 10. Delete instance 2, then delete the now-detached volume -> 204.
        using var delInst2 = await SendAsync(client, HttpMethod.Delete, $"/api/v1/instances/{inst2Id}", devKey);
        Assert.Equal(HttpStatusCode.NoContent, delInst2.StatusCode);
        using var delVol = await SendAsync(client, HttpMethod.Delete, $"/api/v1/volumes/{volId}", devKey);
        Assert.Equal(HttpStatusCode.NoContent, delVol.StatusCode);
    }

    [Fact]
    public async Task UpdateResources_AutoMigratesRunningInstance_ToHigherSpecPoolNode_PreservingVolume()
    {
        var fakeGateway = new FakeNodeGateway();
        using var proxyHandler = new StubProxyMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var masterKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

        await using var harness = await TestControlPlaneHarness.CreateAsync(
            fakeGateway,
            proxyHandler,
            configureOptions: o =>
            {
                o.S3.Enabled = true;
                o.S3.Endpoint = "http://s3.internal:9000";
                o.S3.Bucket = "octopus-cloud";
                o.S3.Region = "ap-east-1";
                o.S3.AccessKeyId = "ak";
                o.S3.SecretAccessKey = "sk";
                o.S3.MasterEncryptionKeyBase64 = masterKey;
                o.S3.HibernateToS3Pools = ["free"];
            });
        var client = harness.Client;

        var smallNode = await PostAndReadJsonAsync(client, "/api/v1/nodes", AdminKey, new RegisterNodeRequest
        {
            Name = "hk-free-01",
            BaseUrl = "http://free-1.internal:5237",
            ApiToken = "tok-1",
            Region = "hk",
            Labels = new Dictionary<string, string> { ["pool"] = "free" },
            CapacityCpu = "4",
            CapacityMemory = "8Gi",
            MaxSandboxes = 10
        });
        var smallNodeId = smallNode.GetProperty("id").GetGuid();

        var largeNode = await PostAndReadJsonAsync(client, "/api/v1/nodes", AdminKey, new RegisterNodeRequest
        {
            Name = "hk-free-02",
            BaseUrl = "http://free-2.internal:5237",
            ApiToken = "tok-2",
            Region = "hk",
            Labels = new Dictionary<string, string> { ["pool"] = "free,paid" },
            CapacityCpu = "48",
            CapacityMemory = "64Gi",
            MaxSandboxes = 50
        });
        var largeNodeId = largeNode.GetProperty("id").GetGuid();

        var tenant = await PostAndReadJsonAsync(client, "/api/v1/tenants", AdminKey, new CreateTenantRequest
        {
            Slug = "cloud-upgrade",
            Name = "Cloud Upgrade",
            MaxConcurrentSandboxes = 10,
            MaxTotalCpu = "64",
            MaxTotalMemory = "128Gi",
            MaxSandboxCpu = "16",
            MaxSandboxMemory = "32Gi",
            AllowNeverExpires = true
        });
        var tenantId = tenant.GetProperty("id").GetGuid();
        var devKey = (await PostAndReadJsonAsync(client, $"/api/v1/tenants/{tenantId}/api-keys", AdminKey, new CreateApiKeyRequest
        {
            Name = "cloud-svc",
            Role = "Developer"
        })).GetProperty("apiKey").GetString()!;

        // 1. Create a Free-tier instance (2C / 4Gi) on smallNode
        var inst = await PostAndReadJsonAsync(client, "/api/v1/instances", devKey, new CreateInstanceRequest
        {
            Name = "octo-upgrade-me",
            Slug = "upgrade-me",
            Image = "octopus-cloud-host:latest",
            Cpu = "2000m",
            Memory = "4096Mi",
            PidsLimit = 512,
            RestartPolicy = "no",
            Pool = "free",
            ManagedVolumeSizeGb = 20,
            ManagedVolumeMountPath = "/home/octo",
            ManagedVolumeName = "osb-sto-upgrade",
            NeverExpires = true,
            NetworkPolicyAction = "Egress",
            NodeSelector = new Dictionary<string, string> { ["pool"] = "free" },
            PreferredNodeId = smallNodeId,
            Env = new Dictionary<string, string> { ["OCTOPUS_MACHINE_ID"] = "cm_up" }
        });
        var instId = inst.GetProperty("id").GetGuid();
        Assert.Equal(smallNodeId, inst.GetProperty("nodeId").GetGuid());

        // 2. Upgrade to Max (16C / 32Gi / paid pool) with AllowMigrate = true
        using var upgradeResp = await SendJsonAsync(client, HttpMethod.Patch, $"/api/v1/instances/{instId}/resources", devKey, new UpdateInstanceResourcesRequest
        {
            Cpu = "16000m",
            Memory = "32768Mi",
            Pool = "paid",
            RestartPolicy = "unless-stopped",
            AllowMigrate = true,
            ColdStartEnvOverrides = new Dictionary<string, string>
            {
                ["OCTOPUS_ENROLL_TOKEN"] = "fresh-enroll-token"
            }
        });
        var upgradeText = await upgradeResp.Content.ReadAsStringAsync();
        Assert.True(upgradeResp.IsSuccessStatusCode, $"Expected 200 OK but got {(int)upgradeResp.StatusCode}: {upgradeText}");
        var upgraded = JsonDocument.Parse(upgradeText).RootElement;

        // Instance moved to largeNode with new spec, pool, and volume synced via S3
        Assert.Equal(largeNodeId, upgraded.GetProperty("nodeId").GetGuid());
        Assert.Equal("hk-free-02", upgraded.GetProperty("nodeName").GetString());
        Assert.Equal("16000m", upgraded.GetProperty("cpu").GetString());
        Assert.Equal("32Gi", upgraded.GetProperty("memory").GetString());
        Assert.Equal("paid", upgraded.GetProperty("pool").GetString());
        Assert.Equal("Running", upgraded.GetProperty("state").GetString());
        Assert.Equal("Attached", upgraded.GetProperty("volume").GetProperty("state").GetString());
        Assert.Equal("paid", upgraded.GetProperty("volume").GetProperty("pool").GetString());
        Assert.Single(fakeGateway.PushS3Calls);
        Assert.Single(fakeGateway.PullS3Calls);

        // Recreated sandbox on largeNode received the new CPU/Mem, restart policy, and enroll token
        var migratedCreate = fakeGateway.CreatedRequests.Last();
        Assert.Equal("http://free-2.internal:5237", migratedCreate.BaseUrl);
        Assert.Equal("16000m", migratedCreate.Request.ResourceLimits!.Cpu);
        Assert.Equal("32Gi", migratedCreate.Request.ResourceLimits!.Memory);
        Assert.Equal("unless-stopped", migratedCreate.Request.RestartPolicy);
        Assert.Equal("fresh-enroll-token", migratedCreate.Request.Env!["OCTOPUS_ENROLL_TOKEN"]);

        // Node ledgers were properly released on smallNode and charged on largeNode
        var nodesAfter = await GetJsonAsync(client, "/api/v1/nodes", AdminKey);
        var smallAfter = nodesAfter.EnumerateArray().Single(n => n.GetProperty("id").GetGuid() == smallNodeId);
        var largeAfter = nodesAfter.EnumerateArray().Single(n => n.GetProperty("id").GetGuid() == largeNodeId);
        Assert.Equal(0, smallAfter.GetProperty("activeSandboxes").GetInt32());
        Assert.Equal("0m", smallAfter.GetProperty("allocatedCpu").GetString());
        Assert.Equal(1, largeAfter.GetProperty("activeSandboxes").GetInt32());
        Assert.Equal("16000m", largeAfter.GetProperty("allocatedCpu").GetString());
        Assert.Equal("32Gi", largeAfter.GetProperty("allocatedMemory").GetString());
    }

    [Fact]
    public async Task UpdateResources_OnStoppedInstance_PushesS3AndColdWakesOnTargetPoolNode()
    {
        var fakeGateway = new FakeNodeGateway();
        using var proxyHandler = new StubProxyMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var masterKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

        await using var harness = await TestControlPlaneHarness.CreateAsync(
            fakeGateway,
            proxyHandler,
            configureOptions: o =>
            {
                o.S3.Enabled = true;
                o.S3.Endpoint = "http://s3.internal:9000";
                o.S3.Bucket = "octopus-cloud";
                o.S3.Region = "ap-east-1";
                o.S3.AccessKeyId = "ak";
                o.S3.SecretAccessKey = "sk";
                o.S3.MasterEncryptionKeyBase64 = masterKey;
                o.S3.HibernateToS3Pools = ["free"];
            });
        var client = harness.Client;

        var smallNode = await PostAndReadJsonAsync(client, "/api/v1/nodes", AdminKey, new RegisterNodeRequest
        {
            Name = "hk-free-01",
            BaseUrl = "http://free-1.internal:5237",
            ApiToken = "tok-1",
            Region = "hk",
            Labels = new Dictionary<string, string> { ["pool"] = "free" },
            CapacityCpu = "4",
            CapacityMemory = "8Gi",
            MaxSandboxes = 10
        });
        var smallNodeId = smallNode.GetProperty("id").GetGuid();

        var largeNode = await PostAndReadJsonAsync(client, "/api/v1/nodes", AdminKey, new RegisterNodeRequest
        {
            Name = "hk-free-02",
            BaseUrl = "http://free-2.internal:5237",
            ApiToken = "tok-2",
            Region = "hk",
            Labels = new Dictionary<string, string> { ["pool"] = "free,paid" },
            CapacityCpu = "48",
            CapacityMemory = "64Gi",
            MaxSandboxes = 50
        });
        var largeNodeId = largeNode.GetProperty("id").GetGuid();

        var tenant = await PostAndReadJsonAsync(client, "/api/v1/tenants", AdminKey, new CreateTenantRequest
        {
            Slug = "cloud-stopped-up",
            Name = "Cloud Stopped Upgrade",
            MaxConcurrentSandboxes = 10,
            MaxTotalCpu = "64",
            MaxTotalMemory = "128Gi",
            MaxSandboxCpu = "16",
            MaxSandboxMemory = "32Gi",
            AllowNeverExpires = true
        });
        var tenantId = tenant.GetProperty("id").GetGuid();
        var devKey = (await PostAndReadJsonAsync(client, $"/api/v1/tenants/{tenantId}/api-keys", AdminKey, new CreateApiKeyRequest
        {
            Name = "cloud-svc",
            Role = "Developer"
        })).GetProperty("apiKey").GetString()!;

        var inst = await PostAndReadJsonAsync(client, "/api/v1/instances", devKey, new CreateInstanceRequest
        {
            Name = "octo-hibernated",
            Slug = "hib-up",
            Image = "octopus-cloud-host:latest",
            Cpu = "2000m",
            Memory = "4096Mi",
            Pool = "free",
            ManagedVolumeSizeGb = 20,
            ManagedVolumeMountPath = "/home/octo",
            ManagedVolumeName = "osb-sto-hib",
            NeverExpires = true,
            NodeSelector = new Dictionary<string, string> { ["pool"] = "free" },
            PreferredNodeId = smallNodeId
        });
        var instId = inst.GetProperty("id").GetGuid();

        // Stop (hibernates to S3)
        await PostAndReadJsonAsync(client, $"/api/v1/instances/{instId}/stop", devKey, new { });

        // Upgrade while stopped -> updates spec/pool and clears old container on smallNode
        using var upgradeResp = await SendJsonAsync(client, HttpMethod.Patch, $"/api/v1/instances/{instId}/resources", devKey, new UpdateInstanceResourcesRequest
        {
            Cpu = "8000m",
            Memory = "16384Mi",
            Pool = "paid",
            RestartPolicy = "unless-stopped",
            AllowMigrate = true
        });
        Assert.Equal(HttpStatusCode.OK, upgradeResp.StatusCode);

        // Next wake cold-wakes cleanly onto largeNode with 8C / 16Gi
        var woke = await PostAndReadJsonAsync(client, $"/api/v1/instances/{instId}/start", devKey, new StartInstanceRequest
        {
            ColdStartEnvOverrides = new Dictionary<string, string> { ["OCTOPUS_ENROLL_TOKEN"] = "wake-token" }
        });
        Assert.Equal(largeNodeId, woke.GetProperty("nodeId").GetGuid());
        Assert.Equal("8000m", woke.GetProperty("cpu").GetString());
        Assert.Equal("16Gi", woke.GetProperty("memory").GetString());
        Assert.Equal("paid", woke.GetProperty("pool").GetString());
        Assert.Equal("Running", woke.GetProperty("state").GetString());
    }

    private static async Task<JsonElement> PostAndReadJsonAsync(HttpClient client, string path, string apiKey, object body)
    {
        using var resp = await SendJsonAsync(client, HttpMethod.Post, path, apiKey, body);
        var text = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, $"POST {path} failed with {(int)resp.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string path, string apiKey)
    {
        using var resp = await SendAsync(client, HttpMethod.Get, path, apiKey);
        var text = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, $"GET {path} failed with {(int)resp.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private sealed class TestControlPlaneHarness : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly SqliteConnection _connection;

        public HttpClient Client { get; }

        private TestControlPlaneHarness(WebApplication app, SqliteConnection connection)
        {
            _app = app;
            _connection = connection;
            Client = app.GetTestClient();
        }

        public static async Task<TestControlPlaneHarness> CreateAsync(
            ISandboxNodeGateway gateway,
            HttpMessageHandler proxyHandler,
            string? oidcJwtSecret = null,
            Action<ControlPlaneOptions>? configureOptions = null)
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.Configure<ControlPlaneOptions>(o =>
            {
                o.BootstrapAdminApiKey = AdminKey;
                o.EnableNodeHealthPolling = false;
                o.EnableLifecycleSweep = false;
                o.EnableWarmPoolReconcile = false;
                o.SchedulingStrategy = "LeastAllocated";
                o.Preview.BaseDomain = "sandbox.corp.internal";
                o.Preview.Scheme = "https";
                o.Preview.SignedUrlLifetimeMinutes = 30;
                o.Preview.AutoWakePausedInstances = true;
                if (!string.IsNullOrWhiteSpace(oidcJwtSecret))
                {
                    o.Oidc.Enabled = true;
                    o.Oidc.SymmetricSigningKey = oidcJwtSecret;
                    o.Oidc.ValidIssuer = "https://sso.corp.internal";
                    o.Oidc.Audience = "opensandbox-cp";
                }

                configureOptions?.Invoke(o);
            });

            if (!string.IsNullOrWhiteSpace(oidcJwtSecret))
            {
                builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                    .AddJwtBearer(jwt =>
                    {
                        jwt.TokenValidationParameters = new TokenValidationParameters
                        {
                            ValidateIssuerSigningKey = true,
                            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(oidcJwtSecret)),
                            ValidateIssuer = true,
                            ValidIssuer = "https://sso.corp.internal",
                            ValidateAudience = true,
                            ValidAudience = "opensandbox-cp",
                            ValidateLifetime = true
                        };
                    });
            }

            builder.Services.AddDbContext<ControlPlaneDbContext>(o => o.UseSqlite(connection));
            builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
            builder.Services.AddSingleton<SecretProtectionService>();
            builder.Services.AddSingleton<NodeScheduler>();
            builder.Services.AddSingleton<PreviewRoutingService>();
            builder.Services.AddSingleton(gateway);
            builder.Services.AddScoped<AuditLogService>();
            builder.Services.AddScoped<ControlPlaneMetricsService>();
            builder.Services.AddScoped<WarmPoolService>();
            builder.Services.AddScoped<InstanceOrchestrationService>();
            builder.Services.AddScoped<ControlPlaneBootstrapper>();
            builder.Services.AddHttpForwarder();
            builder.Services.AddSingleton(new ForwarderRequestConfig());
            builder.Services.AddSingleton(new HttpMessageInvoker(proxyHandler, disposeHandler: false));

            var app = builder.Build();
            using (var scope = app.Services.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<ControlPlaneBootstrapper>().InitializeAsync();
            }

            app.UseMiddleware<ControlPlaneExceptionMiddleware>();
            app.UseMiddleware<SubdomainPreviewGatewayMiddleware>();
            app.MapGet("/metrics", async (ControlPlaneMetricsService metrics, CancellationToken ct) =>
                Results.Text(await metrics.RenderPrometheusMetricsAsync(ct), "text/plain"));
            app.UseMiddleware<ApiKeyAuthMiddleware>();
            var v1 = app.MapGroup("/api/v1");
            v1.MapNodeEndpoints();
            v1.MapTenantEndpoints();
            v1.MapTemplateEndpoints();
            v1.MapWarmPoolEndpoints();
            v1.MapVolumeEndpoints();
            v1.MapInstanceEndpoints();

            await app.StartAsync();
            return new TestControlPlaneHarness(app, connection);
        }

        public async Task ForceLastActivityAsync(Guid instanceId, DateTimeOffset timestamp)
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var instance = await db.Instances.FirstAsync(x => x.Id == instanceId);
            instance.LastActivityAt = timestamp;
            await db.SaveChangesAsync();
        }

        public async Task SetNodeHealthAsync(Guid nodeId, Domain.NodeHealthStatus healthStatus)
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var node = await db.Nodes.FirstAsync(x => x.Id == nodeId);
            node.HealthStatus = healthStatus;
            await db.SaveChangesAsync();
        }

        public async Task RunLifecycleSweepAsync()
        {
            var svc = new InstanceLifecycleBackgroundService(
                _app.Services.GetRequiredService<IServiceScopeFactory>(),
                _app.Services.GetRequiredService<IOptions<ControlPlaneOptions>>(),
                NullLogger<InstanceLifecycleBackgroundService>.Instance);
            await svc.SweepOnceAsync(CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    private sealed class StubProxyMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request, cancellationToken);
    }

    private sealed class FakeNodeGateway : ISandboxNodeGateway
    {
        public Task<SandboxEgressProxyResponse?> SetEgressProxyAsync(string baseUrl, string apiToken, string sandboxId, SetEgressProxyRequest request, CancellationToken cancellationToken)
            => Task.FromResult<SandboxEgressProxyResponse?>(new SandboxEgressProxyResponse { SandboxId = sandboxId, ProxyUrl = request.ProxyUrl, AppliedOnHost = true });

        private int _counter;
        public int CreateCount { get; private set; }
        public int DeleteCount { get; private set; }
        public int PauseCount { get; private set; }
        public int ResumeCount { get; private set; }
        public int StopCount { get; private set; }
        public int StartCount { get; private set; }
        public int UpdateResourcesCount { get; private set; }
        public List<WriteFileRequest> WrittenFiles { get; } = [];
        public List<(string BaseUrl, CreateSandboxRequest Request)> CreatedRequests { get; } = [];
        public List<(string BaseUrl, string VolumeId, PushVolumeS3Request Request)> PushS3Calls { get; } = [];
        public List<(string BaseUrl, string VolumeId, PullVolumeS3Request Request)> PullS3Calls { get; } = [];
        public List<(string BaseUrl, string VolumeId)> DeletedVolumes { get; } = [];
        public List<(string BaseUrl, string VolumeId, int SizeGb)> ResizedVolumes { get; } = [];
        public List<(string BaseUrl, string SandboxId, int? BandwidthMbps)> ThrottleCalls { get; } = [];

        public Task<bool> PingAsync(string baseUrl, string apiToken, CancellationToken cancellationToken)
            => Task.FromResult(true);

        public Task<CreateSandboxResponse> CreateSandboxAsync(string baseUrl, string apiToken, CreateSandboxRequest request, CancellationToken cancellationToken)
        {
            CreateCount++;
            CreatedRequests.Add((baseUrl, request));
            var id = $"sb-node-{Interlocked.Increment(ref _counter)}";
            return Task.FromResult(new CreateSandboxResponse
            {
                Id = id,
                ContainerId = $"cid-{id}",
                Status = new SandboxStatus { State = "Running", Reason = "running" },
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = request.NeverExpires ? null : DateTimeOffset.UtcNow.AddSeconds(request.Timeout),
                NeverExpires = request.NeverExpires
            });
        }

        public Task<SandboxInfoResponse?> GetSandboxAsync(string baseUrl, string apiToken, string sandboxId, CancellationToken cancellationToken)
            => Task.FromResult<SandboxInfoResponse?>(new SandboxInfoResponse { Id = sandboxId, Status = new SandboxStatus { State = "Running" } });

        public Task<SandboxUsageResponse?> GetStatsAsync(string baseUrl, string apiToken, string sandboxId, CancellationToken cancellationToken)
            => Task.FromResult<SandboxUsageResponse?>(new SandboxUsageResponse { CpuPercent = 5m, CollectedAt = DateTimeOffset.UtcNow });

        public Task<SandboxLogsResponse?> GetLogsAsync(string baseUrl, string apiToken, string sandboxId, int tail, CancellationToken cancellationToken)
            => Task.FromResult<SandboxLogsResponse?>(new SandboxLogsResponse { Lines = ["ready"] });

        public Task<ExecuteCommandResponse?> ExecuteCommandAsync(string baseUrl, string apiToken, string sandboxId, ExecuteCommandRequest request, CancellationToken cancellationToken)
            => Task.FromResult<ExecuteCommandResponse?>(new ExecuteCommandResponse { ExitCode = 0, StdOut = "ok" });

        public async IAsyncEnumerable<ExecuteCommandStreamEvent> ExecuteCommandStreamAsync(string baseUrl, string apiToken, string sandboxId, ExecuteCommandRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield return new ExecuteCommandStreamEvent { Type = "stdout", Data = "cp-stream-ok\n" };
            yield return new ExecuteCommandStreamEvent { Type = "exit", ExitCode = 0 };
        }

        public Task<SandboxInfoResponse?> PauseSandboxAsync(string baseUrl, string apiToken, string sandboxId, CancellationToken cancellationToken)
        {
            PauseCount++;
            return Task.FromResult<SandboxInfoResponse?>(new SandboxInfoResponse { Id = sandboxId, Status = new SandboxStatus { State = "Paused" } });
        }

        public Task<SandboxInfoResponse?> ResumeSandboxAsync(string baseUrl, string apiToken, string sandboxId, CancellationToken cancellationToken)
        {
            ResumeCount++;
            return Task.FromResult<SandboxInfoResponse?>(new SandboxInfoResponse { Id = sandboxId, Status = new SandboxStatus { State = "Running" } });
        }

        public Task<SandboxInfoResponse?> StopSandboxAsync(string baseUrl, string apiToken, string sandboxId, int timeoutSeconds, CancellationToken cancellationToken)
        {
            StopCount++;
            return Task.FromResult<SandboxInfoResponse?>(new SandboxInfoResponse { Id = sandboxId, Status = new SandboxStatus { State = "Stopped", Reason = "stopped" } });
        }

        public Task<SandboxInfoResponse?> StartSandboxAsync(string baseUrl, string apiToken, string sandboxId, CancellationToken cancellationToken)
        {
            StartCount++;
            return Task.FromResult<SandboxInfoResponse?>(new SandboxInfoResponse { Id = sandboxId, Status = new SandboxStatus { State = "Running", Reason = "running" } });
        }

        public Task<SandboxInfoResponse?> UpdateSandboxResourcesAsync(string baseUrl, string apiToken, string sandboxId, UpdateSandboxResourcesRequest request, CancellationToken cancellationToken)
        {
            UpdateResourcesCount++;
            return Task.FromResult<SandboxInfoResponse?>(new SandboxInfoResponse { Id = sandboxId, Status = new SandboxStatus { State = "Running" } });
        }

        public Task<ThrottleSandboxResponse?> ThrottleSandboxAsync(string baseUrl, string apiToken, string sandboxId, ThrottleSandboxRequest request, CancellationToken cancellationToken)
        {
            ThrottleCalls.Add((baseUrl, sandboxId, request.BandwidthMbps));
            return Task.FromResult<ThrottleSandboxResponse?>(new ThrottleSandboxResponse
            {
                SandboxId = sandboxId,
                BandwidthMbps = request.BandwidthMbps is > 0 ? request.BandwidthMbps : null,
                AppliedOnHost = true
            });
        }

        public Task<SandboxInfoResponse?> RestartSandboxAsync(string baseUrl, string apiToken, string sandboxId, CancellationToken cancellationToken)
            => Task.FromResult<SandboxInfoResponse?>(new SandboxInfoResponse { Id = sandboxId, Status = new SandboxStatus { State = "Running" } });

        public Task<CreateSandboxSnapshotResponse?> CreateSnapshotAsync(string baseUrl, string apiToken, string sandboxId, CreateSandboxSnapshotRequest request, CancellationToken cancellationToken)
            => Task.FromResult<CreateSandboxSnapshotResponse?>(new CreateSandboxSnapshotResponse
            {
                ImageId = $"sha256:snap-{sandboxId}",
                ImageUri = $"{request.Repository}:{request.Tag ?? "latest"}",
                CreatedAt = DateTimeOffset.UtcNow
            });

        public Task DeleteSandboxAsync(string baseUrl, string apiToken, string sandboxId, CancellationToken cancellationToken)
        {
            DeleteCount++;
            return Task.CompletedTask;
        }

        public Task<bool> WriteFileAsync(string baseUrl, string apiToken, string sandboxId, WriteFileRequest request, CancellationToken cancellationToken)
        {
            WrittenFiles.Add(request);
            return Task.FromResult(true);
        }

        public Task<ListFilesResponse?> ListFilesAsync(string baseUrl, string apiToken, string sandboxId, string path, CancellationToken cancellationToken)
            => Task.FromResult<ListFilesResponse?>(new ListFilesResponse { Path = path });

        public Task<ReadFileResponse?> ReadFileAsync(string baseUrl, string apiToken, string sandboxId, string path, CancellationToken cancellationToken)
            => Task.FromResult<ReadFileResponse?>(null);

        public Task<SearchFilesResponse?> SearchFilesAsync(string baseUrl, string apiToken, string sandboxId, SearchFilesRequest request, CancellationToken cancellationToken)
            => Task.FromResult<SearchFilesResponse?>(new SearchFilesResponse { RootPath = request.RootPath });

        public Task<ClientWebSocket> ConnectWebSocketAsync(Uri remoteUri, string apiToken, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task BridgeWebSocketAsync(WebSocket upstream, WebSocket clientSocket, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        /// <summary>Generation marker reported for volumes that already exist on the node.</summary>
        public long LocalVolumeGeneration { get; set; }

        public Task<VolumeInfoResponse> EnsureVolumeAsync(string baseUrl, string apiToken, CreateVolumeRequest request, CancellationToken cancellationToken)
            => Task.FromResult(new VolumeInfoResponse { VolumeId = request.VolumeId, SizeGb = request.SizeGb ?? 20, HostPath = $"/var/lib/osb/{request.VolumeId}", Generation = LocalVolumeGeneration });

        public Task<VolumeInfoResponse?> ResizeVolumeAsync(string baseUrl, string apiToken, string volumeId, ResizeVolumeRequest request, CancellationToken cancellationToken)
        {
            ResizedVolumes.Add((baseUrl, volumeId, request.SizeGb));
            return Task.FromResult<VolumeInfoResponse?>(new VolumeInfoResponse { VolumeId = volumeId, SizeGb = request.SizeGb, HostPath = $"/var/lib/osb/{volumeId}" });
        }

        public Task DeleteVolumeAsync(string baseUrl, string apiToken, string volumeId, CancellationToken cancellationToken)
        {
            DeletedVolumes.Add((baseUrl, volumeId));
            return Task.CompletedTask;
        }

        public Task<PushVolumeS3Response> PushVolumeS3Async(string baseUrl, string apiToken, string volumeId, PushVolumeS3Request request, CancellationToken cancellationToken)
        {
            PushS3Calls.Add((baseUrl, volumeId, request));
            return Task.FromResult(new PushVolumeS3Response
            {
                VolumeId = volumeId,
                Generation = request.NextGeneration,
                SnapshotKey = $"volumes/{volumeId}/generations/{request.NextGeneration:D10}.tar.gz.enc",
                Sha256 = "deadbeef",
                FileCount = 12,
                ArchiveBytes = 4096,
                Encrypted = !string.IsNullOrWhiteSpace(request.EncryptionKeyBase64),
                SyncedAt = DateTimeOffset.UtcNow
            });
        }

        public Task<PullVolumeS3Response> PullVolumeS3Async(string baseUrl, string apiToken, string volumeId, PullVolumeS3Request request, CancellationToken cancellationToken)
        {
            PullS3Calls.Add((baseUrl, volumeId, request));
            return Task.FromResult(new PullVolumeS3Response
            {
                VolumeId = volumeId,
                Generation = request.ExpectedGeneration,
                SnapshotKey = request.SnapshotKey ?? $"volumes/{volumeId}/generations/{request.ExpectedGeneration:D10}.tar.gz.enc",
                Sha256 = request.ExpectedSha256 ?? "deadbeef",
                FileCount = 12,
                RestoredBytes = 4096,
                RestoredAt = DateTimeOffset.UtcNow
            });
        }

        public Dictionary<string, Dictionary<string, byte[]>> VolumeFiles { get; } = new(StringComparer.Ordinal);

        public Task<VolumeFileListResponse> ListVolumeFilesAsync(string baseUrl, string apiToken, string volumeId, string? path, CancellationToken cancellationToken)
        {
            var files = VolumeFiles.GetValueOrDefault(volumeId) ?? new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var entries = files.Select(kvp => new VolumeFileEntryDto
            {
                Name = Path.GetFileName(kvp.Key),
                Path = kvp.Key,
                IsDirectory = false,
                SizeBytes = kvp.Value.Length,
                ModifiedAt = DateTimeOffset.UtcNow
            }).ToList();
            return Task.FromResult(new VolumeFileListResponse
            {
                Path = string.IsNullOrWhiteSpace(path) ? "/" : path,
                Entries = entries,
                UsedBytes = files.Values.Sum(static v => (long)v.Length)
            });
        }

        public Task<NodeVolumeFileDownload> OpenReadVolumeFileAsync(string baseUrl, string apiToken, string volumeId, string path, CancellationToken cancellationToken)
        {
            var normalized = "/" + path.TrimStart('/');
            if (!VolumeFiles.TryGetValue(volumeId, out var files) || !files.TryGetValue(normalized, out var data))
            {
                throw new OpenSandbox.Abstractions.SandboxNotFoundException($"File '{normalized}' not found.");
            }

            return Task.FromResult(new NodeVolumeFileDownload(
                FileName: Path.GetFileName(normalized),
                SizeBytes: data.Length,
                LastModified: DateTimeOffset.UtcNow,
                Content: new MemoryStream(data, writable: false)));
        }

        public async Task<VolumeFileWriteResponse> WriteVolumeFileAsync(string baseUrl, string apiToken, string volumeId, string path, Stream content, long? maxVolumeBytes, CancellationToken cancellationToken)
        {
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, cancellationToken);
            var bytes = ms.ToArray();
            var normalized = "/" + path.TrimStart('/');
            if (!VolumeFiles.TryGetValue(volumeId, out var files))
            {
                files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                VolumeFiles[volumeId] = files;
            }

            files[normalized] = bytes;
            var used = files.Values.Sum(static v => (long)v.Length);
            return new VolumeFileWriteResponse { Path = normalized, SizeBytes = bytes.Length, UsedBytes = used };
        }

        public Task CreateVolumeDirectoryAsync(string baseUrl, string apiToken, string volumeId, VolumeCreateDirectoryRequest request, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task RenameVolumeEntryAsync(string baseUrl, string apiToken, string volumeId, VolumeRenameRequest request, CancellationToken cancellationToken)
        {
            if (VolumeFiles.TryGetValue(volumeId, out var files))
            {
                var from = "/" + request.FromPath.TrimStart('/');
                var to = "/" + request.ToPath.TrimStart('/');
                if (files.Remove(from, out var data))
                {
                    files[to] = data;
                }
            }

            return Task.CompletedTask;
        }

        public Task<VolumeFileDeleteResponse> DeleteVolumeEntryAsync(string baseUrl, string apiToken, string volumeId, string path, CancellationToken cancellationToken)
        {
            var normalized = "/" + path.TrimStart('/');
            long freed = 0;
            long used = 0;
            if (VolumeFiles.TryGetValue(volumeId, out var files))
            {
                if (files.Remove(normalized, out var data))
                {
                    freed = data.Length;
                }

                used = files.Values.Sum(static v => (long)v.Length);
            }

            return Task.FromResult(new VolumeFileDeleteResponse { Path = normalized, FreedBytes = freed, UsedBytes = used });
        }
    }
}
