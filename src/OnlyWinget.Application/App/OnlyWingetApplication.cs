using Microsoft.Extensions.Logging;
using OnlyWinget.Application.Activity;
using OnlyWinget.Application.Operations;
using OnlyWinget.Application.Presets;
using OnlyWinget.Application.Storage;
using OnlyWinget.Application.System;
using OnlyWinget.Application.Winget;
using OnlyWinget.Application.WindowsUpdate;
using OnlyWinget.Domain.Operations;
using OnlyWinget.Domain.Packages;
using OnlyWinget.Domain.Selection;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("OnlyWinget.Tests")]

namespace OnlyWinget.Application.App;

public sealed partial class OnlyWingetApplication(
    IWorkspaceStore workspaceStore,
    ISystemCapabilityService capabilityService,
    IPackageSearchService packageSearch,
    IPackageResolver packageResolver,
    IUpdateLoader updateLoader,
    IWindowsUpdateService windowsUpdateService,
    IWingetSourceService sourceService,
    IOperationExecutor operationExecutor,
    TimeProvider? timeProvider = null,
    ISourcePreferenceStore? sourcePreferenceStore = null,
    Microsoft.Extensions.Logging.ILogger<OnlyWingetApplication>? appLogger = null,
    IWindowsUpdateManagementService? updateManagement = null,
    ISystemRestartService? restartService = null)
{
    public bool ContinueOperationsAfterFailure { get; set; }
    public bool BypassHashValidation { get; set; }
    public const int DefaultPackageOperationRetries = 1;
    public const int MaximumPackageOperationRetries = 3;

    private int maxPackageOperationRetries = DefaultPackageOperationRetries;
    public int MaxPackageOperationRetries
    {
        get => maxPackageOperationRetries;
        set => maxPackageOperationRetries = Math.Clamp(value, 0, MaximumPackageOperationRetries);
    }
    public Action<string, Exception>? ExceptionLogger { get; set; }
    public Func<string, string>? LocalizeUserText { get; set; }
    /// <summary>Translates the messages of services that cannot read the resources. Logs keep the original text.</summary>
    public Func<string, string>? TranslateServiceMessage { get; set; }
    /// <summary>Formats numbers and dates in the texts for the user; null follows Windows.</summary>
    public global::System.Globalization.CultureInfo? FormatCulture { get; set; }
    public Action<AppLogLevel, string, string>? Logger { get; set; }

    private readonly PresetDocumentService presetDocuments = new();
    private readonly OperationPlanner operationPlanner = new();
    private readonly SelectionState<PackageIdentity> presetInstallSelection = new();
    private readonly SelectionState<PackageIdentity> searchSelection = new();
    private readonly SelectionState<PackageIdentity> updateSelection = new();
    private readonly SelectionState<WindowsUpdateIdentity> windowsUpdateSelection = new();
    private readonly List<PackageSearchResult> searchResults = [];
    private readonly List<PackageUpdate> updates = [];
    private readonly List<WindowsUpdateItem> windowsUpdates = [];
    private readonly List<WingetSource> sources = [];
    private readonly List<ActivityEntry> activity = [];
    private readonly List<OperationExecutionResult> lastOperationResults = [];
    private readonly Dictionary<PackageIdentity, CachedPackageResolution> packageMetadata = new();
    private static readonly TimeSpan PackageMetadataCacheDuration = TimeSpan.FromMinutes(5);
    private readonly List<WindowsUpdateInstallResult> lastWindowsUpdateResults = [];
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly ISourcePreferenceStore sourcePreferences = sourcePreferenceStore ?? new EmptySourcePreferenceStore();
    private readonly HashSet<string> disabledSources = new(StringComparer.OrdinalIgnoreCase);

    private bool defaultSourcesConfigured;
    private WorkspaceState workspace = WorkspaceState.Empty;
    private ApplicationBusyState busyState;
    private SystemCapabilities capabilities = SystemCapabilities.Unknown;
    private ClassifiedWingetError? sourceError;
    private readonly Dictionary<AppPage, string> pageErrors = [];
    private OperationProgress? operationProgress;
    private OperationSummary? operationSummary;
    private (int Planned, PackageAction? FinalAction)? packageBatch;
    private bool refusedWhileBusy;
    private readonly SemaphoreSlim operationGate = new(1, 1);
    private OnlyWingetState? cachedState;
    private bool isStateDirty = true;

    private readonly Lock stateLock = new();

    public OnlyWingetState State => CreateState();

    public event EventHandler? StateChanged;

    private OnlyWingetState CreateState()
    {
        lock (stateLock)
        {
            if (!isStateDirty && cachedState != null)
            {
                return cachedState;
            }

            var active = ActivePreset;
            cachedState = new OnlyWingetState(
                workspace,
                active,
                presetInstallSelection.Selected.ToArray(),
                presetInstallSelection.HeaderState,
                searchResults.ToArray(),
                searchSelection.Selected.ToArray(),
                searchSelection.HeaderState,
                updates.ToArray(),
                updateSelection.Selected.ToArray(),
                updateSelection.HeaderState,
                windowsUpdates.ToArray(),
                windowsUpdateSelection.Selected.ToArray(),
                windowsUpdateSelection.HeaderState,
                lastWindowsUpdateResults.ToArray(),
                SnapshotPackageMetadata(),
                capabilities,
                sources.OrderBy(source => source.Name, StringComparer.OrdinalIgnoreCase).ToArray(),
                sourceError,
                activity.ToArray(),
                lastOperationResults.ToArray(),
                operationProgress,
                busyState,
                new Dictionary<AppPage, string>(pageErrors),
                windowsUpdateHistory.ToArray(),
                historySelection.Selected.ToArray(),
                historySelection.HeaderState,
                restartPending,
                refusedWhileBusy,
                operationSummary);

            isStateDirty = false;
            return cachedState;
        }
    }

    private CancellationTokenSource? currentOperationCts;

    public void CancelCurrentOperation()
    {
        lock (stateLock)
        {
            try
            {
                currentOperationCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>
    /// Flags a request that could not start because an operation is running. The running operation is left untouched;
    /// the flag is one value, so repeated requests add nothing, and it is cleared when that operation ends.
    /// </summary>
    public void ReportRefusedRequest()
    {
        lock (stateLock)
        {
            if (busyState == ApplicationBusyState.Idle || refusedWhileBusy) return;
            refusedWhileBusy = true;
        }
        NotifyStateChanged();
    }

    private ApplicationActionResult RefuseBusy()
    {
        ReportRefusedRequest();
        return ApplicationActionResult.Failure(UserText("Error_OperationInProgress", "Another operation is already in progress."));
    }

    /// <summary>
    /// Runs one guarded operation for the page that started it. Its error goes to that page, or to
    /// <paramref name="errorPage"/> when it does not belong there.
    /// </summary>
    private async Task<ApplicationActionResult> RunAsync(
        ApplicationBusyState state,
        AppPage page,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task> action,
        string fallbackError,
        bool waitForTurn = false,
        AppPage? errorPage = null)
    {
        if (waitForTurn)
        {
            try
            {
                await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return ApplicationActionResult.Failure(UserText("Error_WorkspaceSaveCancelled", "Workspace save cancelled while waiting for another operation."));
            }
        }
        else if (!operationGate.Wait(0))
        {
            return RefuseBusy();
        }

        try
        {
            // Both caller and tracker cancellation stop the guarded operation.
            var operationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            UpdateState(() =>
            {
                currentOperationCts = operationCts;
                busyState = state;
                ClearErrors(page);
                operationProgress = null;
                operationSummary = null;
                refusedWhileBusy = false;
            });
            NotifyStateChanged();
            Logger?.Invoke(AppLogLevel.Verbose, $"Starting operation {state}...", "RunAsync");
            appLogger?.LogDebug("Starting operation {State}...", state);
            await action(operationCts.Token).ConfigureAwait(false);
            Logger?.Invoke(AppLogLevel.Verbose, $"Operation {state} completed successfully.", "RunAsync");
            appLogger?.LogDebug("Operation {State} completed successfully.", state);
            return ApplicationActionResult.Success;
        }
        catch (OperationCanceledException)
        {
            MarkProgressFailed();
            Logger?.Invoke(AppLogLevel.Information, $"Operation {state} was cancelled.", "RunAsync");
            appLogger?.LogInformation("Operation {State} was cancelled.", state);
            return Fail(UserText("Error_OperationCancelled", "Operation cancelled."), errorPage ?? page, state, isCancelled: true) with { IsCancelled = true };
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            MarkProgressFailed();
            Logger?.Invoke(AppLogLevel.Warning, $"Operation {state} failed with user error: {exception.Message}", "RunAsync");
            // Expected, user-facing failures (not found, winget exit codes) carry their detail in the message;
            // the stack trace only added noise. Unexpected exceptions are still logged in full below.
            appLogger?.LogWarning("Operation {State} failed: {Message}", state, exception.Message);
            return Fail(exception.Message, errorPage ?? page, state);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            MarkProgressFailed();
            ExceptionLogger?.Invoke("OnlyWingetApplication.RunAsync", exception);
            Logger?.Invoke(AppLogLevel.Error, $"Operation {state} failed: {exception}", "RunAsync");
            appLogger?.LogError(exception, "Operation {State} failed.", state);
            return Fail(fallbackError, errorPage ?? page, state);
        }
        finally
        {
            UpdateState(() =>
            {
                busyState = ApplicationBusyState.Idle;
                refusedWhileBusy = false;
                if (packageBatch is { } batch)
                {
                    operationSummary = OperationSummary.Create(lastOperationResults, batch.Planned, batch.FinalAction);
                    packageBatch = null;
                }
                currentOperationCts?.Dispose();
                currentOperationCts = null;
            });
            operationGate.Release();
            NotifyStateChanged();
        }
    }

    private ApplicationActionResult Run(AppPage page, Action action, bool requiresIdle = false)
    {
        if (requiresIdle && !operationGate.Wait(0))
        {
            return RefuseBusy();
        }
        try
        {
            UpdateState(() =>
            {
                if (requiresIdle) ClearErrors(page);
                action();
            });
            return ApplicationActionResult.Success;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return Fail(exception.Message, page);
        }
        finally
        {
            if (requiresIdle) operationGate.Release();
            NotifyStateChanged();
        }
    }

    private T ReadState<T>(Func<T> read)
    {
        lock (stateLock)
        {
            return read();
        }
    }

    private void UpdateState(Action update)
    {
        lock (stateLock)
        {
            // Invalidate before callbacks can read the changed state.
            isStateDirty = true;
            update();
        }
    }

    private void MarkProgressFailed() => UpdateState(() =>
    {
        if (operationProgress is not null)
        {
            operationProgress = operationProgress with { Phase = WingetProgressPhase.Failed };
        }
    });

    private void NotifyStateChanged()
    {
        lock (stateLock)
        {
            isStateDirty = true;
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private ApplicationActionResult ToggleSelection<TKey>(AppPage page, SelectionState<TKey> selection, TKey key)
        where TKey : notnull =>
        Run(page, () => selection.Toggle(key));

    // Other pages keep their error: the user may not have seen it yet.
    private void ClearErrors(AppPage page)
    {
        pageErrors.Remove(page);
        pageErrors.Remove(AppPage.Home);
    }

    private void RequireWinget()
    {
        var current = ReadState(() => capabilities);
        if (!current.CanUseWinget)
        {
            throw new NotSupportedException(current.WingetUnavailableMessage);
        }
    }

    private void RequireWindowsUpdate()
    {
        var current = ReadState(() => capabilities);
        if (!current.CanUseWindowsUpdate)
        {
            throw new NotSupportedException(current.WindowsUpdateUnavailableMessage);
        }
    }

    private ApplicationActionResult Fail(
        string error,
        AppPage page,
        ApplicationBusyState state = ApplicationBusyState.Idle,
        bool isCancelled = false)
    {
        UpdateState(() =>
        {
            // The operation tracker shows a failed package operation, but only once it has reported progress.
            // One cancelled before that has done nothing: it is not an error for the page.
            if (state != ApplicationBusyState.ExecutingOperation || (operationProgress is null && !isCancelled))
            {
                pageErrors[page] = error;
            }
        });
        var category = state switch
        {
            ApplicationBusyState.LoadingWorkspace or ApplicationBusyState.SavingWorkspace => ActivityCategory.Presets,
            ApplicationBusyState.Searching or ApplicationBusyState.RefreshingUpdates or
                ApplicationBusyState.ValidatingPackages or ApplicationBusyState.ExecutingOperation => ActivityCategory.Packages,
            ApplicationBusyState.ScanningWindowsUpdates or ApplicationBusyState.InstallingWindowsUpdates or
                ApplicationBusyState.LoadingWindowsUpdateHistory or ApplicationBusyState.ManagingWindowsUpdates => ActivityCategory.WindowsUpdate,
            ApplicationBusyState.ManagingSources => ActivityCategory.Sources,
            _ => ActivityCategory.System
        };
        AddActivity(category, ActivitySeverity.Error, UserText("Activity_ActionFailed", "Action failed"), error);
        return ApplicationActionResult.Failure(error);
    }

    private string UserText(string key, string fallback) => LocalizeUserText?.Invoke(key) ?? fallback;

    private string FormatUserText(string key, string fallback, params object[] arguments) =>
        string.Format(FormatCulture ?? global::System.Globalization.CultureInfo.CurrentCulture, UserText(key, fallback), arguments);

    private static string WindowsUpdateFingerprint(WindowsUpdateIdentity update) =>
        $"{update.UpdateId.ToUpperInvariant()}|{update.RevisionNumber}";

    private static bool PresetNameEquals(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private readonly record struct CachedPackageResolution(PackageResolution Resolution, DateTimeOffset ResolvedAt);
}
