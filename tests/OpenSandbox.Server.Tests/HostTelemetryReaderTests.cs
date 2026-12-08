using OpenSandbox.Server.Services;

namespace OpenSandbox.Server.Tests;

public sealed class HostTelemetryReaderTests
{
    [Fact]
    public void TryParseProcStat_ReadsAggregateTicksAndCoreCount()
    {
        var lines = new[]
        {
            "cpu  1000 50 450 8000 300 20 80 100 40 10",
            "cpu0 250 10 110 2000 75 5 20 25 10 2",
            "cpu1 250 15 115 2000 75 5 20 25 10 3",
            "cpu2 250 10 110 2000 75 5 20 25 10 2",
            "cpu3 250 15 115 2000 75 5 20 25 10 3",
            "intr 123456"
        };

        var ok = HostTelemetryReader.TryParseProcStat(lines, out var total, out var idle, out var cores);

        Assert.True(ok);
        Assert.Equal(4, cores);
        // idle = idleVal(8000) + iowait(300) = 8300
        Assert.Equal(8300UL, idle);
        // total = 1000+50+450+8000+300+20+80+100 = 10000 (guest 40 and guest_nice 10 excluded)
        Assert.Equal(10000UL, total);
    }

    [Fact]
    public void ComputeCpuUsagePercent_ComputesAccurateDelta()
    {
        var pct = HostTelemetryReader.ComputeCpuUsagePercent(
            prevTotal: 10000, prevIdle: 8300,
            currTotal: 11000, currIdle: 9050);

        // deltaTotal = 1000, deltaIdle = 750 -> busy = 250 / 1000 = 25.0%
        Assert.Equal(25.0, pct);
        Assert.Null(HostTelemetryReader.ComputeCpuUsagePercent(10000, 8000, 10000, 8000));
    }

    [Fact]
    public void TryParseLoadAvg_ReadsOneFiveFifteenMinutes()
    {
        var ok = HostTelemetryReader.TryParseLoadAvg("1.65 1.42 1.18 2/412 18923\n", out var l1, out var l5, out var l15);

        Assert.True(ok);
        Assert.Equal(1.65, l1);
        Assert.Equal(1.42, l5);
        Assert.Equal(1.18, l15);
    }

    [Fact]
    public void TryParseUptimeSeconds_ParsesWholeSeconds()
    {
        var ok = HostTelemetryReader.TryParseUptimeSeconds("1234567.89 9876543.21\n", out var seconds);

        Assert.True(ok);
        Assert.Equal(1234567L, seconds);
    }

    [Fact]
    public void TryParseMemInfoKiB_ExtractsValue()
    {
        Assert.True(HostTelemetryReader.TryParseMemInfoKiB("MemTotal:       65432100 kB", "MemTotal:", out var val));
        Assert.Equal(65432100L, val);
        Assert.False(HostTelemetryReader.TryParseMemInfoKiB("MemFree:        12345 kB", "MemTotal:", out _));
    }
}
