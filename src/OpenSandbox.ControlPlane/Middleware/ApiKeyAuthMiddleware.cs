using System.Net.Http.Headers;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenSandbox.ControlPlane.Data;
using OpenSandbox.ControlPlane.Domain;
using OpenSandbox.ControlPlane.Options;
using OpenSandbox.ControlPlane.Services;

namespace OpenSandbox.ControlPlane.Middleware;

public sealed class ApiKeyAuthMiddleware(RequestDelegate next)
{
    public const string CallerItemKey = "ControlPlane.Caller";

    public async Task InvokeAsync(
        HttpContext context,
        ControlPlaneDbContext dbContext,
        IOptions<ControlPlaneOptions> optionsAccessor)
    {
        if (!(context.Request.Path.Value?.StartsWith("/api", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            await next(context);
            return;
        }

        var caller = await TryAuthenticateAsync(context, dbContext, optionsAccessor.Value, context.RequestAborted);
        if (caller == null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new
            {
                error = new
                {
                    code = "Unauthorized",
                    message = "Missing, revoked, expired, or invalid API key or OIDC bearer token."
                }
            });
            return;
        }

        context.Items[CallerItemKey] = caller;
        await next(context);
    }

    public static async Task<CallerIdentity?> TryAuthenticateAsync(
        HttpContext context,
        ControlPlaneDbContext dbContext,
        ControlPlaneOptions options,
        CancellationToken cancellationToken)
    {
        var rawKey = ExtractRawKey(context);
        if (!string.IsNullOrWhiteSpace(rawKey))
        {
            var apiKeyCaller = await TryAuthenticateApiKeyAsync(rawKey, dbContext, cancellationToken);
            if (apiKeyCaller != null)
            {
                return apiKeyCaller;
            }
        }

        if (options.Oidc.Enabled)
        {
            var oidcCaller = await TryAuthenticateOidcAsync(context, dbContext, options.Oidc, cancellationToken);
            if (oidcCaller != null)
            {
                return oidcCaller;
            }
        }

        return null;
    }

    private static async Task<CallerIdentity?> TryAuthenticateApiKeyAsync(
        string rawKey,
        ControlPlaneDbContext dbContext,
        CancellationToken cancellationToken)
    {
        var hash = ApiKeyHelper.ComputeHash(rawKey);
        var key = await dbContext.ApiKeys
            .Include(static x => x.Tenant)
            .FirstOrDefaultAsync(x => x.KeyHash == hash && !x.IsRevoked, cancellationToken);

        if (key == null || !ApiKeyHelper.FixedTimeEqualsHash(key.KeyHash, hash))
        {
            return null;
        }

        if (key.ExpiresAt.HasValue && key.ExpiresAt.Value <= DateTimeOffset.UtcNow)
        {
            return null;
        }

        if (key.TenantId.HasValue && (key.Tenant == null || !key.Tenant.IsEnabled))
        {
            return null;
        }

        key.LastUsedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);

        return new CallerIdentity(key.Id, key.Name, key.Role, key.TenantId);
    }

    private static async Task<CallerIdentity?> TryAuthenticateOidcAsync(
        HttpContext context,
        ControlPlaneDbContext dbContext,
        OidcAuthOptions oidc,
        CancellationToken cancellationToken)
    {
        var result = await context.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
        if (!result.Succeeded || result.Principal == null)
        {
            return null;
        }

        var principal = result.Principal;
        var actor = principal.FindFirstValue(oidc.ActorClaimType)
                    ?? principal.FindFirstValue(ClaimTypes.Email)
                    ?? principal.FindFirstValue("email")
                    ?? principal.FindFirstValue(ClaimTypes.NameIdentifier)
                    ?? principal.FindFirstValue("sub")
                    ?? "oidc-user";

        var roleClaim = principal.FindFirstValue(oidc.RoleClaimType)
                        ?? principal.FindFirstValue(ClaimTypes.Role)
                        ?? oidc.DefaultRole;
        if (!Enum.TryParse<PlatformRole>(roleClaim, ignoreCase: true, out var role))
        {
            role = Enum.TryParse<PlatformRole>(oidc.DefaultRole, ignoreCase: true, out var defaultRole)
                ? defaultRole
                : PlatformRole.Developer;
        }

        Guid? tenantId = null;
        var tenantClaim = principal.FindFirstValue(oidc.TenantClaimType);
        if (role != PlatformRole.PlatformAdmin || !string.IsNullOrWhiteSpace(tenantClaim))
        {
            var lookup = string.IsNullOrWhiteSpace(tenantClaim) ? oidc.DefaultTenantSlug : tenantClaim.Trim();
            Tenant? tenant = Guid.TryParse(lookup, out var parsedGuid)
                ? await dbContext.Tenants.AsNoTracking().FirstOrDefaultAsync(x => x.Id == parsedGuid && x.IsEnabled, cancellationToken)
                : await dbContext.Tenants.AsNoTracking().FirstOrDefaultAsync(x => x.Slug == lookup.ToLowerInvariant() && x.IsEnabled, cancellationToken);

            if (tenant == null)
            {
                return null;
            }

            tenantId = tenant.Id;
        }

        return new CallerIdentity(Guid.Empty, $"oidc:{actor}", role, tenantId);
    }

    public static CallerIdentity GetRequiredCaller(HttpContext context)
    {
        if (context.Items.TryGetValue(CallerItemKey, out var value) && value is CallerIdentity caller)
        {
            return caller;
        }

        throw new InvalidOperationException("Authenticated caller identity is missing.");
    }

    private static string? ExtractRawKey(HttpContext context)
    {
        if (context.Request.Headers.TryGetValue("OPEN-SANDBOX-API-KEY", out var apiKey)
            || context.Request.Headers.TryGetValue("OPEN_SANDBOX_API_KEY", out apiKey))
        {
            var val = apiKey.ToString().Trim();
            if (!string.IsNullOrEmpty(val))
            {
                return val;
            }
        }

        var auth = context.Request.Headers.Authorization.ToString();
        if (!string.IsNullOrWhiteSpace(auth)
            && AuthenticationHeaderValue.TryParse(auth, out var parsed)
            && string.Equals(parsed.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(parsed.Parameter))
        {
            return parsed.Parameter.Trim();
        }

        // Browser WebSocket API cannot set custom Authorization/API-key headers during upgrade handshake.
        if (context.WebSockets.IsWebSocketRequest)
        {
            var queryKey = context.Request.Query["api_key"].ToString().Trim();
            if (!string.IsNullOrEmpty(queryKey))
            {
                return queryKey;
            }
        }

        return null;
    }
}
