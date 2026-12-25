using OnlyWinget.Application.Activity;

namespace OnlyWinget.Application.Presentation;

public sealed record ActivityRow(
    DateTimeOffset Timestamp,
    string TimestampDisplay,
    ActivitySeverity Severity,
    string Title,
    string Message,
    ActivityCategory Category = ActivityCategory.System)
{
    // WinUI takes the accessible name of a list item from ToString().
    public override string ToString()
    {
        if (string.IsNullOrWhiteSpace(Message)) return Title;
        var separator = Title.Length != 0 && ".!?:;…".Contains(Title[^1]) ? " " : ". ";
        return Title.Length == 0 ? Message : $"{Title}{separator}{Message}";
    }
}
