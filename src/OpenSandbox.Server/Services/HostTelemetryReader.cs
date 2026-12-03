using System.Globalization;
using OpenSandbox.Contracts;

namespace OpenSandbox.Server.Services;

/// <summary>
/// Reads lightweight live host memory, swap, load average, and disk headroom metrics on Linux
/// for control-plane scheduling safety guards without shelling out or polling Docker.
/// </summary>
public static class HostTelemetryReader
{
    public static NodeHostTelemetry? TryRead(string? volumesRootPath)
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        try
        {
            long totalMemKiB = 0;
            long availMemKiB = 0;
            long freeMemKiB = 0;
            long totalSwapKiB = 0;
            long freeSwapKiB = 0;

            if (File.Exists("/proc/meminfo"))
            {
                foreach (var line in File.ReadLines("/proc/meminfo"))
                {
                    if (TryParseMemInfoKiB(line, "MemTotal:", out var v)) totalMemKiB = v;
                    else if (TryParseMemInfoKiB(line, "MemAvailable:", out v)) availMemKiB = v;
                    else if (TryParseMemInfoKiB(line, "MemFree:", out v)) freeMemKiB = v;
                    else if (TryParseMemInfoKiB(line, "SwapTotal:", out v)) totalSwapKiB = v;
                    else if (TryParseMemInfoKiB(line, "SwapFree:", out v)) freeSwapKiB = v;
                }
            }

            if (availMemKiB <= 0)
            {
                availMemKiB = freeMemKiB;
            }

            double load1m = 0;
            if (File.Exists("/proc/loadavg"))
            {
                var content = File.ReadAllText("/proc/loadavg");
                var firstSpace = content.IndexOf(' ');
                var token = firstSpace > 0 ? content[..firstSpace] : content.Trim();
                _ = double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out load1m);
            }

            long diskAvailableGiB = 0;
            try
            {
                var probePath = !string.IsNullOrWhiteSpace(volumesRootPath) && Directory.Exists(volumesRootPath)
                    ? volumesRootPath
                    : "/";
                var drive = new DriveInfo(probePath);
                diskAvailableGiB = drive.AvailableFreeSpace / (1024L * 1024L * 1024L);
            }
            catch
            {
                // Ignore drive lookup failures on exotic mount layouts.
            }

            if (totalMemKiB <= 0)
            {
                return null;
            }

            return new NodeHostTelemetry
            {
                TotalMemoryMiB = totalMemKiB / 1024L,
                AvailableMemoryMiB = availMemKiB / 1024L,
                TotalSwapMiB = totalSwapKiB / 1024L,
                AvailableSwapMiB = freeSwapKiB / 1024L,
                LoadAverage1m = Math.Round(load1m, 2),
                DiskAvailableGiB = diskAvailableGiB
            };
        }
        catch
        {
            return null;
        }
    }

    private static bool TryParseMemInfoKiB(string line, string prefix, out long value)
    {
        value = 0;
        if (!line.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var span = line.AsSpan(prefix.Length).TrimStart();
        var end = 0;
        while (end < span.Length && char.IsAsciiDigit(span[end]))
        {
            end++;
        }

        return end > 0 && long.TryParse(span[..end], NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }
}
