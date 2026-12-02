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
}
