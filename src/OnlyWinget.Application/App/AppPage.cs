namespace OnlyWinget.Application.App;

/// <summary>The pages an error can belong to. Home also owns the errors that have no page of their own.</summary>
public enum AppPage
{
    Home,
    Presets,
    Search,
    WingetUpdates,
    WindowsUpdates,
    WindowsUpdateHistory,
    Sources,
    Activity,
    Settings
}
