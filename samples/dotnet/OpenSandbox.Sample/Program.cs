using OpenSandbox.Sdk;
using OpenSandbox.Sdk.Models;

var baseUrl = Environment.GetEnvironmentVariable("OPEN_SANDBOX_BASE_URL") ?? "http://localhost:5237";
var apiKey = Environment.GetEnvironmentVariable("OPEN_SANDBOX_API_KEY");
var bearerToken = Environment.GetEnvironmentVariable("OPEN_SANDBOX_BEARER_TOKEN");
var sampleMode = Environment.GetEnvironmentVariable("OPEN_SANDBOX_SAMPLE_MODE") ?? "basic";

if (string.IsNullOrWhiteSpace(apiKey) && string.IsNullOrWhiteSpace(bearerToken))
{
    Console.WriteLine("Set OPEN_SANDBOX_API_KEY or OPEN_SANDBOX_BEARER_TOKEN before running the sample.");
    return;
}

var options = new OpenSandboxClientOptions
{
    BaseUrl = baseUrl,
    AuthenticationMode = string.IsNullOrWhiteSpace(bearerToken)
        ? OpenSandboxAuthenticationMode.ApiKey
        : OpenSandboxAuthenticationMode.Bearer,
    ApiKey = apiKey,
    BearerToken = bearerToken,
    WebSocketKeepAliveInterval = TimeSpan.FromSeconds(20),
    TerminalConnectTimeout = TimeSpan.FromSeconds(30)
};

using var httpClient = new HttpClient();
var client = new OpenSandboxClient(httpClient, options);

var ping = await client.PingAsync();
Console.WriteLine($"Ping: {ping}");

var sandboxes = await client.ListSandboxesAsync(new ListSandboxesRequest { Page = 1, PageSize = 10 });
Console.WriteLine($"Sandboxes: {sandboxes.Items.Count}");

if (string.Equals(sampleMode, "webapp", StringComparison.OrdinalIgnoreCase))
{
    var image = Environment.GetEnvironmentVariable("OPEN_SANDBOX_SAMPLE_IMAGE") ?? "nginx:alpine";
    var port = ParseInt(Environment.GetEnvironmentVariable("OPEN_SANDBOX_SAMPLE_PORT"), 80);

    var created = await client.CreateSandboxAsync(new CreateSandboxRequest
    {
        Image = new SandboxImageReference { Uri = image },
        Timeout = 600,
        ResourceLimits = new SandboxResourceLimits
        {
            Cpu = "500m",
            Memory = "512Mi"
        },
        Metadata = new Dictionary<string, string>
        {
            ["name"] = "webapp-demo",
            ["scenario"] = "opensandbox-sdk-sample"
        },
        NetworkPolicy = new SandboxNetworkPolicy
        {
            DefaultAction = "Allow"
        }
    });

    Console.WriteLine($"Created sandbox: {created.Id}");
    Console.WriteLine($"State: {created.Status?.State ?? "unknown"}");
    Console.WriteLine($"Terminal WS: {client.BuildTerminalWebSocketUri(created.Id)}");

    var exec = await client.ExecuteCommandAsync(created.Id, new ExecuteSandboxCommandRequest
    {
        Command = "uname -a",
        TimeoutSeconds = 15
    });
    Console.WriteLine($"Exec exit={exec?.ExitCode}: {exec?.StdOut?.Trim()}");

    var endpoint = await client.GetSandboxEndpointAsync(created.Id, port, useServerProxy: true);
    Console.WriteLine($"Proxy URL: {endpoint?.Url ?? "not ready"}");
    if (endpoint?.ExpiresAt.HasValue == true)
    {
        Console.WriteLine($"Proxy expires at (UTC): {endpoint.ExpiresAt.Value:O}");
    }
}
else
{
    Console.WriteLine("Set OPEN_SANDBOX_SAMPLE_MODE=webapp to run the end-to-end web sandbox example.");
}

static int ParseInt(string? value, int fallback)
{
    return int.TryParse(value, out var parsed) && parsed > 0 ? parsed : fallback;
}
