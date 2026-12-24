using OnlyWinget.Infrastructure.System;
using Xunit;

namespace OnlyWinget.Tests;

public class PcMetricsServiceTests
{
    [Fact]
    public void GetCurrentMetrics_ReturnsValidMetrics()
    {
        var service = new PcMetricsService();
        var metrics = service.GetCurrentMetrics();

        Assert.NotNull(metrics);
        Assert.InRange(metrics.CpuUsagePercent, 0.0, 100.0);
        Assert.True(metrics.RamUsagePercent >= 0.0);
        Assert.NotNull(metrics.RamUsedGb);
        Assert.NotNull(metrics.RamTotalGb);
        Assert.True(metrics.RamTotalGb > 0.0);
        Assert.True(metrics.DiskUsagePercent >= 0.0);
        Assert.NotNull(metrics.DiskFreeGb);
        Assert.NotNull(metrics.DiskTotalGb);
        Assert.True(metrics.DiskTotalGb > 0.0);
        Assert.True(metrics.Uptime >= TimeSpan.Zero);
        Assert.False(string.IsNullOrWhiteSpace(metrics.OsVersionText));
        Assert.True(Enum.IsDefined(metrics.NetworkStatus));
    }

    [Fact]
    public void FirstReadingMeasuresACurrentIntervalInsteadOfTheAverageSinceBoot()
    {
        var service = new PcMetricsService(Samples((900, 1000), (910, 1100)));

        Assert.Equal(90.0, service.GetCurrentMetrics().CpuUsagePercent);
    }

    [Fact]
    public void CpuSampleStateIsNotSharedBetweenInstances()
    {
        var first = new PcMetricsService(Samples((900, 1000), (910, 1100)));
        var second = new PcMetricsService(Samples((5000, 6000), (5075, 6100)));

        first.GetCurrentMetrics();

        Assert.Equal(25.0, second.GetCurrentMetrics().CpuUsagePercent);
    }

    [Fact]
    public void UnavailableSystemTimesReportZero()
    {
        Assert.Equal(0.0, new PcMetricsService(() => null).GetCurrentMetrics().CpuUsagePercent);
    }

    private static Func<(long Idle, long Total)?> Samples(params (long Idle, long Total)[] samples)
    {
        var queue = new Queue<(long Idle, long Total)>(samples);
        return () => queue.Dequeue();
    }
}
