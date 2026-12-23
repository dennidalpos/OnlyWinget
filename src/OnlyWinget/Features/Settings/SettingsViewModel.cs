using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OnlyWinget.Application.App;
using OnlyWinget.Presentation;
using OnlyWinget.Services;

namespace OnlyWinget.Features.Settings;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly IAppSettingsService settingsService;
    private int saveVersion;

    [ObservableProperty]
    private string language;

    [ObservableProperty]
    private string theme;

    [ObservableProperty]
    private bool confirmDestructiveActions;

    [ObservableProperty]
    private bool diagnosticLogging;

    [ObservableProperty]
    private string logLevel;

    [ObservableProperty]
    private bool continueOperationsAfterFailure;

    [ObservableProperty]
    private bool bypassHashValidation;

    [ObservableProperty]
    private bool includeUnknownVersions;

    [ObservableProperty]
    private bool includePinnedPackages;

    [ObservableProperty]
    private int wingetRetryCount;

    internal SettingsViewModel(IAppSettingsService settingsService)
    {
        wingetRetryCount = Math.Clamp(settingsService.Current.WingetRetryCount, 0, OnlyWingetApplication.MaximumPackageOperationRetries);
        includeUnknownVersions = settingsService.Current.IncludeUnknownVersions;
        includePinnedPackages = settingsService.Current.IncludePinnedPackages;
        this.settingsService = settingsService;
        language = settingsService.Current.Language;
        theme = settingsService.Current.Theme;
        confirmDestructiveActions = settingsService.Current.ConfirmDestructiveActions;
        diagnosticLogging = settingsService.Current.DiagnosticLogging;
        logLevel = settingsService.Current.LogLevel;
        continueOperationsAfterFailure = settingsService.Current.ContinueOperationsAfterFailure;
        bypassHashValidation = settingsService.Current.BypassHashValidation;
    }

    /// <summary>True while the values in use are being copied back, so the page does not save them again.</summary>
    internal bool IsReloading { get; private set; }

    /// <summary>Saves the shown values. When the last requested save fails, shows the values in use again and rethrows.</summary>
    [RelayCommand]
    public async Task SaveAsync(CancellationToken cancellationToken)
    {
        var version = ++saveVersion;
        try
        {
            await settingsService.SaveAsync(
                new AppSettings(
                    Language,
                    Theme,
                    ConfirmDestructiveActions,
                    DiagnosticLogging,
                    LogLevel,
                    ContinueOperationsAfterFailure,
                    BypassHashValidation,
                    settingsService.Current.SidebarWidth,
                    IncludeUnknownVersions,
                    IncludePinnedPackages,
                    Math.Clamp(WingetRetryCount, 0, OnlyWingetApplication.MaximumPackageOperationRetries)),
                cancellationToken);
        }
        catch
        {
            // A later save carries every shown value, so its own outcome decides what to show.
            if (version == saveVersion) ShowCurrentSettings();
            throw;
        }
    }

    [RelayCommand]
    public async Task ResetAsync(CancellationToken cancellationToken)
    {
        try
        {
            await settingsService.ResetAsync(cancellationToken);
        }
        finally
        {
            ShowCurrentSettings();
        }
    }

    private void ShowCurrentSettings()
    {
        IsReloading = true;
        try
        {
            var current = settingsService.Current;
            Language = current.Language;
            Theme = current.Theme;
            ConfirmDestructiveActions = current.ConfirmDestructiveActions;
            DiagnosticLogging = current.DiagnosticLogging;
            LogLevel = current.LogLevel;
            ContinueOperationsAfterFailure = current.ContinueOperationsAfterFailure;
            BypassHashValidation = current.BypassHashValidation;
            IncludeUnknownVersions = current.IncludeUnknownVersions;
            IncludePinnedPackages = current.IncludePinnedPackages;
            WingetRetryCount = Math.Clamp(current.WingetRetryCount, 0, OnlyWingetApplication.MaximumPackageOperationRetries);
        }
        finally
        {
            IsReloading = false;
        }
    }
}
