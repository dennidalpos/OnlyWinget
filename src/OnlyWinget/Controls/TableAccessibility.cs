namespace OnlyWinget.Controls;

/// <summary>Table rules behind keyboard resizing and accessible names.</summary>
internal static class TableAccessibility
{
    public const double MinimumColumnWidth = 90;
    public const double KeyboardResizeStep = 16;

    /// <summary>The width of a column after a pointer drag or a key press. There is no maximum.</summary>
    public static double ResizeColumn(double width, double delta) => Math.Max(width + delta, MinimumColumnWidth);

    /// <param name="cells">The row texts, from the primary column on.</param>
    /// <param name="placeholder">The text shown for a missing value, which does not tell rows apart.</param>
    public static string RowSelectionName(string format, IEnumerable<string?> cells, string placeholder)
    {
        var texts = cells.ToArray();
        var identity = texts.FirstOrDefault(text => !string.IsNullOrWhiteSpace(text) && text != placeholder)
            ?? texts.FirstOrDefault();
        return string.Format(format, identity);
    }
}
