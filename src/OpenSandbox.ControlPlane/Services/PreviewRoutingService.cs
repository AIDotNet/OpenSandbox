using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenSandbox.ControlPlane.Data;
using OpenSandbox.ControlPlane.Options;

namespace OpenSandbox.ControlPlane.Services;

public sealed record CachedPreviewRoute(
    Guid InstanceId,
    string InstanceSlug,
    Guid TenantId,
    Guid NodeId,
    string NodeBaseUrl,
    string NodeApiTokenCipherText,
    string SandboxId);

public sealed record PreviewAccessResult(string Url, string HostOrPath, DateTimeOffset ExpiresAt);

public sealed class PreviewRoutingService
{
    private const string ExpiresQueryKey = "ose";
    private const string SignatureQueryKey = "oss";
    private const string CookieName = "opensandbox_cp_preview";

    private readonly byte[] _signingKey;
    private readonly int _lifetimeMinutes;
    private readonly string? _schemeOverride;
    private readonly ConcurrentDictionary<string, CachedPreviewRoute> _routeCache = new(StringComparer.OrdinalIgnoreCase);

    public PreviewRoutingService(IOptions<ControlPlaneOptions> optionsAccessor)
    {
        var preview = optionsAccessor.Value.Preview;
        var secret = !string.IsNullOrWhiteSpace(preview.SigningSecret)
            ? preview.SigningSecret
            : optionsAccessor.Value.BootstrapAdminApiKey;
        if (string.IsNullOrWhiteSpace(secret))
        {
            secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        }

        _signingKey = Encoding.UTF8.GetBytes(secret);
        _lifetimeMinutes = Math.Max(1, preview.SignedUrlLifetimeMinutes);
        BaseDomain = string.IsNullOrWhiteSpace(preview.BaseDomain)
            ? null
            : preview.BaseDomain.Trim().Trim('.').ToLowerInvariant();
        _schemeOverride = string.IsNullOrWhiteSpace(preview.Scheme)
            ? null
            : preview.Scheme.Trim().ToLowerInvariant();
    }

    public string? BaseDomain { get; }

    public void SetRoute(CachedPreviewRoute route)
    {
        _routeCache[route.InstanceSlug] = route;
    }

    public void EvictRoute(string instanceSlug)
    {
        _routeCache.TryRemove(instanceSlug, out _);
    }

    public async Task<CachedPreviewRoute?> ResolveRouteAsync(
        string instanceSlug,
        ControlPlaneDbContext dbContext,
        CancellationToken cancellationToken)
    {
        if (_routeCache.TryGetValue(instanceSlug, out var cached))
        {
            return cached;
        }

        var instance = await dbContext.Instances
            .AsNoTracking()
            .Include(static x => x.Node)
            .FirstOrDefaultAsync(x => x.Slug == instanceSlug, cancellationToken);
        if (instance?.Node == null || string.IsNullOrWhiteSpace(instance.SandboxId))
        {
            return null;
        }

        var route = new CachedPreviewRoute(
            instance.Id,
            instance.Slug,
            instance.TenantId,
            instance.NodeId,
            instance.Node.BaseUrl,
            instance.Node.ApiTokenCipherText,
            instance.SandboxId);
        _routeCache[instance.Slug] = route;
        return route;
    }

    public PreviewAccessResult CreatePreviewAccess(HttpContext httpContext, string instanceSlug, int port)
    {
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(_lifetimeMinutes);
        var expiresUnix = expiresAt.ToUnixTimeSeconds();
        var scope = BuildScope(instanceSlug, port);
        var signature = ComputeSignature(scope, expiresUnix);

        if (!string.IsNullOrWhiteSpace(BaseDomain))
        {
            var scheme = _schemeOverride ?? httpContext.Request.Scheme;
            var portSuffix = ResolvePortSuffix(httpContext.Request.Host, scheme);
            var host = $"{port}-{instanceSlug}.{BaseDomain}{portSuffix}";
            var url = $"{scheme}://{host}/?{ExpiresQueryKey}={expiresUnix}&{SignatureQueryKey}={signature}";
            return new PreviewAccessResult(url, host, expiresAt);
        }

        var basePath = $"{httpContext.Request.PathBase}/preview/{Uri.EscapeDataString(instanceSlug)}/{port}";
        var rel = $"{basePath}/?{ExpiresQueryKey}={expiresUnix}&{SignatureQueryKey}={signature}";
        var fullUrl = $"{httpContext.Request.Scheme}://{httpContext.Request.Host}{rel}";
        return new PreviewAccessResult(fullUrl, rel, expiresAt);
    }

    public bool TryParseSubdomainHost(string? host, out string instanceSlug, out int port)
    {
        instanceSlug = string.Empty;
        port = 0;

        if (string.IsNullOrWhiteSpace(BaseDomain) || string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        var suffix = "." + BaseDomain;
        if (!normalized.EndsWith(suffix, StringComparison.Ordinal))
        {
            return false;
        }

        var label = normalized[..^suffix.Length];
        if (string.IsNullOrWhiteSpace(label) || label.Contains('.'))
        {
            return false;
        }

        // Unified parsing rule (design/cloud/01 §6.2.1): the first dash-separated segment, when purely
        // numeric, is the port and the rest is the name; otherwise the whole label is the name and the
        // port defaults to 8080. Names starting with digits are therefore not representable.
        var dashIndex = label.IndexOf('-');
        var firstSegment = dashIndex < 0 ? label : label[..dashIndex];

        if (firstSegment.Length > 0 && firstSegment.All(char.IsAsciiDigit))
        {
            if (dashIndex < 0 || dashIndex >= label.Length - 1)
            {
                return false;
            }

            if (!int.TryParse(firstSegment, out var parsedPort) || parsedPort is < 1 or > 65535)
            {
                return false;
            }

            port = parsedPort;
            instanceSlug = label[(dashIndex + 1)..];
            return true;
        }

        if (label.All(char.IsAsciiDigit))
        {
            return false;
        }

        port = 8080;
        instanceSlug = label;
        return true;
    }

    public bool TryAuthorizePreview(HttpContext httpContext, string instanceSlug, int port, string cookiePath)
    {
        var scope = BuildScope(instanceSlug, port);
        if (!TryValidateFromQuery(httpContext, scope) && !TryValidateFromCookie(httpContext, scope))
        {
            return false;
        }

        var renewed = DateTimeOffset.UtcNow.AddMinutes(_lifetimeMinutes);
        AppendCookie(httpContext, scope, cookiePath, renewed);
        StripAuthQuery(httpContext);
        return true;
    }

    private bool TryValidateFromQuery(HttpContext httpContext, string scope)
    {
        var exp = httpContext.Request.Query[ExpiresQueryKey].ToString();
        var sig = httpContext.Request.Query[SignatureQueryKey].ToString();
        return TryValidateSignature(scope, exp, sig);
    }

    private bool TryValidateFromCookie(HttpContext httpContext, string scope)
    {
        if (!httpContext.Request.Cookies.TryGetValue(CookieName, out var cookie) || string.IsNullOrWhiteSpace(cookie))
        {
            return false;
        }

        var parts = cookie.Split('.', 2, StringSplitOptions.TrimEntries);
        return parts.Length == 2 && TryValidateSignature(scope, parts[0], parts[1]);
    }

    private bool TryValidateSignature(string scope, string expiresRaw, string signature)
    {
        if (string.IsNullOrWhiteSpace(expiresRaw)
            || string.IsNullOrWhiteSpace(signature)
            || !long.TryParse(expiresRaw, out var expiresUnix))
        {
            return false;
        }

        if (DateTimeOffset.FromUnixTimeSeconds(expiresUnix) <= DateTimeOffset.UtcNow)
        {
            return false;
        }

        var expected = ComputeSignature(scope, expiresUnix);
        return signature.Length == expected.Length
               && CryptographicOperations.FixedTimeEquals(
                   Encoding.ASCII.GetBytes(signature),
                   Encoding.ASCII.GetBytes(expected));
    }

    private void AppendCookie(HttpContext httpContext, string scope, string cookiePath, DateTimeOffset expiresAt)
    {
        var exp = expiresAt.ToUnixTimeSeconds();
        var sig = ComputeSignature(scope, exp);
        httpContext.Response.Cookies.Append(CookieName, $"{exp}.{sig}", new CookieOptions
        {
            HttpOnly = true,
            IsEssential = true,
            Path = cookiePath,
            Secure = httpContext.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Expires = expiresAt
        });
    }

    private static void StripAuthQuery(HttpContext httpContext)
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

            foreach (var v in pair.Value)
            {
                pairs.Add(new KeyValuePair<string, string?>(pair.Key, v));
            }
        }

        httpContext.Request.QueryString = QueryString.Create(pairs);
    }

    private string ComputeSignature(string scope, long expiresUnix)
    {
        using var hmac = new HMACSHA256(_signingKey);
        var payload = Encoding.UTF8.GetBytes($"{scope}|{expiresUnix}");
        return Convert.ToHexString(hmac.ComputeHash(payload)).ToLowerInvariant();
    }

    private static string BuildScope(string instanceSlug, int port) => $"preview:{instanceSlug.ToLowerInvariant()}:{port}";

    private static string ResolvePortSuffix(HostString host, string scheme)
    {
        if (!host.Port.HasValue)
        {
            return string.Empty;
        }

        var isDefault = (string.Equals(scheme, "http", StringComparison.OrdinalIgnoreCase) && host.Port.Value == 80)
                        || (string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase) && host.Port.Value == 443);
        return isDefault ? string.Empty : $":{host.Port.Value}";
    }
}
