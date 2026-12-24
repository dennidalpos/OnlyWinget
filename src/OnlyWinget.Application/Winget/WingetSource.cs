namespace OnlyWinget.Application.Winget;

public sealed record WingetSource(
    string Name,
    string Argument,
    WingetSourceStatus Status,
    bool IsEnabled = true)
{
    // Decided by name: winget's "Explicit" flag only means "not searched unless named", not "added by the user".
    public static bool IsDefaultName(string name) =>
        name.Equals("winget", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("msstore", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("winget-font", StringComparison.OrdinalIgnoreCase);
}
