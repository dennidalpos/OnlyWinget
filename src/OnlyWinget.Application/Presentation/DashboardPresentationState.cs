namespace OnlyWinget.Application.Presentation;

public sealed record DashboardPresentationState(
    bool? IsWingetAvailable,
    bool? IsWindowsUpdateAvailable,
    string? ActivePresetName,
    bool RebootRequired,
    bool IsBusy,
    string? Error);
