using System.Globalization;
using OpenSandbox.Abstractions;

namespace OpenSandbox.ControlPlane.Services;

public static class ResourceQuantityParser
{
    public static int ParseCpuMillis(string? value, int defaultMillis = 500)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultMillis;
        }

        var trimmed = value.Trim();
        if (trimmed.EndsWith('m') || trimmed.EndsWith('M'))
        {
            if (!decimal.TryParse(trimmed[..^1], CultureInfo.InvariantCulture, out var milli) || milli <= 0)
            {
                throw new SandboxValidationException($"Invalid CPU quantity '{value}'.");
            }

            return (int)Math.Ceiling(milli);
        }

        if (!decimal.TryParse(trimmed, CultureInfo.InvariantCulture, out var cores) || cores <= 0)
        {
            throw new SandboxValidationException($"Invalid CPU quantity '{value}'.");
        }

        return (int)Math.Ceiling(cores * 1000m);
    }

    public static long ParseMemoryMiB(string? value, long defaultMiB = 512)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultMiB;
        }

        var trimmed = value.Trim();
        decimal mib;
        if (trimmed.EndsWith("Gi", StringComparison.OrdinalIgnoreCase))
        {
            mib = ParsePositive(trimmed[..^2], value) * 1024m;
        }
        else if (trimmed.EndsWith("Mi", StringComparison.OrdinalIgnoreCase))
        {
            mib = ParsePositive(trimmed[..^2], value);
        }
        else if (trimmed.EndsWith("Ki", StringComparison.OrdinalIgnoreCase))
        {
            mib = ParsePositive(trimmed[..^2], value) / 1024m;
        }
        else if (trimmed.EndsWith('G') || trimmed.EndsWith('g'))
        {
            mib = ParsePositive(trimmed[..^1], value) * 1024m;
        }
        else if (trimmed.EndsWith('M') || trimmed.EndsWith('m'))
        {
            mib = ParsePositive(trimmed[..^1], value);
        }
        else if (trimmed.EndsWith('K') || trimmed.EndsWith('k'))
        {
            mib = ParsePositive(trimmed[..^1], value) / 1024m;
        }
        else
        {
            mib = ParsePositive(trimmed, value);
        }

        return Math.Max(1L, (long)Math.Ceiling(mib));
    }

    public static string FormatCpuMillis(int millis) => $"{millis}m";

    public static string FormatMemoryMiB(long mib)
        => mib % 1024 == 0 ? $"{mib / 1024}Gi" : $"{mib}Mi";

    private static decimal ParsePositive(string numberPart, string original)
    {
        if (!decimal.TryParse(numberPart, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
        {
            throw new SandboxValidationException($"Invalid memory quantity '{original}'.");
        }

        return amount;
    }
}
