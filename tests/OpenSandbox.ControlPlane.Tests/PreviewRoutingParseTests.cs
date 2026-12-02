using OpenSandbox.ControlPlane.Options;
using OpenSandbox.ControlPlane.Services;

namespace OpenSandbox.ControlPlane.Tests;

/// <summary>
/// Parsing rules of <see cref="PreviewRoutingService.TryParseSubdomainHost"/> (design/cloud/01 §6.2.1):
/// the first dash-separated segment, when purely numeric, is the port and the rest is the name;
/// otherwise the whole label is the name and the port defaults to 8080.
/// </summary>
public sealed class PreviewRoutingParseTests
{
    private static PreviewRoutingService CreateService()
    {
        var options = new ControlPlaneOptions();
        options.BootstrapAdminApiKey = "test-key";
        options.Preview.BaseDomain = "sandbox.corp.internal";
        return new PreviewRoutingService(Microsoft.Extensions.Options.Options.Create(options));
    }

    [Theory]
    // port-prefixed forms
    [InlineData("8080-x7k2p9m4q1.sandbox.corp.internal", 8080, "x7k2p9m4q1")]
    [InlineData("3000-alpha-vite.sandbox.corp.internal", 3000, "alpha-vite")]
    [InlineData("1-a.sandbox.corp.internal", 1, "a")]
    [InlineData("65535-a.sandbox.corp.internal", 65535, "a")]
    // bare forms default to 8080
    [InlineData("x7k2p9m4q1.sandbox.corp.internal", 8080, "x7k2p9m4q1")]
    [InlineData("alpha-vite.sandbox.corp.internal", 8080, "alpha-vite")]
    // names may contain dashes and digits (just not a leading numeric segment)
    [InlineData("my-cool-sandbox-2.sandbox.corp.internal", 8080, "my-cool-sandbox-2")]
    [InlineData("3000-my-cool-sandbox-2.sandbox.corp.internal", 3000, "my-cool-sandbox-2")]
    public void TryParseSubdomainHost_ValidForms(string host, int expectedPort, string expectedSlug)
    {
        var service = CreateService();
        Assert.True(service.TryParseSubdomainHost(host, out var slug, out var port));
        Assert.Equal(expectedPort, port);
        Assert.Equal(expectedSlug, slug);
    }

    [Theory]
    // pure digits can never be a name (they are always read as a port)
    [InlineData("8080.sandbox.corp.internal")]
    // numeric prefix with empty name
    [InlineData("8080-.sandbox.corp.internal")]
    // port out of range is rejected, not reinterpreted as a name
    [InlineData("65536-x.sandbox.corp.internal")]
    [InlineData("99999-x.sandbox.corp.internal")]
    // not under the base domain at all
    [InlineData("x7k2p9m4q1.other.internal")]
    [InlineData("sandbox.corp.internal")]
    // two-level nested labels are not covered by the wildcard certificate and never parse
    [InlineData("a.b.sandbox.corp.internal")]
    [InlineData("")]
    [InlineData(null)]
    public void TryParseSubdomainHost_RejectedForms(string? host)
    {
        var service = CreateService();
        Assert.False(service.TryParseSubdomainHost(host, out _, out _));
    }
}
