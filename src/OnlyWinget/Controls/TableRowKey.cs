namespace OnlyWinget.Controls;

/// <summary>Identity of a table row across model updates, which replace the row instances.</summary>
internal static class TableRowKey
{
    // History rows have no revision and may have no update ID: only what they show tells two entries apart.
    // Selection state stays out, or a row would change identity when it is selected.
    private static readonly string[] HistoryProperties =
        ["UpdateId", "Date", "Title", "KnowledgeBase", "Classification", "Result", "Error"];

    public static object Get(object item, Func<Type, string, Func<object, object?>?> getGetter)
    {
        var type = item.GetType();
        string Read(string property) => getGetter(type, property)?.Invoke(item)?.ToString() ?? string.Empty;

        if (getGetter(type, "PackageId") != null)
        {
            return $"{Read("Source")}|{Read("PackageId")}";
        }

        if (getGetter(type, "UpdateId") != null)
        {
            return getGetter(type, "RevisionNumber") != null
                ? $"{Read("UpdateId")}|{Read("RevisionNumber")}"
                : string.Join('|', HistoryProperties.Select(Read));
        }

        return getGetter(type, "Name") != null ? Read("Name") : item;
    }
}
