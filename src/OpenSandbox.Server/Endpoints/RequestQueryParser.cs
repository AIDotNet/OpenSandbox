using System.Text.Json;
using Microsoft.Extensions.Primitives;

namespace OpenSandbox.Server.Endpoints;

internal static class RequestQueryParser
{
    public static int ParseInt(string? value, int defaultValue)
    {
        return int.TryParse(value, out var result) ? result : defaultValue;
    }

    public static IReadOnlyCollection<string> ParseStates(StringValues values)
    {
        return values
            .SelectMany(x => (x ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyDictionary<string, string> ParseMetadataFilters(IQueryCollection query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in query)
        {
            if (item.Key.StartsWith("metadata.", StringComparison.OrdinalIgnoreCase))
            {
                result[item.Key[9..]] = item.Value.ToString();
                continue;
            }

            if (item.Key.StartsWith("metadata[", StringComparison.OrdinalIgnoreCase) && item.Key.EndsWith(']'))
            {
                var key = item.Key[9..^1];
                result[key] = item.Value.ToString();
                continue;
            }

            if (string.Equals(item.Key, "metadata", StringComparison.OrdinalIgnoreCase))
            {
                var raw = item.Value.ToString();
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                try
                {
                    var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(raw);
                    if (parsed != null)
                    {
                        foreach (var pair in parsed)
                        {
                            result[pair.Key] = pair.Value;
                        }
                    }
                }
                catch
                {
                    foreach (var pair in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var parts = pair.Split('=', 2, StringSplitOptions.TrimEntries);
                        if (parts.Length == 2)
                        {
                            result[parts[0]] = parts[1];
                        }
                    }
                }
            }
        }

        return result;
    }

    public static bool GetUseServerProxy(IQueryCollection query)
    {
        foreach (var key in new[] { "useServerProxy", "serverProxy", "use-server-proxy", "use_server_proxy" })
        {
            if (bool.TryParse(query[key].ToString(), out var value))
            {
                return value;
            }
        }

        return false;
    }
}
