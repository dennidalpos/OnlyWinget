using OnlyWinget.Application.Activity;
using OnlyWinget.Application.Presentation;
using Xunit;

namespace OnlyWinget.Tests;

public class ActivityDayTests
{
    private static ActivityRow Row(string message) =>
        new(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), "time", ActivitySeverity.Information, "title", message, ActivityCategory.System);

    [Fact]
    public void DaysWithTheSameContentAreEqual()
    {
        var first = new ActivityDay("day", [Row("a"), Row("b")]);
        var second = new ActivityDay("day", [Row("a"), Row("b")]);

        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
    }

    [Fact]
    public void DaysWithADifferentLabelOrEntriesAreNotEqual()
    {
        var day = new ActivityDay("day", [Row("a"), Row("b")]);

        Assert.NotEqual(day, day with { Label = "giorno" });
        Assert.NotEqual(day, day with { Entries = [Row("a")] });
        Assert.NotEqual(day, day with { Entries = [Row("b"), Row("a")] });
    }
}
