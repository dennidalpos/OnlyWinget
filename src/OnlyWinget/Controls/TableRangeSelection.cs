namespace OnlyWinget.Controls;

/// <summary>Resolves which rows a Shift+click selects and which ones it must deselect.</summary>
internal static class TableRangeSelection
{
    /// <returns>The rows to select and deselect, or null when the clicked row or the anchor is not in the table.</returns>
    public static (IReadOnlyList<object> Select, IReadOnlyList<object> Deselect)? Resolve(
        IReadOnlyList<object> rows,
        object clicked,
        object? anchor,
        Func<object, object> getKey,
        Func<object, bool> isSelected,
        Func<object, bool> isSelectable,
        bool keepOthers)
    {
        var clickedIndex = FindRow(rows, clicked, getKey);
        var anchorIndex = anchor is null ? 0 : FindRow(rows, anchor, getKey);
        if (clickedIndex < 0 || anchorIndex < 0) return null;

        var start = Math.Min(anchorIndex, clickedIndex);
        var end = Math.Max(anchorIndex, clickedIndex);
        var select = rows.Skip(start).Take(end - start + 1).Where(isSelectable).ToArray();
        var deselect = keepOthers
            ? []
            : rows.Where((row, index) => (index < start || index > end) && isSelected(row)).ToArray();
        return (select, deselect);
    }

    // Rows are immutable records replaced on every change, so an earlier row is found again by its key.
    private static int FindRow(IReadOnlyList<object> rows, object row, Func<object, object> getKey)
    {
        var key = getKey(row);
        var match = -1;
        for (var index = 0; index < rows.Count; index++)
        {
            if (ReferenceEquals(rows[index], row)) return index;
            if (match < 0 && Equals(getKey(rows[index]), key)) match = index;
        }

        return match;
    }
}
