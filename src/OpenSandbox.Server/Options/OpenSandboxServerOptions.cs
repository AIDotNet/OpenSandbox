namespace OpenSandbox.Server.Options;

public sealed class OpenSandboxServerOptions
{
    public const string SectionName = "OpenSandbox";

    public List<string> Tokens { get; set; } = new();
    public int CleanupIntervalSeconds { get; set; } = 30;
    public string ProxyUpstreamHost { get; set; } = "127.0.0.1";
    public string? EndpointHost { get; set; }
    public bool EnableEventSync { get; set; } = true;
    public ProxyOptions Proxy { get; set; } = new();
}

public sealed class ProxyOptions
{
    public int ActivityTimeoutMinutes { get; set; } = 10;
    public int SignedUrlLifetimeMinutes { get; set; } = 10;
    public string? SignedUrlSecret { get; set; }

    /// <summary>
    /// Optional wildcard base domain for subdomain preview routing (e.g. "sandbox.internal.example.com").
    /// When configured, proxied endpoints are issued as "{scheme}://{port}-{sandboxId}.{SubdomainBaseDomain}/"
    /// and routed by SubdomainProxyMiddleware without path-prefix rewriting.
    /// </summary>
    public string? SubdomainBaseDomain { get; set; }

    /// <summary>
    /// Optional scheme override ("http" or "https") when generating subdomain preview URLs.
    /// Defaults to the incoming request scheme.
    /// </summary>
    public string? SubdomainScheme { get; set; }
}
