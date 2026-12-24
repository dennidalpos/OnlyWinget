using OnlyWinget.Controls;
using System.Diagnostics.CodeAnalysis;

namespace OnlyWinget.Tests;

public sealed class TableRowKeyTests
{
    // Same property names as the rows shown by the app, which live in the WinUI project.
    private sealed record HistoryRow(
        string UpdateId, string Date, string Title, string KnowledgeBase,
        string Classification, string Result, string Error, bool IsSelected, bool CanSelect);

    private sealed record ScanRow(string UpdateId, int RevisionNumber, string Title);

    private static readonly HistoryRow Entry = new(string.Empty, "1/1", "Title", "KB1", "Quality", "Failed", "0x1", false, false);

    [Fact]
    public void HistoryRowsWithoutAnUpdateIdAreToldApartByWhatTheyShow()
    {
        HistoryRow[] others =
        [
            Entry with { Date = "2/1" },
            Entry with { Title = "Other" },
            Entry with { KnowledgeBase = "KB2" },
            Entry with { Classification = "Driver" },
            Entry with { Result = "Succeeded" },
            Entry with { Error = "0x2" },
            Entry with { UpdateId = "id" }
        ];

        Assert.All(others, other => Assert.NotEqual(Key(Entry), Key(other)));
    }

    [Fact]
    public void SelectingAHistoryRowKeepsItsKey() =>
        Assert.Equal(Key(Entry), Key(Entry with { IsSelected = true, CanSelect = true }));

    [Fact]
    public void ScanRowsAreIdentifiedByUpdateIdAndRevision()
    {
        Assert.Equal(Key(new ScanRow("id", 1, "a")), Key(new ScanRow("id", 1, "b")));
        Assert.NotEqual(Key(new ScanRow("id", 1, "a")), Key(new ScanRow("id", 2, "a")));
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "The test rows keep their properties.")]
    private static object Key(object row) => TableRowKey.Get(row, (type, name) =>
        type.GetProperty(name) is { } property ? property.GetValue : null);
}
