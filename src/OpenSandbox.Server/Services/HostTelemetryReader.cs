using System.Diagnostics;
using System.Globalization;
using OpenSandbox.Contracts;

namespace OpenSandbox.Server.Services;

/// <summary>
/// Reads lightweight live host CPU, memory, swap, load average, disk, and uptime metrics on Linux
/// for control-plane scheduling safety guards and cluster telemetry without shelling out or polling Docker.
/// </summary>
public static class HostTelemetryReader
{
    private static readonly object CpuSampleLock = new();
    private static (ulong Total, ulong Idle, long TimestampMs)? _lastCpuSample;
    private static double? _lastCpuUsagePercent;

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
                    if (TryParseMemInfoKiB(line, "MemTotal:", out var v))
                    {
                        totalMemKiB = v;
                    }
                    else if (TryParseMemInfoKiB(line, "MemAvailable:", out v))
                    {
                        availMemKiB = v;
                    }
                    else if (TryParseMemInfoKiB(line, "MemFree:", out v))
                    {
                        freeMemKiB = v;
                    }
                    else if (TryParseMemInfoKiB(line, "SwapTotal:", out v))
                    {
                        totalSwapKiB = v;
                    }
                    else if (TryParseMemInfoKiB(line, "SwapFree:", out v))
                    {
                        freeSwapKiB = v;
                    }
                }
            }

            if (availMemKiB <= 0)
            {
                availMemKiB = freeMemKiB;
            }

            if (totalMemKiB <= 0)
            {
                return null;
            }

            var (cpuCores, cpuUsagePercent) = ReadCpuMetrics();

            double load1m = 0;
            double? load5m = null;
            double? load15m = null;
            if (File.Exists("/proc/loadavg"))
            {
                var content = File.ReadAllText("/proc/loadavg");
                if (TryParseLoadAvg(content, out var l1, out var l5, out var l15))
                {
                    load1m = Math.Round(l1, 2);
                    load5m = l5.HasValue ? Math.Round(l5.Value, 2) : null;
                    load15m = l15.HasValue ? Math.Round(l15.Value, 2) : null;
                }
            }

            long diskTotalGiB = 0;
            long diskAvailableGiB = 0;
            try
            {
                var probePath = !string.IsNullOrWhiteSpace(volumesRootPath) && Directory.Exists(volumesRootPath)
                    ? volumesRootPath
                    : "/";
                var drive = new DriveInfo(probePath);
                diskTotalGiB = drive.TotalSize / (1024L * 1024L * 1024L);
                diskAvailableGiB = drive.AvailableFreeSpace / (1024L * 1024L * 1024L);
            }
            catch
            {
                // Ignore drive lookup failures on exotic mount layouts.
            }

            long? uptimeSeconds = null;
            if (File.Exists("/proc/uptime"))
            {
                var uptimeContent = File.ReadAllText("/proc/uptime");
                if (TryParseUptimeSeconds(uptimeContent, out var parsedUptime))
                {
                    uptimeSeconds = parsedUptime;
                }
            }

            return new NodeHostTelemetry
            {
                CpuCores = cpuCores > 0 ? cpuCores : Environment.ProcessorCount,
                CpuUsagePercent = cpuUsagePercent,
                TotalMemoryMiB = totalMemKiB / 1024L,
                AvailableMemoryMiB = availMemKiB / 1024L,
                TotalSwapMiB = totalSwapKiB / 1024L,
                AvailableSwapMiB = freeSwapKiB / 1024L,
                LoadAverage1m = load1m,
                LoadAverage5m = load5m,
                LoadAverage15m = load15m,
                DiskTotalGiB = diskTotalGiB,
                DiskAvailableGiB = diskAvailableGiB,
                UptimeSeconds = uptimeSeconds
            };
        }
        catch
        {
            return null;
        }
    }

    private static (int Cores, double? UsagePercent) ReadCpuMetrics()
    {
        if (!File.Exists("/proc/stat"))
        {
            return (Environment.ProcessorCount, null);
        }

        if (!TryReadProcStat(out var total1, out var idle1, out var cores))
        {
            return (Environment.ProcessorCount, null);
        }

        var nowMs = Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency;
        bool needsBootstrapSample;

        lock (CpuSampleLock)
        {
            if (_lastCpuSample is { } prev)
            {
                var elapsedMs = nowMs - prev.TimestampMs;
                if (elapsedMs < 500 && _lastCpuUsagePercent.HasValue)
                {
                    return (cores, _lastCpuUsagePercent);
                }

                if (elapsedMs > 0 && elapsedMs <= 600_000 && total1 > prev.Total)
                {
                    var pct = ComputeCpuUsagePercent(prev.Total, prev.Idle, total1, idle1);
                    _lastCpuSample = (total1, idle1, nowMs);
                    _lastCpuUsagePercent = pct;
                    return (cores, pct);
                }
            }

            needsBootstrapSample = true;
            _lastCpuSample = (total1, idle1, nowMs);
        }

        if (needsBootstrapSample)
        {
            Thread.Sleep(120);
            if (TryReadProcStat(out var total2, out var idle2, out var cores2))
            {
                var now2Ms = Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency;
                var pct = ComputeCpuUsagePercent(total1, idle1, total2, idle2);
                lock (CpuSampleLock)
                {
                    _lastCpuSample = (total2, idle2, now2Ms);
                    if (pct.HasValue)
                    {
                        _lastCpuUsagePercent = pct;
                    }
                }

                return (cores2 > 0 ? cores2 : cores, pct);
            }
        }

        return (cores, null);
    }

    private static bool TryReadProcStat(out ulong total, out ulong idle, out int cores)
    {
        total = 0;
        idle = 0;
        cores = 0;
        try
        {
            return TryParseProcStat(File.ReadLines("/proc/stat"), out total, out idle, out cores);
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryParseProcStat(IEnumerable<string> lines, out ulong total, out ulong idle, out int cores)
    {
        total = 0;
        idle = 0;
        cores = 0;
        var foundAggregate = false;

        foreach (var line in lines)
        {
            if (!foundAggregate && line.StartsWith("cpu ", StringComparison.Ordinal))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 5
                    && ulong.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var user)
                    && ulong.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var nice)
                    && ulong.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var system)
                    && ulong.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var idleVal))
                {
                    ulong iowait = parts.Length > 5 && ulong.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v5) ? v5 : 0;
                    ulong irq = parts.Length > 6 && ulong.TryParse(parts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v6) ? v6 : 0;
                    ulong softirq = parts.Length > 7 && ulong.TryParse(parts[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v7) ? v7 : 0;
                    ulong steal = parts.Length > 8 && ulong.TryParse(parts[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v8) ? v8 : 0;

                    // Note: guest/guest_nice (fields 9 & 10) are already included in user/nice in Linux /proc/stat.
                    idle = idleVal + iowait;
                    total = user + nice + system + idle + irq + softirq + steal;
                    foundAggregate = total > 0;
                }
            }
            else if (line.Length > 3 && line.StartsWith("cpu", StringComparison.Ordinal) && char.IsAsciiDigit(line[3]))
            {
                cores++;
            }
            else if (foundAggregate && !line.StartsWith("cpu", StringComparison.Ordinal))
            {
                break;
            }
        }

        return foundAggregate;
    }

    internal static double? ComputeCpuUsagePercent(ulong prevTotal, ulong prevIdle, ulong currTotal, ulong currIdle)
    {
        if (currTotal <= prevTotal)
        {
            return null;
        }

        var deltaTotal = currTotal - prevTotal;
        var deltaIdle = currIdle >= prevIdle ? currIdle - prevIdle : 0UL;
        var busyRatio = 1.0 - (double)deltaIdle / deltaTotal;
        return Math.Clamp(Math.Round(busyRatio * 100.0, 1), 0.0, 100.0);
    }

    internal static bool TryParseLoadAvg(string content, out double load1m, out double? load5m, out double? load15m)
    {
        load1m = 0;
        load5m = null;
        load15m = null;
        var parts = content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 1 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out load1m))
        {
            return false;
        }

        if (parts.Length >= 2 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var l5))
        {
            load5m = l5;
        }

        if (parts.Length >= 3 && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var l15))
        {
            load15m = l15;
        }

        return true;
    }

    internal static bool TryParseUptimeSeconds(string content, out long uptimeSeconds)
    {
        uptimeSeconds = 0;
        var parts = content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 1 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) || seconds < 0)
        {
            return false;
        }

        uptimeSeconds = (long)Math.Floor(seconds);
        return true;
    }

    internal static bool TryParseMemInfoKiB(string line, string prefix, out long value)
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
