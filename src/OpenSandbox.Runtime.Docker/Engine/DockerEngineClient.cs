using System.IO.Pipes;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenSandbox.Runtime.Docker.Options;

namespace OpenSandbox.Runtime.Docker.Engine;

internal sealed class DockerEngineException(string message, HttpStatusCode statusCode)
    : InvalidOperationException(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;
}

internal sealed class DockerHijackedStream : IAsyncDisposable, IDisposable
{
    private readonly IDisposable? _owner;
    public Stream Stream { get; }

    public DockerHijackedStream(Stream stream, IDisposable? owner = null)
    {
        Stream = stream;
        _owner = owner;
    }

    public void Dispose()
    {
        Stream.Dispose();
        _owner?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await Stream.DisposeAsync();
        if (_owner is IAsyncDisposable asyncOwner)
        {
            await asyncOwner.DisposeAsync();
        }
        else
        {
            _owner?.Dispose();
        }
    }
}

internal sealed class DockerEngineClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly DockerEndpoint _endpoint;
    private readonly string _apiVersion;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Func<string, CancellationToken, Task<DockerHijackedStream>>? _hijackedStreamFactory;

    public DockerEngineClient(DockerRuntimeOptions options)
    {
        _endpoint = DockerEndpoint.Parse(options.Endpoint);
        _apiVersion = NormalizeApiVersion(options.ApiVersion);
        _httpClient = CreateHttpClient(_endpoint);
        _ownsHttpClient = true;
    }

    internal DockerEngineClient(
        HttpMessageHandler handler,
        string apiVersion = "v1.43",
        Func<string, CancellationToken, Task<DockerHijackedStream>>? hijackedStreamFactory = null)
    {
        _endpoint = new DockerEndpoint(DockerTransportKind.Http, "http://docker.local", null, null, null, 0);
        _apiVersion = NormalizeApiVersion(apiVersion);
        _httpClient = new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = new Uri("http://docker.local/"),
            Timeout = Timeout.InfiniteTimeSpan
        };
        _ownsHttpClient = true;
        _hijackedStreamFactory = hijackedStreamFactory;
    }

    public async Task<DockerContainerCreateResponse> CreateContainerAsync(
        string containerName,
        object payload,
        CancellationToken cancellationToken)
    {
        var path = BuildPath($"containers/create?name={Uri.EscapeDataString(containerName)}");
        using var response = await SendJsonAsync(HttpMethod.Post, path, payload, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var result = await ReadJsonAsync<DockerContainerCreateResponse>(response, cancellationToken);
        return result ?? throw new InvalidOperationException("Docker Engine returned an empty response for container creation.");
    }

    public async Task PullImageAsync(string imageUri, CancellationToken cancellationToken)
    {
        var path = BuildPath($"images/create?fromImage={Uri.EscapeDataString(imageUri)}");
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);

        // Drain the NDJSON pull progress stream until Docker finishes pulling all layers.
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("error", out var errorProp) && errorProp.ValueKind == JsonValueKind.String)
                {
                    throw new DockerEngineException($"Failed to pull image '{imageUri}': {errorProp.GetString()}", HttpStatusCode.InternalServerError);
                }
            }
            catch (JsonException)
            {
                // Ignore non-JSON progress lines
            }
        }
    }

    public async Task StartContainerAsync(string containerName, CancellationToken cancellationToken)
    {
        var path = BuildPath($"containers/{Uri.EscapeDataString(containerName)}/start");
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            return;
        }

        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task StopContainerAsync(string containerName, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var t = Math.Clamp(timeoutSeconds, 0, 300);
        var path = BuildPath($"containers/{Uri.EscapeDataString(containerName)}/stop?t={t}");
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            return;
        }

        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task UpdateContainerAsync(string containerName, object payload, CancellationToken cancellationToken)
    {
        var path = BuildPath($"containers/{Uri.EscapeDataString(containerName)}/update");
        using var response = await SendJsonAsync(HttpMethod.Post, path, payload, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task DeleteContainerAsync(string containerName, CancellationToken cancellationToken)
    {
        var path = BuildPath($"containers/{Uri.EscapeDataString(containerName)}?force=true&v=true");
        using var request = new HttpRequestMessage(HttpMethod.Delete, path);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task PauseContainerAsync(string containerName, CancellationToken cancellationToken)
    {
        var path = BuildPath($"containers/{Uri.EscapeDataString(containerName)}/pause");
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (body.Contains("already paused", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task UnpauseContainerAsync(string containerName, CancellationToken cancellationToken)
    {
        var path = BuildPath($"containers/{Uri.EscapeDataString(containerName)}/unpause");
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (body.Contains("not paused", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task RestartContainerAsync(string containerName, CancellationToken cancellationToken)
    {
        var path = BuildPath($"containers/{Uri.EscapeDataString(containerName)}/restart");
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<string?> CommitContainerAsync(
        string containerName,
        string repository,
        string tag,
        string? comment,
        bool pause,
        CancellationToken cancellationToken)
    {
        var query = new List<string>
        {
            $"container={Uri.EscapeDataString(containerName)}",
            $"repo={Uri.EscapeDataString(repository)}",
            $"tag={Uri.EscapeDataString(tag)}",
            $"pause={(pause ? "true" : "false")}"
        };
        if (!string.IsNullOrWhiteSpace(comment))
        {
            query.Add($"comment={Uri.EscapeDataString(comment)}");
        }

        var path = BuildPath($"commit?{string.Join('&', query)}");
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        var created = await ReadJsonAsync<DockerContainerCreateResponse>(response, cancellationToken);
        return created?.Id;
    }

    public async Task<DockerContainerInspectResponse?> InspectContainerAsync(string containerName, CancellationToken cancellationToken)
    {
        var path = BuildPath($"containers/{Uri.EscapeDataString(containerName)}/json");
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadJsonAsync<DockerContainerInspectResponse>(response, cancellationToken);
    }

    public async Task<IReadOnlyList<DockerContainerListItem>> ListContainersByLabelAsync(string labelFilter, CancellationToken cancellationToken)
    {
        var filtersJson = JsonSerializer.Serialize(new Dictionary<string, string[]>
        {
            ["label"] = [labelFilter]
        });
        var path = BuildPath($"containers/json?all=true&filters={Uri.EscapeDataString(filtersJson)}");
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadJsonAsync<List<DockerContainerListItem>>(response, cancellationToken) ?? [];
    }

    public async Task<DockerStatsApiResponse?> GetContainerStatsAsync(string containerName, CancellationToken cancellationToken)
    {
        var path = BuildPath($"containers/{Uri.EscapeDataString(containerName)}/stats?stream=false&one-shot=false");
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadJsonAsync<DockerStatsApiResponse>(response, cancellationToken);
    }

    public async Task<bool> NetworkExistsAsync(string networkName, CancellationToken cancellationToken)
    {
        var path = BuildPath($"networks/{Uri.EscapeDataString(networkName)}");
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        return response.IsSuccessStatusCode;
    }

    public Task EnsureInternalNetworkAsync(string networkName, CancellationToken cancellationToken)
        => EnsureBridgeNetworkAsync(networkName, internalOnly: true, cancellationToken);

    public async Task EnsureBridgeNetworkAsync(string networkName, bool internalOnly, CancellationToken cancellationToken)
    {
        if (await NetworkExistsAsync(networkName, cancellationToken))
        {
            return;
        }

        var path = BuildPath("networks/create");
        var payload = new Dictionary<string, object?>
        {
            ["Name"] = networkName,
            ["CheckDuplicate"] = true,
            ["Driver"] = "bridge",
            ["Internal"] = internalOnly
        };

        using var response = await SendJsonAsync(HttpMethod.Post, path, payload, cancellationToken);
        if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.Conflict)
        {
            return;
        }

        if (await NetworkExistsAsync(networkName, cancellationToken))
        {
            return;
        }

        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task DeleteNetworkAsync(string networkName, CancellationToken cancellationToken)
    {
        var path = BuildPath($"networks/{Uri.EscapeDataString(networkName)}");
        using var request = new HttpRequestMessage(HttpMethod.Delete, path);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<string?> CreateExecAsync(string containerName, object payload, CancellationToken cancellationToken)
    {
        var path = BuildPath($"containers/{Uri.EscapeDataString(containerName)}/exec");
        using var response = await SendJsonAsync(HttpMethod.Post, path, payload, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        var created = await ReadJsonAsync<DockerExecCreateResponse>(response, cancellationToken);
        return created?.Id;
    }

    public async Task<(string StdOut, string StdErr)> StartExecAndReadAsync(string execId, CancellationToken cancellationToken)
    {
        using var response = await StartExecStreamResponseAsync(execId, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await DockerStreamDemuxer.DemuxAsync(stream, cancellationToken);
    }

    public async Task<HttpResponseMessage> StartExecStreamResponseAsync(string execId, CancellationToken cancellationToken)
    {
        var path = BuildPath($"exec/{Uri.EscapeDataString(execId)}/start");
        var payload = new Dictionary<string, object?>
        {
            ["Detach"] = false,
            ["Tty"] = false
        };
        using var request = CreateJsonRequest(HttpMethod.Post, path, payload);
        var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            try
            {
                await EnsureSuccessAsync(response, cancellationToken);
            }
            finally
            {
                response.Dispose();
            }
        }

        return response;
    }

    public async Task<DockerExecInspectResponse?> InspectExecAsync(string execId, CancellationToken cancellationToken)
    {
        var path = BuildPath($"exec/{Uri.EscapeDataString(execId)}/json");
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadJsonAsync<DockerExecInspectResponse>(response, cancellationToken);
    }

    public async Task ResizeExecAsync(string execId, int rows, int cols, CancellationToken cancellationToken)
    {
        var path = BuildPath($"exec/{Uri.EscapeDataString(execId)}/resize?h={rows}&w={cols}");
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<DockerHijackedStream> OpenHijackedExecStreamAsync(string execId, CancellationToken cancellationToken)
    {
        if (_hijackedStreamFactory != null)
        {
            return await _hijackedStreamFactory(execId, cancellationToken);
        }

        var (rawStream, owner) = await OpenRawTransportStreamAsync(cancellationToken);
        try
        {
            var body = "{\"Detach\":false,\"Tty\":true}";
            var bodyBytes = Encoding.UTF8.GetBytes(body);
            var hostHeader = _endpoint.TransportKind == DockerTransportKind.Http
                ? $"{_endpoint.Host}:{_endpoint.Port}"
                : "localhost";
            var requestText =
                $"POST /{_apiVersion}/exec/{Uri.EscapeDataString(execId)}/start HTTP/1.1\r\n" +
                $"Host: {hostHeader}\r\n" +
                "Content-Type: application/json\r\n" +
                "Connection: Upgrade\r\n" +
                "Upgrade: tcp\r\n" +
                $"Content-Length: {bodyBytes.Length}\r\n\r\n";

            var headerBytes = Encoding.ASCII.GetBytes(requestText);
            await rawStream.WriteAsync(headerBytes, cancellationToken);
            await rawStream.WriteAsync(bodyBytes, cancellationToken);
            await rawStream.FlushAsync(cancellationToken);

            var leftover = await ReadHttpUpgradeResponseAsync(rawStream, cancellationToken);
            Stream effectiveStream = leftover.Length > 0
                ? new PrefixedReadStream(rawStream, leftover)
                : rawStream;
            return new DockerHijackedStream(effectiveStream, owner);
        }
        catch
        {
            await rawStream.DisposeAsync();
            owner?.Dispose();
            throw;
        }
    }

    public async Task<HttpResponseMessage?> GetArchiveAsync(string containerName, string containerPath, CancellationToken cancellationToken)
    {
        var path = BuildPath($"containers/{Uri.EscapeDataString(containerName)}/archive?path={Uri.EscapeDataString(containerPath)}");
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            try
            {
                await EnsureSuccessAsync(response, cancellationToken);
            }
            finally
            {
                response.Dispose();
            }
        }

        return response;
    }

    public async Task PutArchiveAsync(string containerName, string destinationDirectory, Stream tarStream, CancellationToken cancellationToken)
    {
        var path = BuildPath($"containers/{Uri.EscapeDataString(containerName)}/archive?path={Uri.EscapeDataString(destinationDirectory)}");
        using var request = new HttpRequestMessage(HttpMethod.Put, path)
        {
            Content = new StreamContent(tarStream)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-tar");

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<HttpResponseMessage?> GetLogsResponseAsync(string containerName, int tail, bool follow, CancellationToken cancellationToken)
    {
        var path = BuildPath($"containers/{Uri.EscapeDataString(containerName)}/logs?stdout=true&stderr=true&tail={tail}&follow={(follow ? "true" : "false")}");
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            try
            {
                await EnsureSuccessAsync(response, cancellationToken);
            }
            finally
            {
                response.Dispose();
            }
        }

        return response;
    }

    public async IAsyncEnumerable<DockerEventMessage> WatchContainerEventsAsync(
        string labelFilter,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var filtersJson = JsonSerializer.Serialize(new Dictionary<string, string[]>
        {
            ["type"] = ["container"],
            ["label"] = [labelFilter]
        });
        var path = BuildPath($"events?filters={Uri.EscapeDataString(filtersJson)}");
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line == null)
            {
                yield break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            DockerEventMessage? message = null;
            try
            {
                message = JsonSerializer.Deserialize<DockerEventMessage>(line, JsonOptions);
            }
            catch (JsonException)
            {
                // Skip malformed event lines
            }

            if (message != null)
            {
                yield return message;
            }
        }
    }

    private string BuildPath(string relativePath) => $"{_apiVersion}/{relativePath.TrimStart('/')}";

    private async Task<HttpResponseMessage> SendJsonAsync(HttpMethod method, string path, object payload, CancellationToken cancellationToken)
    {
        using var request = CreateJsonRequest(method, path, payload);
        return await _httpClient.SendAsync(request, cancellationToken);
    }

    private static HttpRequestMessage CreateJsonRequest(HttpMethod method, string path, object payload)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        return new HttpRequestMessage(method, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var message = ExtractErrorMessage(body) ?? response.ReasonPhrase ?? $"Docker Engine HTTP {(int)response.StatusCode}";
        throw new DockerEngineException(message, response.StatusCode);
    }

    private static string? ExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<DockerErrorResponse>(body, JsonOptions);
            if (!string.IsNullOrWhiteSpace(parsed?.Message))
            {
                return parsed.Message;
            }
        }
        catch (JsonException)
        {
        }

        return body.Trim();
    }

    private async Task<(Stream Stream, IDisposable? Owner)> OpenRawTransportStreamAsync(CancellationToken cancellationToken)
    {
        switch (_endpoint.TransportKind)
        {
            case DockerTransportKind.UnixSocket:
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(_endpoint.SocketPath!), cancellationToken);
                    return (new NetworkStream(socket, ownsSocket: true), null);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
            case DockerTransportKind.NamedPipe:
            {
                var pipe = new NamedPipeClientStream(
                    _endpoint.PipeServer ?? ".",
                    _endpoint.PipeName!,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous);
                try
                {
                    await pipe.ConnectAsync(cancellationToken);
                    return (pipe, null);
                }
                catch
                {
                    await pipe.DisposeAsync();
                    throw;
                }
            }
            case DockerTransportKind.Http:
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(_endpoint.Host!, _endpoint.Port, cancellationToken);
                    return (new NetworkStream(socket, ownsSocket: true), null);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
            default:
                throw new InvalidOperationException($"Unsupported Docker transport: {_endpoint.TransportKind}");
        }
    }

    private static async Task<byte[]> ReadHttpUpgradeResponseAsync(Stream stream, CancellationToken cancellationToken)
    {
        var headerBuffer = new MemoryStream();
        var chunk = new byte[1024];
        var headerEndIndex = -1;

        while (headerEndIndex < 0)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read <= 0)
            {
                throw new InvalidOperationException("Docker Engine closed the connection before completing HTTP upgrade.");
            }

            headerBuffer.Write(chunk, 0, read);
            if (headerBuffer.Length > 64 * 1024)
            {
                throw new InvalidOperationException("Docker Engine upgrade response header exceeded 64 KiB.");
            }

            headerEndIndex = FindHeaderTerminator(headerBuffer.GetBuffer(), (int)headerBuffer.Length);
        }

        var fullBuffer = headerBuffer.GetBuffer();
        var totalLength = (int)headerBuffer.Length;
        var headerText = Encoding.ASCII.GetString(fullBuffer, 0, headerEndIndex);
        var firstLineEnd = headerText.IndexOf("\r\n", StringComparison.Ordinal);
        var statusLine = firstLineEnd >= 0 ? headerText[..firstLineEnd] : headerText;

        if (!statusLine.Contains("101", StringComparison.Ordinal) && !statusLine.Contains("200", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Docker Engine exec upgrade failed: {statusLine}");
        }

        var bodyStart = headerEndIndex + 4;
        var leftoverLength = totalLength - bodyStart;
        if (leftoverLength <= 0)
        {
            return [];
        }

        var leftover = new byte[leftoverLength];
        Buffer.BlockCopy(fullBuffer, bodyStart, leftover, 0, leftoverLength);
        return leftover;
    }

    private static int FindHeaderTerminator(byte[] buffer, int length)
    {
        for (var i = 0; i <= length - 4; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static HttpClient CreateHttpClient(DockerEndpoint endpoint)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        };

        if (endpoint.TransportKind == DockerTransportKind.UnixSocket)
        {
            var socketPath = endpoint.SocketPath!;
            handler.ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }
        else if (endpoint.TransportKind == DockerTransportKind.NamedPipe)
        {
            var server = endpoint.PipeServer ?? ".";
            var pipeName = endpoint.PipeName!;
            handler.ConnectCallback = async (_, ct) =>
            {
                var pipe = new NamedPipeClientStream(server, pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    await pipe.ConnectAsync(ct);
                    return pipe;
                }
                catch
                {
                    await pipe.DisposeAsync();
                    throw;
                }
            };
        }

        var baseAddress = endpoint.TransportKind == DockerTransportKind.Http
            ? new Uri(endpoint.BaseUri.TrimEnd('/') + "/")
            : new Uri("http://localhost/");

        return new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = baseAddress,
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private static string NormalizeApiVersion(string? version)
    {
        var trimmed = string.IsNullOrWhiteSpace(version) ? "v1.43" : version.Trim().Trim('/');
        return trimmed.StartsWith('v') ? trimmed : "v" + trimmed;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private enum DockerTransportKind
    {
        UnixSocket,
        NamedPipe,
        Http
    }

    private sealed record DockerEndpoint(
        DockerTransportKind TransportKind,
        string BaseUri,
        string? SocketPath,
        string? PipeServer,
        string? PipeName,
        int Port,
        string? Host = null)
    {
        public static DockerEndpoint Parse(string? configured)
        {
            var raw = !string.IsNullOrWhiteSpace(configured)
                ? configured.Trim()
                : Environment.GetEnvironmentVariable("DOCKER_HOST")?.Trim();

            if (string.IsNullOrWhiteSpace(raw))
            {
                return OperatingSystem.IsWindows()
                    ? new DockerEndpoint(DockerTransportKind.NamedPipe, "http://localhost", null, ".", "docker_engine", 0)
                    : new DockerEndpoint(DockerTransportKind.UnixSocket, "http://localhost", "/var/run/docker.sock", null, null, 0);
            }

            if (raw.StartsWith("unix://", StringComparison.OrdinalIgnoreCase))
            {
                var path = raw["unix://".Length..];
                if (string.IsNullOrWhiteSpace(path))
                {
                    path = "/var/run/docker.sock";
                }

                return new DockerEndpoint(DockerTransportKind.UnixSocket, "http://localhost", path, null, null, 0);
            }

            if (raw.StartsWith("npipe://", StringComparison.OrdinalIgnoreCase))
            {
                // Formats: npipe:////./pipe/docker_engine or npipe://./pipe/docker_engine
                var trimmed = raw["npipe://".Length..].TrimStart('/');
                var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var server = segments.Length >= 3 && string.Equals(segments[1], "pipe", StringComparison.OrdinalIgnoreCase)
                    ? segments[0]
                    : ".";
                var pipeName = segments.Length >= 3 && string.Equals(segments[1], "pipe", StringComparison.OrdinalIgnoreCase)
                    ? string.Join('/', segments.Skip(2))
                    : segments.LastOrDefault() ?? "docker_engine";

                return new DockerEndpoint(DockerTransportKind.NamedPipe, "http://localhost", null, server, pipeName, 0);
            }

            if (raw.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase))
            {
                raw = "http://" + raw["tcp://".Length..];
            }

            if (Uri.TryCreate(raw, UriKind.Absolute, out var uri)
                && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
            {
                return new DockerEndpoint(DockerTransportKind.Http, uri.ToString(), null, null, null, uri.Port, uri.Host);
            }

            throw new InvalidOperationException($"Unsupported Docker Engine endpoint '{raw}'. Expected unix://, npipe://, tcp://, http://, or https://.");
        }
    }

    private sealed class PrefixedReadStream(Stream inner, byte[] prefix) : Stream
    {
        private int _prefixOffset;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_prefixOffset < prefix.Length)
            {
                var toCopy = Math.Min(count, prefix.Length - _prefixOffset);
                Buffer.BlockCopy(prefix, _prefixOffset, buffer, offset, toCopy);
                _prefixOffset += toCopy;
                return toCopy;
            }

            return inner.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_prefixOffset < prefix.Length)
            {
                var toCopy = Math.Min(buffer.Length, prefix.Length - _prefixOffset);
                prefix.AsSpan(_prefixOffset, toCopy).CopyTo(buffer.Span);
                _prefixOffset += toCopy;
                return ValueTask.FromResult(toCopy);
            }

            return inner.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.WriteAsync(buffer, offset, count, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => inner.WriteAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
