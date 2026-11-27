using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using OpenSandbox.Abstractions.Contracts;

namespace OpenSandbox.Abstractions;

public static class EgressPolicyEvaluator
{
    private static readonly HashSet<string> CloudMetadataHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "169.254.169.254",
        "169.254.170.2",
        "fd00:ec2::254",
        "metadata.google.internal",
        "metadata.goog",
        "metadata.azure.internal"
    };

    public static void Validate(SandboxNetworkPolicy? policy)
    {
        if (policy?.EgressRules == null)
        {
            return;
        }

        foreach (var rule in policy.EgressRules)
        {
            if (string.IsNullOrWhiteSpace(rule.Target))
            {
                throw new SandboxValidationException("networkPolicy.egressRules[].target is required.");
            }

            if (!string.Equals(rule.Action, "Allow", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(rule.Action, "Deny", StringComparison.OrdinalIgnoreCase))
            {
                throw new SandboxValidationException(
                    $"Unsupported networkPolicy egress rule action '{rule.Action}'. Supported values: Allow, Deny.");
            }
        }
    }

    public static bool IsAllowed(SandboxNetworkPolicy? policy, string targetHostOrIp, bool defaultBlockCloudMetadata = true)
    {
        if (string.IsNullOrWhiteSpace(targetHostOrIp))
        {
            return false;
        }

        var normalizedTarget = targetHostOrIp.Trim().TrimEnd('.').ToLowerInvariant();
        var blockMetadata = policy?.BlockCloudMetadata ?? defaultBlockCloudMetadata;

        if (blockMetadata && IsCloudMetadataTarget(normalizedTarget))
        {
            return false;
        }

        if (policy?.EgressRules is { Count: > 0 })
        {
            foreach (var rule in policy.EgressRules)
            {
                if (MatchesRule(normalizedTarget, rule.Target))
                {
                    return string.Equals(rule.Action, "Allow", StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        var defaultAction = policy?.DefaultAction?.Trim();
        if (string.IsNullOrWhiteSpace(defaultAction)
            || string.Equals(defaultAction, "Allow", StringComparison.OrdinalIgnoreCase)
            || string.Equals(defaultAction, "Default", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool IsCloudMetadataTarget(string normalizedTarget)
    {
        if (CloudMetadataHosts.Contains(normalizedTarget))
        {
            return true;
        }

        return IPAddress.TryParse(normalizedTarget, out var ip)
               && MatchesCidr(ip, "169.254.169.254/32");
    }

    private static bool MatchesRule(string normalizedTarget, string rawPattern)
    {
        var pattern = rawPattern.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(pattern))
        {
            return false;
        }

        if (pattern == "*")
        {
            return true;
        }

        if (pattern.Contains('/') && IPAddress.TryParse(normalizedTarget, out var targetIp))
        {
            return MatchesCidr(targetIp, pattern);
        }

        if (pattern.StartsWith("*.", StringComparison.Ordinal))
        {
            var suffix = pattern[1..]; // ".example.com"
            return normalizedTarget.EndsWith(suffix, StringComparison.Ordinal)
                   && normalizedTarget.Length > suffix.Length;
        }

        return string.Equals(normalizedTarget, pattern, StringComparison.Ordinal);
    }

    private static bool MatchesCidr(IPAddress candidate, string cidr)
    {
        var slash = cidr.IndexOf('/');
        if (slash <= 0 || slash >= cidr.Length - 1)
        {
            return false;
        }

        if (!IPAddress.TryParse(cidr[..slash], out var networkIp)
            || !int.TryParse(cidr[(slash + 1)..], out var prefixLength))
        {
            return false;
        }

        if (candidate.AddressFamily != networkIp.AddressFamily)
        {
            return false;
        }

        if (candidate.AddressFamily == AddressFamily.InterNetwork)
        {
            if (prefixLength is < 0 or > 32)
            {
                return false;
            }

            var candidateValue = BinaryPrimitives.ReadUInt32BigEndian(candidate.GetAddressBytes());
            var networkValue = BinaryPrimitives.ReadUInt32BigEndian(networkIp.GetAddressBytes());
            var mask = prefixLength == 0 ? 0u : uint.MaxValue << (32 - prefixLength);
            return (candidateValue & mask) == (networkValue & mask);
        }

        return false;
    }
}
