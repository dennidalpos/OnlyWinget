using OnlyWinget.Application.Activity;
using OnlyWinget.Application.Presentation;
using Xunit;

namespace OnlyWinget.Tests;

// WinUI names list items and groups after ToString(), which screen readers read aloud.
public class AccessibleNameTests
{
    private static ActivityRow Row(string title, string message) =>
        new(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), "time", ActivitySeverity.Information, title, message);

    [Theory]
    [InlineData("Sources updated", "Sources: 3.", "Sources updated. Sources: 3.")]
    [InlineData("Sources updated.", "Sources: 3.", "Sources updated. Sources: 3.")]
    [InlineData("Restart now?", "Required", "Restart now? Required")]
    [InlineData("Failed!", "Code 1", "Failed! Code 1")]
    [InlineData("Result:", "done", "Result: done")]
    [InlineData("Working…", "Please wait", "Working… Please wait")]
    [InlineData("Sources updated", "", "Sources updated")]
    [InlineData("Sources updated.", "  ", "Sources updated.")]
    [InlineData("", "Only a message", "Only a message")]
    public void ActivityRowIsNamedByTitleAndMessage(string title, string message, string expected) =>
        Assert.Equal(expected, Row(title, message).ToString());

    [Fact]
    public void ActivityDayIsNamedByItsLabel() =>
        Assert.Equal("venerdì 25 dicembre 2026", new ActivityDay("venerdì 25 dicembre 2026", [Row("a", "b")]).ToString());

    [Fact]
    public void SourceRowIsNamedByTheSource() =>
        Assert.Equal("winget", new SourceRow("winget", "https://example.test", "type", "status", true).ToString());
}
