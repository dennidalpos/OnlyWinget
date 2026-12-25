namespace OnlyWinget.Application.Presentation;

public enum UiCommandId
{
    AddPreset,
    RenamePreset,
    RemovePreset,
    AddPresetPackage,
    EditPresetPackage,
    RemovePresetPackages,
    ImportPreset,
    ExportPreset,
    SaveWorkspace,
    InstallPreset,
    UninstallPreset,
    SearchPackages,
    InstallSearchResults,
    AddSearchResults,
    RefreshUpdates,
    ApplyUpdates,
    ScanWindowsUpdates,
    InstallWindowsUpdates,
    RefreshSources,
    UpdateSources,
    AddSource,
    RemoveSource,
    ResetSources,
    CancelOperation,
    ClearActivity,
    ExportActivity,
    DownloadWindowsUpdates,
    HideWindowsUpdates,
    ShowWindowsUpdates,
    RestartWindows,
    CancelRestart,
    LoadWindowsUpdateHistory,
    UninstallWindowsUpdates,
    ReinstallUpdates,
    ApplyAllUpdates,
    InstallAllWindowsUpdates
}

public enum UiCommandKind
{
    Primary,
    Secondary,
    Destructive,
    Cancel
}

public enum UiCommandPlacement
{
    Primary,
    Overflow
}

public sealed record UiCommand(
    UiCommandId Id,
    string LabelResourceKey,
    bool IsEnabled,
    UiCommandKind Kind = UiCommandKind.Secondary,
    UiCommandPlacement Placement = UiCommandPlacement.Primary,
    bool IsVisible = true,
    string? Icon = null,
    string? TooltipResourceKey = null,
    string? ConfirmationResourceKey = null,
    bool AlwaysConfirm = false)
{
    /// <summary>Whether to ask before running. Commands marked <see cref="AlwaysConfirm"/> ignore the user's setting.</summary>
    public bool RequiresConfirmation(bool confirmDestructiveActions) =>
        AlwaysConfirm || (confirmDestructiveActions && ConfirmationResourceKey is not null);
}
