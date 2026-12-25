using OnlyWinget.Controls;

namespace OnlyWinget.Tests;

public sealed class TableAccessibilityTests
{
    [Theory]
    [InlineData(200, 16, 216)]
    [InlineData(200, -16, 184)]
    [InlineData(100, -16, 90)]
    [InlineData(90, -16, 90)]
    [InlineData(5000, 16, 5016)]
    public void ResizeColumn_KeepsTheMinimumAndHasNoMaximum(double width, double delta, double expected) =>
        Assert.Equal(expected, TableAccessibility.ResizeColumn(width, delta));

    [Theory]
    [InlineData("Git", "Git.Git", "Select Git")]
    [InlineData("Unknown", "Git.Git", "Select Git.Git")]
    [InlineData("", "Git.Git", "Select Git.Git")]
    [InlineData(null, "Git.Git", "Select Git.Git")]
    [InlineData("Unknown", null, "Select Unknown")]
    public void RowSelectionName_UsesTheFirstTextThatTellsTheRowApart(string? primary, string? next, string expected) =>
        Assert.Equal(expected, TableAccessibility.RowSelectionName("Select {0}", [primary, next], "Unknown"));
}
