using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using OpenSandbox.Abstractions;
using OpenSandbox.Abstractions.Services;

namespace OpenSandbox.Runtime.Docker.Storage;

/// <summary>
/// Minimal zero-dependency S3-compatible HTTP client implementing AWS Signature Version 4 (SigV4).
/// Compatible with AWS S3, Aliyun OSS (S3 endpoint), Cloudflare R2, MinIO, and RustFS.
/// </summary>
public sealed class S3SigV4Client : IDisposable
{
    private const string EmptySha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;

    public S3SigV4Client(TimeSpan? timeout = null)
    {
        _httpClient = new HttpClient
        {
            Timeout = timeout ?? TimeSpan.FromMinutes(5)
        };
        _ownsClient = true;
    }

    internal S3SigV4Client(HttpClient httpClient, bool ownsClient = false)
    {
        _httpClient = httpClient;
        _ownsClient = ownsClient;
    }

    public async Task PutObjectAsync(
        VolumeS3Target target,
        string objectKey,
        byte[] content,
        string contentType,
        CancellationToken cancellationToken)
    {
        var uri = BuildObjectUri(target, objectKey);
        using var request = CreateSignedRequest(
            HttpMethod.Put,
            uri,
            target,
            content,
            contentType,
            DateTimeOffset.UtcNow);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await ReadErrorBodyAsync(response, cancellationToken);
            throw new SandboxException(
                "S3UploadFailed",
                $"S3 PUT '{objectKey}' failed with HTTP {(int)response.StatusCode}: {body}",
                502);
        }
    }

    public async Task<byte[]?> GetObjectAsync(
        VolumeS3Target target,
        string objectKey,
        CancellationToken cancellationToken)
    {
        var uri = BuildObjectUri(target, objectKey);
        using var request = CreateSignedRequest(
            HttpMethod.Get,
            uri,
            target,
            payload: null,
            contentType: null,
            DateTimeOffset.UtcNow);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var body = await ReadErrorBodyAsync(response, cancellationToken);
            throw new SandboxException(
                "S3DownloadFailed",
                $"S3 GET '{objectKey}' failed with HTTP {(int)response.StatusCode}: {body}",
                502);
        }

        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    public async Task DeleteObjectAsync(
        VolumeS3Target target,
        string objectKey,
        CancellationToken cancellationToken)
    {
        var uri = BuildObjectUri(target, objectKey);
        using var request = CreateSignedRequest(
            HttpMethod.Delete,
            uri,
            target,
            payload: null,
            contentType: null,
            DateTimeOffset.UtcNow);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        if (!response.IsSuccessStatusCode)
        {
            var body = await ReadErrorBodyAsync(response, cancellationToken);
            throw new SandboxException(
                "S3DeleteFailed",
                $"S3 DELETE '{objectKey}' failed with HTTP {(int)response.StatusCode}: {body}",
                502);
        }
    }

    internal static Uri BuildObjectUri(VolumeS3Target target, string objectKey)
    {
        if (string.IsNullOrWhiteSpace(target.Endpoint))
        {
            throw new SandboxValidationException("S3 endpoint is required.");
        }

        if (string.IsNullOrWhiteSpace(target.Bucket))
        {
            throw new SandboxValidationException("S3 bucket is required.");
        }

        var endpointRaw = target.Endpoint.Trim();
        if (!endpointRaw.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !endpointRaw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            endpointRaw = $"https://{endpointRaw}";
        }

        if (!Uri.TryCreate(endpointRaw.TrimEnd('/'), UriKind.Absolute, out var baseUri))
        {
            throw new SandboxValidationException($"Invalid S3 endpoint URI '{target.Endpoint}'.");
        }

        var bucket = target.Bucket.Trim().Trim('/');
        var encodedKey = EncodeObjectKeyPath(objectKey);

        if (target.UsePathStyle)
        {
            var basePath = baseUri.AbsolutePath.TrimEnd('/');
            var path = $"{basePath}/{UriEncodeSegment(bucket)}/{encodedKey}";
            var builder = new UriBuilder(baseUri) { Path = path };
            return builder.Uri;
        }

        var virtualHost = $"{bucket}.{baseUri.Host}";
        var vBuilder = new UriBuilder(baseUri)
        {
            Host = virtualHost,
            Path = $"/{encodedKey}"
        };
        return vBuilder.Uri;
    }

    internal static HttpRequestMessage CreateSignedRequest(
        HttpMethod method,
        Uri uri,
        VolumeS3Target target,
        byte[]? payload,
        string? contentType,
        DateTimeOffset timestamp)
    {
        if (string.IsNullOrWhiteSpace(target.AccessKeyId) || string.IsNullOrWhiteSpace(target.SecretAccessKey))
        {
            throw new SandboxValidationException("S3 accessKeyId and secretAccessKey are required.");
        }

        var region = string.IsNullOrWhiteSpace(target.Region) ? "us-east-1" : target.Region.Trim();
        var utc = timestamp.ToUniversalTime();
        var amzDate = utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var dateStamp = utc.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

        var payloadHash = payload is { Length: > 0 }
            ? Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant()
            : EmptySha256;

        var hostHeader = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        var canonicalHeaders = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = hostHeader,
            ["x-amz-content-sha256"] = payloadHash,
            ["x-amz-date"] = amzDate
        };

        if (!string.IsNullOrWhiteSpace(target.SessionToken))
        {
            canonicalHeaders["x-amz-security-token"] = target.SessionToken.Trim();
        }

        var canonicalUri = CanonicalizePath(uri.AbsolutePath);
        var canonicalQuery = CanonicalizeQuery(uri.Query);
        var canonicalHeadersStr = new StringBuilder();
        var signedHeadersBuilder = new StringBuilder();
        var first = true;
        foreach (var (name, value) in canonicalHeaders)
        {
            canonicalHeadersStr.Append(name).Append(':').Append(value.Trim()).Append('\n');
            if (!first)
            {
                signedHeadersBuilder.Append(';');
            }

            signedHeadersBuilder.Append(name);
            first = false;
        }

        var signedHeaders = signedHeadersBuilder.ToString();
        var canonicalRequest = string.Join(
            '\n',
            method.Method.ToUpperInvariant(),
            canonicalUri,
            canonicalQuery,
            canonicalHeadersStr.ToString(),
            signedHeaders,
            payloadHash);

        var credentialScope = $"{dateStamp}/{region}/s3/aws4_request";
        var canonicalRequestHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest))).ToLowerInvariant();
        var stringToSign = string.Join(
            '\n',
            "AWS4-HMAC-SHA256",
            amzDate,
            credentialScope,
            canonicalRequestHash);

        var signingKey = DeriveSigningKey(target.SecretAccessKey, dateStamp, region, "s3");
        var signature = Convert.ToHexString(HmacSha256(signingKey, stringToSign)).ToLowerInvariant();

        var request = new HttpRequestMessage(method, uri);
        request.Headers.Host = hostHeader;
        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);
        if (!string.IsNullOrWhiteSpace(target.SessionToken))
        {
            request.Headers.TryAddWithoutValidation("x-amz-security-token", target.SessionToken.Trim());
        }

        var authHeader = $"AWS4-HMAC-SHA256 Credential={target.AccessKeyId.Trim()}/{credentialScope}, SignedHeaders={signedHeaders}, Signature={signature}";
        request.Headers.TryAddWithoutValidation("Authorization", authHeader);

        if (payload != null)
        {
            var byteContent = new ByteArrayContent(payload);
            if (!string.IsNullOrWhiteSpace(contentType))
            {
                byteContent.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
            }

            request.Content = byteContent;
        }

        return request;
    }

    private static byte[] DeriveSigningKey(string secretAccessKey, string dateStamp, string region, string service)
    {
        var kSecret = Encoding.UTF8.GetBytes("AWS4" + secretAccessKey);
        var kDate = HmacSha256(kSecret, dateStamp);
        var kRegion = HmacSha256(kDate, region);
        var kService = HmacSha256(kRegion, service);
        return HmacSha256(kService, "aws4_request");
    }

    private static byte[] HmacSha256(byte[] key, string data)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
    }

    private static string EncodeObjectKeyPath(string objectKey)
    {
        var trimmed = objectKey.Trim().TrimStart('/');
        if (string.IsNullOrEmpty(trimmed))
        {
            throw new SandboxValidationException("S3 object key must not be empty.");
        }

        var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return string.Join('/', segments.Select(UriEncodeSegment));
    }

    private static string CanonicalizePath(string absolutePath)
    {
        if (string.IsNullOrEmpty(absolutePath) || absolutePath == "/")
        {
            return "/";
        }

        var decodedSegments = absolutePath
            .Split('/', StringSplitOptions.None)
            .Select(static seg => UriEncodeSegment(Uri.UnescapeDataString(seg)));
        return string.Join('/', decodedSegments);
    }

    private static string CanonicalizeQuery(string query)
    {
        if (string.IsNullOrEmpty(query) || query == "?")
        {
            return string.Empty;
        }

        var pairs = query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(static pair =>
            {
                var idx = pair.IndexOf('=');
                if (idx < 0)
                {
                    return (Key: UriEncodeSegment(Uri.UnescapeDataString(pair)), Value: string.Empty);
                }

                var k = UriEncodeSegment(Uri.UnescapeDataString(pair[..idx]));
                var v = UriEncodeSegment(Uri.UnescapeDataString(pair[(idx + 1)..]));
                return (Key: k, Value: v);
            })
            .OrderBy(static p => p.Key, StringComparer.Ordinal)
            .ThenBy(static p => p.Value, StringComparer.Ordinal)
            .Select(static p => $"{p.Key}={p.Value}");

        return string.Join('&', pairs);
    }

    private static string UriEncodeSegment(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var b in Encoding.UTF8.GetBytes(input))
        {
            var c = (char)b;
            if ((c >= 'A' && c <= 'Z')
                || (c >= 'a' && c <= 'z')
                || (c >= '0' && c <= '9')
                || c is '_' or '-' or '~' or '.')
            {
                sb.Append(c);
            }
            else
            {
                sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return sb.ToString();
    }

    private static async Task<string> ReadErrorBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return body.Length <= 512 ? body : body[..512];
        }
        catch
        {
            return response.ReasonPhrase ?? string.Empty;
        }
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _httpClient.Dispose();
        }
    }
}
