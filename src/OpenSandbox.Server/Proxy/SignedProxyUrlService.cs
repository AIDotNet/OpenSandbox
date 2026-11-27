using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using OpenSandbox.Server.Options;

namespace OpenSandbox.Server.Proxy;

public sealed class SignedProxyUrlService
{
    private const string ExpiresQueryKey = "ose";
    private const string SignatureQueryKey = "oss";
    private const string CookieName = "opensandbox_proxy_auth";

    private readonly byte[] _signingKey;
    private readonly int _lifetimeMinutes;
    private readonly string? _subdomainScheme;

    public SignedProxyUrlService(IOptions<OpenSandboxServerOptions> options)
    {
        var value = options.Value;
        var secret = !string.IsNullOrWhiteSpace(value.Proxy.SignedUrlSecret)
            ? value.Proxy.SignedUrlSecret
            : value.Tokens.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(secret))
        {
            secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        }

        _signingKey = Encoding.UTF8.GetBytes(secret);
        _lifetimeMinutes = Math.Max(1, value.Proxy.SignedUrlLifetimeMinutes);
        SubdomainBaseDomain = NormalizeBaseDomain(value.Proxy.SubdomainBaseDomain);
        _subdomainScheme = string.IsNullOrWhiteSpace(value.Proxy.SubdomainScheme)
            ? null
            : value.Proxy.SubdomainScheme.Trim().ToLowerInvariant();
    }

    public string? SubdomainBaseDomain { get; }

    public SignedProxyAccess CreateAccess(HttpContext httpContext, string sandboxId, int port)
    {
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(_lifetimeMinutes);
        var expiresUnixTimeSeconds = expiresAt.ToUnixTimeSeconds();

        if (!string.IsNullOrWhiteSpace(SubdomainBaseDomain))
        {
            var scope = BuildSubdomainScope(sandboxId, port);
            var signature = ComputeSignature(scope, expiresUnixTimeSeconds);
            var scheme = _subdomainScheme ?? httpContext.Request.Scheme;
            var hostPortSuffix = ResolvePublicPortSuffix(httpContext.Request.Host, scheme);
            var subdomainHost = $"{port}-{sandboxId}.{SubdomainBaseDomain}{hostPortSuffix}";
            var relativePathAndQuery = $"/?{ExpiresQueryKey}={expiresUnixTimeSeconds}&{SignatureQueryKey}={signature}";
            return new SignedProxyAccess(
                relativePathAndQuery,
                $"{scheme}://{subdomainHost}{relativePathAndQuery}",
                $"{subdomainHost}{relativePathAndQuery}",
                expiresAt);
        }

        var basePath = $"{httpContext.Request.PathBase}/v1/sandboxes/{Uri.EscapeDataString(sandboxId)}/proxy/{port}";
        var pathSignature = ComputeSignature(basePath, expiresUnixTimeSeconds);
        var pathRelative = $"{basePath}/?{ExpiresQueryKey}={expiresUnixTimeSeconds}&{SignatureQueryKey}={pathSignature}";

        return new SignedProxyAccess(
            pathRelative,
            $"{httpContext.Request.Scheme}://{httpContext.Request.Host}{pathRelative}",
            $"{httpContext.Request.Host}{pathRelative}",
            expiresAt);
    }

    public bool TryAuthorize(HttpContext httpContext)
    {
        if (!TryGetProxyBasePath(httpContext.Request.PathBase, httpContext.Request.Path, out var basePath))
        {
            return false;
        }

        return TryAuthorizeScope(httpContext, basePath, cookiePath: basePath);
    }

    public bool TryAuthorizeSubdomain(HttpContext httpContext, string sandboxId, int port)
    {
        var scope = BuildSubdomainScope(sandboxId, port);
        return TryAuthorizeScope(httpContext, scope, cookiePath: "/");
    }

    public bool TryParseSubdomainHost(string? host, out string sandboxId, out int port)
    {
        sandboxId = string.Empty;
        port = 0;

        if (string.IsNullOrWhiteSpace(SubdomainBaseDomain) || string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var normalizedHost = host.Trim().TrimEnd('.').ToLowerInvariant();
        var suffix = "." + SubdomainBaseDomain;
        if (!normalizedHost.EndsWith(suffix, StringComparison.Ordinal))
        {
            return false;
        }

        var label = normalizedHost[..^suffix.Length];
        if (string.IsNullOrWhiteSpace(label) || label.Contains('.'))
        {
            return false;
        }

        var dashIndex = label.IndexOf('-');
        if (dashIndex <= 0 || dashIndex >= label.Length - 1)
        {
            return false;
        }

        var portPart = label[..dashIndex];
        var idPart = label[(dashIndex + 1)..];
        if (!int.TryParse(portPart, out var parsedPort) || parsedPort is < 1 or > 65535 || string.IsNullOrWhiteSpace(idPart))
        {
            return false;
        }

        port = parsedPort;
        sandboxId = idPart;
        return true;
    }

    private bool TryAuthorizeScope(HttpContext httpContext, string scope, string cookiePath)
    {
        if (!TryValidateFromQuery(httpContext, scope, out _)
            && !TryValidateFromCookie(httpContext, scope, out _))
        {
            return false;
        }

        // Fixed sliding window from current UTC time (does not cumulatively extend past now + lifetime).
        var renewedExpiresAt = DateTimeOffset.UtcNow.AddMinutes(_lifetimeMinutes);
        AppendCookie(httpContext, scope, cookiePath, renewedExpiresAt);
        httpContext.Items["OpenSandbox.ProxySignedExpiresAt"] = renewedExpiresAt;
        RemoveAuthQueryParameters(httpContext);
        return true;
    }

    private bool TryValidateFromQuery(HttpContext httpContext, string scope, out DateTimeOffset expiresAt)
    {
        expiresAt = default;
        var expiresRaw = httpContext.Request.Query[ExpiresQueryKey].ToString();
        var signature = httpContext.Request.Query[SignatureQueryKey].ToString();
        return TryValidateSignature(scope, expiresRaw, signature, out expiresAt);
    }

    private bool TryValidateFromCookie(HttpContext httpContext, string scope, out DateTimeOffset expiresAt)
    {
        expiresAt = default;
        if (!httpContext.Request.Cookies.TryGetValue(CookieName, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var parts = value.Split('.', 2, StringSplitOptions.TrimEntries);
        return parts.Length == 2 && TryValidateSignature(scope, parts[0], parts[1], out expiresAt);
    }

    private bool TryValidateSignature(string scope, string expiresRaw, string signature, out DateTimeOffset expiresAt)
    {
        expiresAt = default;
        if (string.IsNullOrWhiteSpace(expiresRaw)
            || string.IsNullOrWhiteSpace(signature)
            || !long.TryParse(expiresRaw, out var expiresUnixTimeSeconds))
        {
            return false;
        }

        expiresAt = DateTimeOffset.FromUnixTimeSeconds(expiresUnixTimeSeconds);
        if (expiresAt <= DateTimeOffset.UtcNow)
        {
            return false;
        }

        var expectedSignature = ComputeSignature(scope, expiresUnixTimeSeconds);
        return signature.Length == expectedSignature.Length
               && CryptographicOperations.FixedTimeEquals(
                   Encoding.ASCII.GetBytes(signature),
                   Encoding.ASCII.GetBytes(expectedSignature));
    }

    private void AppendCookie(HttpContext httpContext, string scope, string cookiePath, DateTimeOffset expiresAt)
    {
        var expiresUnixTimeSeconds = expiresAt.ToUnixTimeSeconds();
        var signature = ComputeSignature(scope, expiresUnixTimeSeconds);
        var value = $"{expiresUnixTimeSeconds}.{signature}";

        httpContext.Response.Cookies.Append(CookieName, value, new CookieOptions
        {
            HttpOnly = true,
            IsEssential = true,
            Path = cookiePath,
            Secure = httpContext.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Expires = expiresAt
        });
    }

    private static void RemoveAuthQueryParameters(HttpContext httpContext)
    {
        if (!httpContext.Request.Query.ContainsKey(ExpiresQueryKey)
            && !httpContext.Request.Query.ContainsKey(SignatureQueryKey))
        {
            return;
        }

        var pairs = new List<KeyValuePair<string, string?>>();
        foreach (var pair in httpContext.Request.Query)
        {
            if (string.Equals(pair.Key, ExpiresQueryKey, StringComparison.Ordinal)
                || string.Equals(pair.Key, SignatureQueryKey, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var value in pair.Value)
            {
                pairs.Add(new KeyValuePair<string, string?>(pair.Key, value));
            }
        }

        httpContext.Request.QueryString = QueryString.Create(pairs);
    }

    private string ComputeSignature(string scope, long expiresUnixTimeSeconds)
    {
        using var hmac = new HMACSHA256(_signingKey);
        var payload = Encoding.UTF8.GetBytes($"{scope}|{expiresUnixTimeSeconds}");
        return Convert.ToHexString(hmac.ComputeHash(payload)).ToLowerInvariant();
    }

    private static string BuildSubdomainScope(string sandboxId, int port)
        => $"subdomain:{sandboxId.ToLowerInvariant()}:{port}";

    private static string? NormalizeBaseDomain(string? domain)
    {
        if (string.IsNullOrWhiteSpace(domain))
        {
            return null;
        }

        return domain.Trim().Trim('.').ToLowerInvariant();
    }

    private static string ResolvePublicPortSuffix(HostString host, string scheme)
    {
        if (!host.Port.HasValue)
        {
            return string.Empty;
        }

        var isDefault = (string.Equals(scheme, "http", StringComparison.OrdinalIgnoreCase) && host.Port.Value == 80)
                        || (string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase) && host.Port.Value == 443);
        return isDefault ? string.Empty : $":{host.Port.Value}";
    }

    private static bool TryGetProxyBasePath(PathString pathBase, PathString path, out string basePath)
    {
        basePath = string.Empty;
        var value = path.Value;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var segments = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 5
            || !string.Equals(segments[0], "v1", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(segments[1], "sandboxes", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(segments[3], "proxy", StringComparison.OrdinalIgnoreCase)
            || !int.TryParse(segments[4], out _))
        {
            return false;
        }

        basePath = $"{pathBase}/{string.Join('/', segments.Take(5))}";
        return true;
    }
}

public readonly record struct SignedProxyAccess(
    string RelativePathAndQuery,
    string AbsoluteUrl,
    string EndpointAddress,
    DateTimeOffset ExpiresAt);
