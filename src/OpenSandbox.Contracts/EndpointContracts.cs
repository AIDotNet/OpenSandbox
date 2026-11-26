using System.Text.Json.Serialization;

namespace OpenSandbox.Contracts;

public sealed class EndpointResponse
{
    [JsonPropertyName("endpoint")]
    public string Endpoint { get; set; } = string.Empty;

    [JsonIgnore]
    public string EndpointAddress
    {
        get => Endpoint;
        set => Endpoint = value;
    }

    public Dictionary<string, string>? Headers { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("expiresAt")]
    public DateTimeOffset? ExpiresAt { get; set; }
}
