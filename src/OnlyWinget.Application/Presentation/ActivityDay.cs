namespace OnlyWinget.Application.Presentation;

public sealed record ActivityDay(string Label, IReadOnlyList<ActivityRow> Entries)
{
    // The generated equality would compare the list by reference, and every refresh builds a new one.
    public bool Equals(ActivityDay? other) =>
        other is not null && Label == other.Label && Entries.SequenceEqual(other.Entries);

    public override int GetHashCode() => HashCode.Combine(Label, Entries.Count);

    // WinUI takes the accessible name of a group from ToString().
    public override string ToString() => Label;
}
