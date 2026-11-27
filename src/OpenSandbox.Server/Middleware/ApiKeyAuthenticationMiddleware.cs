using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using OpenSandbox.Server.Options;
using OpenSandbox.Server.Proxy;

namespace OpenSandbox.Server.Middleware;

public sealed class ApiKeyAuthenticationMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(
        HttpContext context,
        IOptions<OpenSandboxServerOptions> optionsAccessor,
        SignedProxyUrlService signedProxyUrlService)
    {
        if (!(context.Request.Path.Value?.StartsWith("/v1", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            await next(context);
            return;
        }

        if (signedProxyUrlService.TryAuthorize(context))
        {
            await next(context);
            return;
        }

        var options = optionsAccessor.Value;
        if (TryAuthorizeTokenHeaders(context, options))
        {
            await next(context);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new
        {
            error = new
            {
                code = "Unauthorized",
                message = "Missing or invalid API key or bearer token."
            }
        });
    }

    internal static bool TryAuthorizeTokenHeaders(HttpContext context, OpenSandboxServerOptions options)
    {
        if (options.Tokens.Count == 0)
        {
            return true;
        }

        if (TryReadApiKey(context, options.Tokens, out var apiKey))
        {
            context.Items["OpenSandbox.AuthHeaderName"] = "OPEN-SANDBOX-API-KEY";
            context.Items["OpenSandbox.AuthHeaderValue"] = apiKey;
            return true;
        }

        if (TryReadBearer(context, options.Tokens, out var bearerHeader))
        {
            context.Items["OpenSandbox.AuthHeaderName"] = "Authorization";
            context.Items["OpenSandbox.AuthHeaderValue"] = bearerHeader;
            return true;
        }

        return false;
    }

    private static bool TryReadApiKey(HttpContext context, IReadOnlyCollection<string> tokens, out string apiKey)
    {
        apiKey = string.Empty;
        if (!context.Request.Headers.TryGetValue("OPEN-SANDBOX-API-KEY", out var headerValue)
            && !context.Request.Headers.TryGetValue("OPEN_SANDBOX_API_KEY", out headerValue))
        {
            return false;
        }

        var value = headerValue.ToString();
        if (MatchesAnyTokenConstantTime(tokens, value))
        {
            apiKey = value;
            return true;
        }

        return false;
    }

    private static bool TryReadBearer(HttpContext context, IReadOnlyCollection<string> tokens, out string bearerHeader)
    {
        bearerHeader = string.Empty;
        var authorization = context.Request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(authorization))
        {
            return false;
        }

        if (!AuthenticationHeaderValue.TryParse(authorization, out var header)
            || !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(header.Parameter))
        {
            return false;
        }

        if (MatchesAnyTokenConstantTime(tokens, header.Parameter))
        {
            bearerHeader = $"Bearer {header.Parameter}";
            return true;
        }

        return false;
    }

    private static bool MatchesAnyTokenConstantTime(IReadOnlyCollection<string> tokens, string candidate)
    {
        var candidateHash = SHA256.HashData(Encoding.UTF8.GetBytes(candidate));
        var matched = false;
        foreach (var token in tokens)
        {
            var tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            if (CryptographicOperations.FixedTimeEquals(candidateHash, tokenHash))
            {
                matched = true;
            }
        }

        return matched;
    }
}
