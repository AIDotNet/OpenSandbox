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

        await using var harness = await TestControlPlaneHarness.CreateAsync(fakeGateway, upstreamProxyHandler);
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

        await using var harness = await TestControlPlaneHarness.CreateAsync(fakeGateway, upstreamProxyHandler);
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
            string? oidcJwtSecret = null)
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
        private int _counter;
        public int CreateCount { get; private set; }
        public int DeleteCount { get; private set; }
        public int PauseCount { get; private set; }
        public int ResumeCount { get; private set; }
        public List<WriteFileRequest> WrittenFiles { get; } = [];

        public Task<bool> PingAsync(string baseUrl, string apiToken, CancellationToken cancellationToken)
            => Task.FromResult(true);

        public Task<CreateSandboxResponse> CreateSandboxAsync(string baseUrl, string apiToken, CreateSandboxRequest request, CancellationToken cancellationToken)
        {
            CreateCount++;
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
    }
}
