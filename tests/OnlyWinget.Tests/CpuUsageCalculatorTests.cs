using OnlyWinget.Infrastructure.System;
using Xunit;

namespace OnlyWinget.Tests;

public class CpuUsageCalculatorTests
{
    private static TimeSpan At(int seconds) => TimeSpan.FromSeconds(seconds);

    [Fact]
    public void FirstSampleIsOnlyAReference()
    {
        Assert.Null(new CpuUsageCalculator().Add(900, 1000, At(0)));
    }

    [Fact]
    public void UsageIsMeasuredBetweenTwoSamples()
    {
        var calculator = new CpuUsageCalculator();
        calculator.Add(900, 1000, At(0));

        Assert.Equal(75.0, calculator.Add(925, 1100, At(5)));
        Assert.Equal(10.0, calculator.Add(1015, 1200, At(10)));
    }

    [Theory]
    [InlineData(1100)]
    [InlineData(1050)]
    public void NoElapsedTimeKeepsTheLastValueAndTheReference(long totalTime)
    {
        var calculator = new CpuUsageCalculator();
        calculator.Add(900, 1000, At(0));
        calculator.Add(925, 1100, At(5));

        Assert.Equal(75.0, calculator.Add(925, totalTime, At(6)));
        Assert.Equal(50.0, calculator.Add(975, 1200, At(10)));
    }

    [Fact]
    public void SampleTakenTooSoonKeepsTheLastValueAndTheReference()
    {
        var calculator = new CpuUsageCalculator();
        calculator.Add(900, 1000, At(0));
        calculator.Add(925, 1100, At(5));

        Assert.Equal(75.0, calculator.Add(935, 1110, At(5) + TimeSpan.FromMilliseconds(20)));
        Assert.Equal(50.0, calculator.Add(975, 1200, At(10)));
    }

    [Fact]
    public void NoElapsedTimeWithoutAPreviousValueYieldsNothing()
    {
        var calculator = new CpuUsageCalculator();
        calculator.Add(900, 1000, At(0));

        Assert.Null(calculator.Add(900, 1000, At(0)));
    }

    [Fact]
    public void StaleReferenceIsReplaced()
    {
        var calculator = new CpuUsageCalculator();
        calculator.Add(900, 1000, At(0));
        calculator.Add(925, 1100, At(5));

        Assert.Null(calculator.Add(1000, 2000, At(36)));
        Assert.Null(calculator.Add(1000, 2000, At(36)));
        Assert.Equal(60.0, calculator.Add(1040, 2100, At(41)));
    }

    [Theory]
    [InlineData(850, 100.0)]
    [InlineData(1200, 0.0)]
    public void UsageIsClamped(long idleTime, double expected)
    {
        var calculator = new CpuUsageCalculator();
        calculator.Add(900, 1000, At(0));

        Assert.Equal(expected, calculator.Add(idleTime, 1100, At(5)));
    }
}
