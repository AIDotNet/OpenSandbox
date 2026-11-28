using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using OpenSandbox.Contracts;

namespace OpenSandbox.ControlPlane.Services;

public interface ISandboxNodeGateway
{
    Task<bool> PingAsync(string baseUrl, string apiToken, CancellationToken cancellationToken);
    Task<CreateSandboxResponse> CreateSandboxAsync(string baseUrl, string apiToken, CreateSandboxRequest request, CancellationToken cancellationToken);
    Task<SandboxInfoResponse?> GetSandboxAsync(string baseUrl, string apiToken, string sandboxId, CancellationToken cancellationToken);
    Task<SandboxUsageResponse?> GetStatsAsync(string baseUrl, string apiToken, string sandboxId, CancellationToken cancellationToken);
    Task<SandboxLogsResponse?> GetLogsAsync(string baseUrl, string apiToken, string sandboxId, int tail, CancellationToken cancellationToken);
    Task<ExecuteCommandResponse?> ExecuteCommandAsync(string baseUrl, string apiToken, string sandboxId, ExecuteCommandRequest request, CancellationToken cancellationToken);
    IAsyncEnumerable<ExecuteCommandStreamEvent> ExecuteCommandStreamAsync(string baseUrl, string apiToken, string sandboxId, ExecuteCommandRequest request, CancellationToken cancellationToken);
    Task<SandboxInfoResponse?> PauseSandboxAsync(string baseUrl, string apiToken, string sandboxId, CancellationToken cancellationToken);
    Task<SandboxInfoResponse?> ResumeSandboxAsync(string baseUrl, string apiToken, string sandboxId, CancellationToken cancellationToken);
    Task<SandboxInfoResponse?> StopSandboxAsync(string baseUrl, string apiToken, string sandboxId, int timeoutSeconds, CancellationToken cancellationToken);
    Task<SandboxInfoResponse?> StartSandboxAsync(string baseUrl, string apiToken, string sandboxId, CancellationToken cancellationToken);
    Task<SandboxInfoResponse?> UpdateSandboxResourcesAsync(string baseUrl, string apiToken, string sandboxId, UpdateSandboxResourcesRequest request, CancellationToken cancellationToken);
    Task<ThrottleSandboxResponse?> ThrottleSandboxAsync(string baseUrl, string apiToken, string sandboxId, ThrottleSandboxRequest request, CancellationToken cancellationToken);
    Task<SandboxInfoResponse?> RestartSandboxAsync(string baseUrl, string apiToken, string sandboxId, CancellationToken cancellationToken);
    Task<CreateSandboxSnapshotResponse?> CreateSnapshotAsync(string baseUrl, string apiToken, string sandboxId, CreateSandboxSnapshotRequest request, CancellationToken cancellationToken);
    Task DeleteSandboxAsync(string baseUrl, string apiToken, string sandboxId, CancellationToken cancellationToken);
    Task<bool> WriteFileAsync(string baseUrl, string apiToken, string sandboxId, WriteFileRequest request, CancellationToken cancellationToken);
    Task<ListFilesResponse?> ListFilesAsync(string baseUrl, string apiToken, string sandboxId, string path, CancellationToken cancellationToken);
    Task<ReadFileResponse?> ReadFileAsync(string baseUrl, string apiToken, string sandboxId, string path, CancellationToken cancellationToken);
    Task<SearchFilesResponse?> SearchFilesAsync(string baseUrl, string apiToken, string sandboxId, SearchFilesRequest request, CancellationToken cancellationToken);
    Task<ClientWebSocket> ConnectWebSocketAsync(Uri remoteUri, string apiToken, CancellationToken cancellationToken);
    Task BridgeWebSocketAsync(WebSocket upstream, WebSocket clientSocket, CancellationToken cancellationToken);
    Task<VolumeInfoResponse> EnsureVolumeAsync(string baseUrl, string apiToken, CreateVolumeRequest request, CancellationToken cancellationToken);
    Task<VolumeInfoResponse?> ResizeVolumeAsync(string baseUrl, string apiToken, string volumeId, ResizeVolumeRequest request, CancellationToken cancellationToken);
    Task DeleteVolumeAsync(string baseUrl, string apiToken, string volumeId, CancellationToken cancellationToken);
    Task<PushVolumeS3Response> PushVolumeS3Async(string baseUrl, string apiToken, string volumeId, PushVolumeS3Request request, CancellationToken cancellationToken);
    Task<PullVolumeS3Response> PullVolumeS3Async(string baseUrl, string apiToken, string volumeId, PullVolumeS3Request request, CancellationToken cancellationToken);
}

public sealed class HttpSandboxNodeGateway(IHttpClientFactory httpClientFactory) : ISandboxNodeGateway
{
    public const string HttpClientName = "OpenSandboxNodeGateway";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<bool> PingAsync(string baseUrl, string apiToken, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, Combine(baseUrl, "/v1/ping"), apiToken);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, cancellationToken);
        return response.IsSuccessStatusCode;
    }

    public async Task<CreateSandboxResponse> CreateSandboxAsync(string baseUrl, string apiToken, CreateSandboxRequest requestBody, CancellationToken cancellationToken)
    {
        using var request = CreateJsonRequest(HttpMethod.Post, Combine(baseUrl, "/v1/sandboxes"), apiToken, requestBody);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, "Create sandbox on node", cancellationToken);
        return (await response.Content.ReadFromJsonAsync<CreateSandboxResponse>(JsonOptions, cancellationToken))!;
    }

    public async Task<SandboxInfoResponse?> GetSandboxAsync(string baseUrl, string apiToken, string sandboxId, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, Combine(baseUrl, $"/v1/sandboxes/{Uri.EscapeDataString(sandboxId)}"), apiToken);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, "Get sandbox", cancellationToken);
        return await response.Content.ReadFromJsonAsync<SandboxInfoResponse>(JsonOptions, cancellationToken);
    }

    public async Task<SandboxUsageResponse?> GetStatsAsync(string baseUrl, string apiToken, string sandboxId, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, Combine(baseUrl, $"/v1/sandboxes/{Uri.EscapeDataString(sandboxId)}/stats"), apiToken);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, "Get sandbox stats", cancellationToken);
        return await response.Content.ReadFromJsonAsync<SandboxUsageResponse>(JsonOptions, cancellationToken);
    }

    public async Task<SandboxLogsResponse?> GetLogsAsync(string baseUrl, string apiToken, string sandboxId, int tail, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, Combine(baseUrl, $"/v1/sandboxes/{Uri.EscapeDataString(sandboxId)}/logs?tail={tail}"), apiToken);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, "Get sandbox logs", cancellationToken);
        return await response.Content.ReadFromJsonAsync<SandboxLogsResponse>(JsonOptions, cancellationToken);
    }

    public async Task<ExecuteCommandResponse?> ExecuteCommandAsync(string baseUrl, string apiToken, string sandboxId, ExecuteCommandRequest requestBody, CancellationToken cancellationToken)
    {
        using var request = CreateJsonRequest(HttpMethod.Post, Combine(baseUrl, $"/v1/sandboxes/{Uri.EscapeDataString(sandboxId)}/exec"), apiToken, requestBody);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, "Execute command", cancellationToken);
        return await response.Content.ReadFromJsonAsync<ExecuteCommandResponse>(JsonOptions, cancellationToken);
    }

    public async IAsyncEnumerable<ExecuteCommandStreamEvent> ExecuteCommandStreamAsync(
        string baseUrl,
        string apiToken,
        string sandboxId,
        ExecuteCommandRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var httpRequest = CreateJsonRequest(HttpMethod.Post, Combine(baseUrl, $"/v1/sandboxes/{Uri.EscapeDataString(sandboxId)}/exec/stream"), apiToken, request);
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            yield break;
        }

        await EnsureSuccessAsync(response, "Execute command stream", cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line == null)
            {
                yield break;
            }

            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var json = line[5..].Trim();
            if (string.IsNullOrWhiteSpace(json))
            {
                continue;
            }

            var evt = JsonSerializer.Deserialize<ExecuteCommandStreamEvent>(json, JsonOptions);
            if (evt != null)
            {
                yield return evt;
            }
        }
    }

    public Task<SandboxInfoResponse?> PauseSandboxAsync(string baseUrl, string apiToken, string sandboxId, CancellationToken cancellationToken)
        => SendLifecycleActionAsync(baseUrl, apiToken, sandboxId, "pause", cancellationToken);

    public Task<SandboxInfoResponse?> ResumeSandboxAsync(string baseUrl, string apiToken, string sandboxId, CancellationToken cancellationToken)
        => SendLifecycleActionAsync(baseUrl, apiToken, sandboxId, "resume", cancellationToken);

    public async Task<SandboxInfoResponse?> StopSandboxAsync(string baseUrl, string apiToken, string sandboxId, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var payload = new StopSandboxRequest { TimeoutSeconds = timeoutSeconds > 0 ? timeoutSeconds : 10 };
        using var request = CreateJsonRequest(HttpMethod.Post, Combine(baseUrl, $"/v1/sandboxes/{Uri.EscapeDataString(sandboxId)}/stop"), apiToken, payload);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, "Stop sandbox", cancellationToken);
        return await response.Content.ReadFromJsonAsync<SandboxInfoResponse>(JsonOptions, cancellationToken);
    }

    public Task<SandboxInfoResponse?> StartSandboxAsync(string baseUrl, string apiToken, string sandboxId, CancellationToken cancellationToken)
        => SendLifecycleActionAsync(baseUrl, apiToken, sandboxId, "start", cancellationToken);

    public async Task<SandboxInfoResponse?> UpdateSandboxResourcesAsync(
        string baseUrl,
        string apiToken,
        string sandboxId,
        UpdateSandboxResourcesRequest requestBody,
        CancellationToken cancellationToken)
    {
        using var request = CreateJsonRequest(HttpMethod.Patch, Combine(baseUrl, $"/v1/sandboxes/{Uri.EscapeDataString(sandboxId)}/resources"), apiToken, requestBody);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, "Update sandbox resources", cancellationToken);
        return await response.Content.ReadFromJsonAsync<SandboxInfoResponse>(JsonOptions, cancellationToken);
    }

    public async Task<ThrottleSandboxResponse?> ThrottleSandboxAsync(
        string baseUrl,
        string apiToken,
        string sandboxId,
        ThrottleSandboxRequest request,
        CancellationToken cancellationToken)
    {
        using var httpRequest = CreateJsonRequest(HttpMethod.Post, Combine(baseUrl, $"/v1/sandboxes/{Uri.EscapeDataString(sandboxId)}/throttle"), apiToken, request);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(httpRequest, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, "Throttle sandbox", cancellationToken);
        return await response.Content.ReadFromJsonAsync<ThrottleSandboxResponse>(JsonOptions, cancellationToken);
    }

    public Task<SandboxInfoResponse?> RestartSandboxAsync(string baseUrl, string apiToken, string sandboxId, CancellationToken cancellationToken)
        => SendLifecycleActionAsync(baseUrl, apiToken, sandboxId, "restart", cancellationToken);

    public async Task<CreateSandboxSnapshotResponse?> CreateSnapshotAsync(
        string baseUrl,
        string apiToken,
        string sandboxId,
        CreateSandboxSnapshotRequest request,
        CancellationToken cancellationToken)
    {
        using var httpRequest = CreateJsonRequest(HttpMethod.Post, Combine(baseUrl, $"/v1/sandboxes/{Uri.EscapeDataString(sandboxId)}/snapshot"), apiToken, request);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(httpRequest, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, "Create sandbox snapshot", cancellationToken);
        return await response.Content.ReadFromJsonAsync<CreateSandboxSnapshotResponse>(JsonOptions, cancellationToken);
    }

    public async Task DeleteSandboxAsync(string baseUrl, string apiToken, string sandboxId, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Delete, Combine(baseUrl, $"/v1/sandboxes/{Uri.EscapeDataString(sandboxId)}"), apiToken);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        await EnsureSuccessAsync(response, "Delete sandbox", cancellationToken);
    }

    public async Task<bool> WriteFileAsync(string baseUrl, string apiToken, string sandboxId, WriteFileRequest requestBody, CancellationToken cancellationToken)
    {
        using var request = CreateJsonRequest(HttpMethod.Post, Combine(baseUrl, $"/v1/sandboxes/{Uri.EscapeDataString(sandboxId)}/files/content"), apiToken, requestBody);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        await EnsureSuccessAsync(response, $"Write file '{requestBody.Path}'", cancellationToken);
        return true;
    }

    public async Task<ListFilesResponse?> ListFilesAsync(string baseUrl, string apiToken, string sandboxId, string path, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, Combine(baseUrl, $"/v1/sandboxes/{Uri.EscapeDataString(sandboxId)}/files?path={Uri.EscapeDataString(string.IsNullOrWhiteSpace(path) ? "/" : path)}"), apiToken);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, "List files", cancellationToken);
        return await response.Content.ReadFromJsonAsync<ListFilesResponse>(JsonOptions, cancellationToken);
    }

    public async Task<ReadFileResponse?> ReadFileAsync(string baseUrl, string apiToken, string sandboxId, string path, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, Combine(baseUrl, $"/v1/sandboxes/{Uri.EscapeDataString(sandboxId)}/files/content?path={Uri.EscapeDataString(path)}"), apiToken);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, "Read file", cancellationToken);
        return await response.Content.ReadFromJsonAsync<ReadFileResponse>(JsonOptions, cancellationToken);
    }

    public async Task<SearchFilesResponse?> SearchFilesAsync(string baseUrl, string apiToken, string sandboxId, SearchFilesRequest request, CancellationToken cancellationToken)
    {
        using var httpRequest = CreateJsonRequest(HttpMethod.Post, Combine(baseUrl, $"/v1/sandboxes/{Uri.EscapeDataString(sandboxId)}/files/search"), apiToken, request);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(httpRequest, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, "Search files", cancellationToken);
        return await response.Content.ReadFromJsonAsync<SearchFilesResponse>(JsonOptions, cancellationToken);
    }

    public async Task<ClientWebSocket> ConnectWebSocketAsync(Uri remoteUri, string apiToken, CancellationToken cancellationToken)
    {
        var upstream = new ClientWebSocket();
        if (!string.IsNullOrWhiteSpace(apiToken))
        {
            upstream.Options.SetRequestHeader("OPEN-SANDBOX-API-KEY", apiToken);
        }

        try
        {
            await upstream.ConnectAsync(remoteUri, cancellationToken);
            return upstream;
        }
        catch
        {
            upstream.Dispose();
            throw;
        }
    }

    public async Task BridgeWebSocketAsync(WebSocket upstream, WebSocket clientSocket, CancellationToken cancellationToken)
    {
        var forward = PumpAsync(clientSocket, upstream, cancellationToken);
        var backward = PumpAsync(upstream, clientSocket, cancellationToken);
        await Task.WhenAny(forward, backward);
        await CloseQuietlyAsync(upstream);
        await CloseQuietlyAsync(clientSocket);
    }

    public async Task<VolumeInfoResponse> EnsureVolumeAsync(string baseUrl, string apiToken, CreateVolumeRequest request, CancellationToken cancellationToken)
    {
        using var httpRequest = CreateJsonRequest(HttpMethod.Post, Combine(baseUrl, "/v1/volumes"), apiToken, request);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(httpRequest, cancellationToken);
        await EnsureSuccessAsync(response, "Ensure managed volume", cancellationToken);
        return (await response.Content.ReadFromJsonAsync<VolumeInfoResponse>(JsonOptions, cancellationToken))!;
    }

    public async Task<VolumeInfoResponse?> ResizeVolumeAsync(string baseUrl, string apiToken, string volumeId, ResizeVolumeRequest request, CancellationToken cancellationToken)
    {
        using var httpRequest = CreateJsonRequest(HttpMethod.Patch, Combine(baseUrl, $"/v1/volumes/{Uri.EscapeDataString(volumeId)}"), apiToken, request);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(httpRequest, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, "Resize managed volume", cancellationToken);
        return await response.Content.ReadFromJsonAsync<VolumeInfoResponse>(JsonOptions, cancellationToken);
    }

    public async Task DeleteVolumeAsync(string baseUrl, string apiToken, string volumeId, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Delete, Combine(baseUrl, $"/v1/volumes/{Uri.EscapeDataString(volumeId)}"), apiToken);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        await EnsureSuccessAsync(response, "Delete managed volume", cancellationToken);
    }

    public async Task<PushVolumeS3Response> PushVolumeS3Async(string baseUrl, string apiToken, string volumeId, PushVolumeS3Request request, CancellationToken cancellationToken)
    {
        using var httpRequest = CreateJsonRequest(HttpMethod.Post, Combine(baseUrl, $"/v1/volumes/{Uri.EscapeDataString(volumeId)}/push-s3"), apiToken, request);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(httpRequest, cancellationToken);
        await EnsureSuccessAsync(response, "Push volume snapshot to S3", cancellationToken);
        return (await response.Content.ReadFromJsonAsync<PushVolumeS3Response>(JsonOptions, cancellationToken))!;
    }

    public async Task<PullVolumeS3Response> PullVolumeS3Async(string baseUrl, string apiToken, string volumeId, PullVolumeS3Request request, CancellationToken cancellationToken)
    {
        using var httpRequest = CreateJsonRequest(HttpMethod.Post, Combine(baseUrl, $"/v1/volumes/{Uri.EscapeDataString(volumeId)}/pull-s3"), apiToken, request);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(httpRequest, cancellationToken);
        await EnsureSuccessAsync(response, "Pull volume snapshot from S3", cancellationToken);
        return (await response.Content.ReadFromJsonAsync<PullVolumeS3Response>(JsonOptions, cancellationToken))!;
    }

    private async Task<SandboxInfoResponse?> SendLifecycleActionAsync(string baseUrl, string apiToken, string sandboxId, string action, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Post, Combine(baseUrl, $"/v1/sandboxes/{Uri.EscapeDataString(sandboxId)}/{action}"), apiToken);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, $"{action} sandbox", cancellationToken);
        return await response.Content.ReadFromJsonAsync<SandboxInfoResponse>(JsonOptions, cancellationToken);
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string apiToken)
    {
        var request = new HttpRequestMessage(method, url);
        if (!string.IsNullOrWhiteSpace(apiToken))
        {
            request.Headers.Add("OPEN-SANDBOX-API-KEY", apiToken);
        }

        return request;
    }

    private static HttpRequestMessage CreateJsonRequest(HttpMethod method, string url, string apiToken, object payload)
    {
        var request = CreateRequest(method, url, apiToken);
        request.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");
        return request;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string action, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        throw new InvalidOperationException($"{action} failed: HTTP {(int)response.StatusCode} {body}");
    }

    private static async Task PumpAsync(WebSocket source, WebSocket destination, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        while (!cancellationToken.IsCancellationRequested && source.State == WebSocketState.Open && destination.State == WebSocketState.Open)
        {
            var result = await source.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                break;
            }

            await destination.SendAsync(new ArraySegment<byte>(buffer, 0, result.Count), result.MessageType, result.EndOfMessage, cancellationToken);
        }
    }

    private static async Task CloseQuietlyAsync(WebSocket socket)
    {
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closed", CancellationToken.None);
            }
            catch
            {
            }
        }
    }

    private static string Combine(string baseUrl, string path) => $"{baseUrl.TrimEnd('/')}{path}";
}
