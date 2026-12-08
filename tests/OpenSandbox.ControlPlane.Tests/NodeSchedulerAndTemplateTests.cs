using OpenSandbox.Abstractions;
using OpenSandbox.ControlPlane.Contracts;
using OpenSandbox.ControlPlane.Domain;
using OpenSandbox.ControlPlane.Services;

namespace OpenSandbox.ControlPlane.Tests;

public sealed class NodeSchedulerAndTemplateTests
{
    [Fact]
    public void SelectNode_RespectsHealthStatusLabelsCapacity_AndStrategy()
    {
        var scheduler = new NodeScheduler();
        var nodes = new[]
        {
            new SandboxNode
            {
                Name = "node-cordoned",
                Status = NodeStatus.Cordoned,
                HealthStatus = NodeHealthStatus.Healthy,
                CapacityCpuMillis = 16000,
                CapacityMemoryMiB = 32768,
                MaxSandboxes = 50
            },
            new SandboxNode
            {
                Name = "node-unhealthy",
                Status = NodeStatus.Active,
                HealthStatus = NodeHealthStatus.Unhealthy,
                CapacityCpuMillis = 16000,
                CapacityMemoryMiB = 32768,
                MaxSandboxes = 50
            },
            new SandboxNode
            {
                Name = "node-busy",
                Status = NodeStatus.Active,
                HealthStatus = NodeHealthStatus.Healthy,
                Region = "hk",
                LabelsJson = "{\"runtime\":\"docker\"}",
                CapacityCpuMillis = 4000,
                CapacityMemoryMiB = 8192,
                MaxSandboxes = 10,
                AllocatedCpuMillis = 3000,
                AllocatedMemoryMiB = 6144,
                ActiveSandboxes = 6
            },
            new SandboxNode
            {
                Name = "node-idle",
                Status = NodeStatus.Active,
                HealthStatus = NodeHealthStatus.Healthy,
                Region = "hk",
                LabelsJson = "{\"runtime\":\"docker\"}",
                CapacityCpuMillis = 4000,
                CapacityMemoryMiB = 8192,
                MaxSandboxes = 10,
                AllocatedCpuMillis = 500,
                AllocatedMemoryMiB = 1024,
                ActiveSandboxes = 1
            },
            new SandboxNode
            {
                Name = "node-gvisor",
                Status = NodeStatus.Active,
                HealthStatus = NodeHealthStatus.Healthy,
                Region = "sg",
                LabelsJson = "{\"runtime\":\"gvisor\",\"tier\":\"secure\"}",
                CapacityCpuMillis = 4000,
                CapacityMemoryMiB = 8192,
                MaxSandboxes = 10
            }
        };

        // LeastAllocated chooses node-idle over node-busy
        var leastAllocated = scheduler.SelectNode(nodes, new SchedulingRequest(500, 512, new Dictionary<string, string> { ["runtime"] = "docker" }, Strategy: "LeastAllocated"));
        Assert.Equal("node-idle", leastAllocated.Name);

        // BinPacking chooses node-busy over node-idle
        var binPacked = scheduler.SelectNode(nodes, new SchedulingRequest(500, 512, new Dictionary<string, string> { ["runtime"] = "docker" }, Strategy: "BinPacking"));
        Assert.Equal("node-busy", binPacked.Name);

        // NodeSelector routes to gvisor node
        var gvisor = scheduler.SelectNode(nodes, new SchedulingRequest(500, 512, new Dictionary<string, string> { ["runtime"] = "gvisor" }));
        Assert.Equal("node-gvisor", gvisor.Name);

        // Default (8x overcommit) allows exceeding physical capacity up to 8x while picking the least-allocated node
        var overcommitted = scheduler.SelectNode(nodes, new SchedulingRequest(20000, 32768, new Dictionary<string, string> { ["runtime"] = "docker" }));
        Assert.Equal("node-idle", overcommitted.Name);

        // Exceeding default 8x overcommit (node-idle has 4000m * 8 = 32000m) throws SchedulingFailed conflict
        var exOverDefault = Assert.Throws<SandboxConflictException>(() =>
            scheduler.SelectNode(nodes, new SchedulingRequest(64000, 512)));
        Assert.Equal("SchedulingFailed", exOverDefault.Code);

        // Explicit 1:1 ratio enforces strict CPU/memory capacity and throws SchedulingFailed conflict
        var exStrict = Assert.Throws<SandboxConflictException>(() =>
            scheduler.SelectNode(nodes, new SchedulingRequest(4000, 512, new Dictionary<string, string> { ["runtime"] = "docker" }, CpuOvercommitRatio: 1.0, MemoryOvercommitRatio: 1.0)));
        Assert.Equal("SchedulingFailed", exStrict.Code);

        // Ratio <= 0 disables hard CPU/memory cap completely
        var unlimited = scheduler.SelectNode(nodes, new SchedulingRequest(
            64000,
            131072,
            new Dictionary<string, string> { ["runtime"] = "docker" },
            CpuOvercommitRatio: 0,
            MemoryOvercommitRatio: 0));
        Assert.Equal("node-idle", unlimited.Name);
    }

    [Fact]
    public void SelectNode_SupportsMultiValuePoolLabels_AndSingleInstancePhysicalFit()
    {
        var scheduler = new NodeScheduler();
        var nodes = new[]
        {
            new SandboxNode
            {
                Name = "hk-free-01",
                Status = NodeStatus.Active,
                HealthStatus = NodeHealthStatus.Healthy,
                Region = "hk",
                LabelsJson = "{\"pool\":\"free\"}",
                CapacityCpuMillis = 4000,
                CapacityMemoryMiB = 8192,
                MaxSandboxes = 30
            },
            new SandboxNode
            {
                Name = "hk-free-02",
                Status = NodeStatus.Active,
                HealthStatus = NodeHealthStatus.Healthy,
                Region = "hk",
                LabelsJson = "{\"pool\":\"free,paid\",\"tier\":\"compute-xl\"}",
                CapacityCpuMillis = 48000,
                CapacityMemoryMiB = 65536,
                MaxSandboxes = 98
            }
        };

        // Multi-value pool label matches paid requests
        var paidNode = scheduler.SelectNode(nodes, new SchedulingRequest(
            RequestedCpuMillis: 16000,
            RequestedMemoryMiB: 32768,
            NodeSelector: new Dictionary<string, string> { ["pool"] = "paid" },
            EnforceSingleInstanceFitsNode: true));
        Assert.Equal("hk-free-02", paidNode.Name);

        // Even for free pool, single-instance physical fit skips the 4C node for a 16C request
        var largeFree = scheduler.SelectNode(nodes, new SchedulingRequest(
            RequestedCpuMillis: 16000,
            RequestedMemoryMiB: 32768,
            NodeSelector: new Dictionary<string, string> { ["pool"] = "free" },
            EnforceSingleInstanceFitsNode: true));
        Assert.Equal("hk-free-02", largeFree.Name);

        // Exceeding every node's physical capacity fails when EnforceSingleInstanceFitsNode is set
        var exTooBig = Assert.Throws<SandboxConflictException>(() =>
            scheduler.SelectNode(nodes, new SchedulingRequest(
                RequestedCpuMillis: 64000,
                RequestedMemoryMiB: 32768,
                NodeSelector: new Dictionary<string, string> { ["pool"] = "paid" },
                EnforceSingleInstanceFitsNode: true)));
        Assert.Equal("SchedulingFailed", exTooBig.Code);
    }

    [Fact]
    public void TemplateRenderer_SubstitutesVariables_ValidatesConstraints_AndExtractsSecrets()
    {
        var specs = new List<TemplateParameterSpec>
        {
            new() { Name = "ENV_MODE", Required = true, AllowedValues = ["dev", "staging", "prod"] },
            new() { Name = "GREETING", DefaultValue = "Hello" },
            new() { Name = "DB_PASSWORD", Required = true, IsSecret = true }
        };

        var result = TemplateRenderer.Render(
            specs,
            envTemplates: new Dictionary<string, string> { ["APP_ENV"] = "{{ENV_MODE}}", ["PWD"] = "{{DB_PASSWORD}}" },
            fileTemplates: [new TemplateFileSpec { Path = "/app/config.txt", ContentTemplate = "{{GREETING}} {{INSTANCE_SLUG}} ({{TENANT_SLUG}})" }],
            suppliedParameters: new Dictionary<string, string> { ["ENV_MODE"] = "staging", ["DB_PASSWORD"] = "s3cr3t" },
            extraEnv: new Dictionary<string, string> { ["CUSTOM"] = "1" },
            builtInContext: new Dictionary<string, string> { ["INSTANCE_SLUG"] = "demo-1", ["TENANT_SLUG"] = "acme" });

        Assert.Equal("staging", result.Env["APP_ENV"]);
        Assert.Equal("s3cr3t", result.Env["PWD"]);
        Assert.Equal("1", result.Env["CUSTOM"]);
        Assert.Single(result.Files);
        Assert.Equal("/app/config.txt", result.Files[0].Path);
        Assert.Equal("Hello demo-1 (acme)", result.Files[0].Content);
        Assert.Equal("s3cr3t", result.SecretParameters["DB_PASSWORD"]);

        // Missing required param fails validation
        Assert.Throws<SandboxValidationException>(() => TemplateRenderer.Render(
            specs, null, null, new Dictionary<string, string> { ["ENV_MODE"] = "dev" }, null, new Dictionary<string, string>()));

        // Disallowed enum value fails validation
        Assert.Throws<SandboxValidationException>(() => TemplateRenderer.Render(
            specs, null, null, new Dictionary<string, string> { ["ENV_MODE"] = "invalid", ["DB_PASSWORD"] = "x" }, null, new Dictionary<string, string>()));
    }

    [Fact]
    public void NodeScheduler_EnforcesLiveTelemetryFloors_AndControlPlaneResolvesPerPoolPolicies()
    {
        var scheduler = new NodeScheduler();
        var lowMemNode = new SandboxNode
        {
            Name = "hk-low-mem",
            BaseUrl = "http://n1:5237",
            Region = "hk",
            Status = NodeStatus.Active,
            HealthStatus = NodeHealthStatus.Healthy,
            CapacityCpuMillis = 48000,
            CapacityMemoryMiB = 65536,
            MaxSandboxes = 200,
            LabelsJson = """{"pool":"free,paid"}"""
        };
        var healthyNode = new SandboxNode
        {
            Name = "hk-healthy",
            BaseUrl = "http://n2:5237",
            Region = "hk",
            Status = NodeStatus.Active,
            HealthStatus = NodeHealthStatus.Healthy,
            CapacityCpuMillis = 40000,
            CapacityMemoryMiB = 65536,
            MaxSandboxes = 200,
            AllocatedCpuMillis = 8000,
            AllocatedMemoryMiB = 16384,
            ActiveSandboxes = 4,
            LabelsJson = """{"pool":"free,paid"}"""
        };

        var now = DateTimeOffset.UtcNow;
        var telemetry = new Dictionary<Guid, NodeTelemetrySnapshot>
        {
            [lowMemNode.Id] = new(65536, 512, 32768, 16384, 2.0, 500, now),
            [healthyNode.Id] = new(65536, 48000, 32768, 32768, 0.5, 800, now)
        };

        var selected = scheduler.SelectNode([lowMemNode, healthyNode], new SchedulingRequest(
            RequestedCpuMillis: 2000,
            RequestedMemoryMiB: 4096,
            LiveTelemetry: telemetry,
            MinAvailableMemoryMiB: 2048,
            MinAvailableDiskGiB: 20));
        Assert.Equal("hk-healthy", selected.Name);

        var opts = new OpenSandbox.ControlPlane.Options.ControlPlaneOptions
        {
            CpuOvercommitRatio = 8.0,
            MemoryOvercommitRatio = 8.0,
            SchedulingStrategy = "LeastAllocated",
            PoolPolicies = new Dictionary<string, OpenSandbox.ControlPlane.Options.PoolSchedulingPolicy>(StringComparer.OrdinalIgnoreCase)
            {
                ["free"] = new() { CpuOvercommitRatio = 16.0, MemoryOvercommitRatio = 16.0, Strategy = "BinPacking" },
                ["paid"] = new() { CpuOvercommitRatio = 2.0, MemoryOvercommitRatio = 2.0, Strategy = "LeastAllocated" }
            }
        };

        Assert.Equal((16.0, 16.0, "BinPacking"), opts.ResolveSchedulingPolicy("free"));
        Assert.Equal((2.0, 2.0, "LeastAllocated"), opts.ResolveSchedulingPolicy("PAID"));
        Assert.Equal((8.0, 8.0, "LeastAllocated"), opts.ResolveSchedulingPolicy("unknown"));
    }

    [Fact]
    public void NodeTelemetryRegistry_StoresExtendedHostMetricsAndFormatsSummary()
    {
        var registry = new NodeTelemetryRegistry();
        var nodeId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var snap = registry.Update(nodeId, new OpenSandbox.Contracts.NodeHostTelemetry
        {
            CpuCores = 16,
            CpuUsagePercent = 34.6,
            TotalMemoryMiB = 65536,
            AvailableMemoryMiB = 49152,
            TotalSwapMiB = 32768,
            AvailableSwapMiB = 31744,
            LoadAverage1m = 1.65,
            LoadAverage5m = 1.42,
            LoadAverage15m = 1.18,
            DiskTotalGiB = 1000,
            DiskAvailableGiB = 757,
            UptimeSeconds = 86400
        }, now);

        Assert.Equal(16, snap.CpuCores);
        Assert.Equal(34.6, snap.CpuUsagePercent);
        Assert.Equal(16384L, snap.UsedMemoryMiB);
        Assert.Equal(1024L, snap.UsedSwapMiB);
        Assert.Equal(243L, snap.DiskUsedGiB);
        Assert.Equal(snap, registry.GetFresh(nodeId, now.AddSeconds(10)));

        var formatted = NodeTelemetryRegistry.FormatHealthMessage(new OpenSandbox.Contracts.NodeHostTelemetry
        {
            CpuUsagePercent = 34.6,
            TotalMemoryMiB = 65536,
            AvailableMemoryMiB = 49152,
            TotalSwapMiB = 32768,
            AvailableSwapMiB = 31744,
            LoadAverage1m = 1.65,
            DiskTotalGiB = 1000,
            DiskAvailableGiB = 757
        });
        Assert.Contains("cpu=34.6%", formatted);
        Assert.Contains("mem=48.0/64.0GiB free", formatted);
        Assert.Contains("disk=757/1000GiB free", formatted);
        Assert.Contains("load=1.65", formatted);
    }
}
