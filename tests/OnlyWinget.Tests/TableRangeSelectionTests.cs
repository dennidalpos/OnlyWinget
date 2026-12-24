using OnlyWinget.Controls;

namespace OnlyWinget.Tests;

public sealed class TableRangeSelectionTests
{
    private sealed record Row(string Id, bool IsSelected);

    [Fact]
    public void RangeDeselectsTheSelectedRowsOutsideIt()
    {
        var rows = Rows("a+", "b+", "c", "d+", "e");

        var range = Resolve(rows, clicked: rows[2], anchor: rows[1]);

        Assert.Equal(["b", "c"], Ids(range?.Select));
        Assert.Equal(["a", "d"], Ids(range?.Deselect));
    }

    [Fact]
    public void ControlKeepsTheOtherRowsSelected()
    {
        var rows = Rows("a+", "b", "c");

        var range = Resolve(rows, clicked: rows[1], anchor: rows[2], keepOthers: true);

        Assert.Equal(["b", "c"], Ids(range?.Select));
        Assert.Empty(Ids(range?.Deselect));
    }

    [Fact]
    public void AnchorIsFoundAfterItsRowWasReplaced()
    {
        var rows = Rows("a", "b+", "c", "d");

        var range = Resolve(rows, clicked: rows[3], anchor: new Row("b", false));

        Assert.Equal(["b", "c", "d"], Ids(range?.Select));
    }

    [Fact]
    public void RowsSharingAKeyAreToldApartByInstance()
    {
        object[] rows = [new Row("same", false), new Row("x", false), new Row("same", true)];

        var range = Resolve(rows, clicked: rows[2], anchor: rows[1]);

        Assert.Equal(["x", "same"], Ids(range?.Select));
    }

    [Fact]
    public void RangeLeavesOutTheRowsThatCannotBeSelected()
    {
        var rows = Rows("a", "locked", "c");

        var range = Resolve(rows, clicked: rows[2], anchor: rows[0]);

        Assert.Equal(["a", "c"], Ids(range?.Select));
    }

    [Fact]
    public void MissingAnchorStartsFromTheFirstRowAndAFilteredOneGivesNoRange()
    {
        var rows = Rows("a", "b", "c");

        Assert.Equal(["a", "b"], Ids(Resolve(rows, clicked: rows[1], anchor: null)?.Select));
        Assert.Null(Resolve(rows, clicked: rows[1], anchor: new Row("hidden", true)));
    }

    private static object[] Rows(params string[] rows) =>
        [.. rows.Select(row => new Row(row.TrimEnd('+'), row.EndsWith('+')))];

    private static string[] Ids(IReadOnlyList<object>? rows) =>
        [.. Assert.IsAssignableFrom<IReadOnlyList<object>>(rows).Cast<Row>().Select(row => row.Id)];

    private static (IReadOnlyList<object> Select, IReadOnlyList<object> Deselect)? Resolve(
        IReadOnlyList<object> rows, object clicked, object? anchor, bool keepOthers = false) =>
        TableRangeSelection.Resolve(rows, clicked, anchor, row => ((Row)row).Id, row => ((Row)row).IsSelected, row => ((Row)row).Id != "locked", keepOthers);
}
