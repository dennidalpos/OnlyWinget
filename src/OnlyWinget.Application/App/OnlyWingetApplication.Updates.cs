using Microsoft.Extensions.Logging;
using OnlyWinget.Application.Activity;
using OnlyWinget.Application.System;
using OnlyWinget.Application.Winget;
using OnlyWinget.Application.WindowsUpdate;
using OnlyWinget.Domain.Operations;
using OnlyWinget.Domain.Packages;

namespace OnlyWinget.Application.App;

public sealed partial class OnlyWingetApplication
{
    // Settable so tests do not wait in real time.
    internal TimeSpan ReinstallNameWaitLimit { get; set; } = TimeSpan.FromSeconds(60);
    internal TimeSpan ReinstallNamePollInterval { get; set; } = TimeSpan.FromSeconds(3);

    public async Task<ApplicationActionResult> RefreshUpdatesAsync(CancellationToken callerCancellationToken)
    {
        return await RunAsync(
                ApplicationBusyState.RefreshingUpdates,
                AppPage.WingetUpdates,
                callerCancellationToken,
                async cancellationToken =>
                {
                    RequireWinget();
                    var enabledSources = GetEnabledSourceNames();
                    if (enabledSources.Count == 0)
                    {
                        throw new InvalidOperationException(UserText("Error_EnableSourceForUpdates", "Enable at least one winget source before refreshing updates."));
                    }

                    var outcomes = await Task.WhenAll(enabledSources.Select(async source =>
                    {
                        var outcome = await updateLoader.LoadUpdatesAsync(source, cancellationToken).ConfigureAwait(false);
                        return (Source: source, Outcome: outcome);
                    })).ConfigureAwait(false);
                    var sourceErrors = outcomes
                        .Where(item => !item.Outcome.Succeeded && item.Outcome.Error?.Kind != WingetErrorKind.NoUpdates)
                        .Select(item => $"{item.Source}: {item.Outcome.Error?.Message ?? "winget upgrade failed."}")
                        .ToArray();
                    var distinctUpdates = outcomes.Where(item => item.Outcome.Succeeded)
                        .SelectMany(item => item.Outcome.Rows)
                        .DistinctBy(update => update.Package)
                        .ToArray();

                    if (sourceErrors.Length == outcomes.Length)
                    {
                        throw new InvalidOperationException(string.Join(Environment.NewLine, sourceErrors));
                    }

                    await RefreshPackageMetadataAsync(
                            distinctUpdates.Select(update => update.Package),
                            cancellationToken)
                        .ConfigureAwait(false);

                    var failedSources = outcomes
                        .Where(item => !item.Outcome.Succeeded && item.Outcome.Error?.Kind != WingetErrorKind.NoUpdates)
                        .Select(item => item.Source)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    UpdateState(() =>
                    {
                        var refreshedUpdates = distinctUpdates
                            .Concat(updates.Where(update =>
                                update.Package.Source is { } source && failedSources.Contains(source)))
                            .DistinctBy(update => update.Package)
                            .OrderBy(update => update.Name, StringComparer.OrdinalIgnoreCase)
                            .ToArray();
                        updates.Clear();
                        updates.AddRange(refreshedUpdates);
                        updateSelection.ReplaceAvailable(refreshedUpdates.Select(update => update.Package));
                    });
                    AddActivity(ActivityCategory.Packages, ActivitySeverity.Information, UserText("Activity_UpdatesRefreshed", "Updates refreshed"), FormatUserText("Activity_WindowsUpdateCount", "{0} update(s).", distinctUpdates.Length));

                    if (sourceErrors.Length > 0)
                    {
                        AddActivity(
                            ActivityCategory.Packages, ActivitySeverity.Warning,
                            UserText("Activity_SourcesNotRefreshed", "Some sources could not be refreshed"),
                            string.Join(Environment.NewLine, sourceErrors));
                    }
                },
                UserText("Error_UpdatesRefreshFailed", "Unable to refresh updates."))
            .ConfigureAwait(false);
    }

    public ApplicationActionResult ToggleUpdate(PackageIdentity package) => ToggleSelection(AppPage.WingetUpdates, updateSelection, package);

    public ApplicationActionResult ToggleAllUpdates() => Run(AppPage.WingetUpdates, updateSelection.ToggleAll);

    public ApplicationActionResult SetUpdatesSelection(IEnumerable<PackageIdentity> packages, bool isSelected) =>
        Run(AppPage.WingetUpdates, () => { foreach (var p in packages) updateSelection.SetSelected(p, isSelected); });

    public Task<ApplicationActionResult> ApplySelectedUpdatesAsync(
        CancellationToken cancellationToken,
        IProgress<OperationProgress>? progress = null) =>
        ApplyUpdatesAsync(false, cancellationToken, progress);

    public Task<ApplicationActionResult> ApplyAllUpdatesAsync(
        CancellationToken cancellationToken,
        IProgress<OperationProgress>? progress = null) =>
        ApplyUpdatesAsync(true, cancellationToken, progress);

    private Task<ApplicationActionResult> ApplyUpdatesAsync(
        bool all,
        CancellationToken cancellationToken,
        IProgress<OperationProgress>? progress)
    {
        var selections = ReadState(() => all
            ? updates.Select(update => new PackageSelection(update.Package, PackageAction.Upgrade, update.Name)).ToArray()
            : updateSelection.Selected.Select(package => new PackageSelection(package, PackageAction.Upgrade,
                updates.FirstOrDefault(update => update.Package.Equals(package))?.Name)).ToArray());
        return ExecutePlanAsync(new OperationPlan(all ? UserText("Plan_AllUpdates", "All updates") : UserText("Plan_SelectedUpdates", "Selected updates"), selections),
            AppPage.WingetUpdates, cancellationToken, progress);
    }

    /// <summary>Packages whose last upgrade failed because winget cannot upgrade across installer technologies.</summary>
    public static IReadOnlySet<PackageIdentity> PackagesNeedingReinstall(OnlyWingetState state) =>
        state.LastOperationResults
            .Where(result => result.Selection.Action == PackageAction.Upgrade
                && result.Error?.Kind == WingetErrorKind.InstallTechnologyMismatch)
            .Select(result => result.Selection.Package)
            .Where(package => state.Updates.Any(update => update.Package.Equals(package)))
            .ToHashSet();

    /// <summary>
    /// Replaces selected apps that winget cannot upgrade in place: uninstall the installed copy, then install the
    /// winget version. The install only runs after a successful uninstall; the caller confirms with the user first.
    /// </summary>
    public Task<ApplicationActionResult> ReinstallSelectedUpdatesAsync(
        CancellationToken cancellationToken,
        IProgress<OperationProgress>? progress = null) =>
        RunAsync(ApplicationBusyState.ExecutingOperation, AppPage.WingetUpdates, cancellationToken, async token =>
        {
            RequireWinget();
            var targets = ReadState(() =>
            {
                var needing = PackagesNeedingReinstall(State);
                return updates.Where(update => updateSelection.Selected.Contains(update.Package) &&
                    needing.Contains(update.Package)).ToArray();
            });
            if (targets.Length == 0)
            {
                throw new InvalidOperationException(UserText("Error_SelectForReinstall", "Select an update that needs reinstalling first."));
            }

            BeginPackageBatch(targets.Length, PackageAction.Install);
            var failures = new List<string>();
            for (var index = 0; index < targets.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var target = targets[index];
                var position = index;
                OperationProgress MapProgress(OperationProgress update, int phase)
                {
                    var packagePercent = (phase * 100 + update.Percentage) / 2;
                    return new OperationProgress(target.Package.Id, update.Phase,
                        (position * 100 + packagePercent) / targets.Length,
                        packagePercent, position, targets.Length);
                }

                var uninstall = new PackageSelection(target.Package, PackageAction.Uninstall, target.Name);
                try
                {
                    await ExecutePlanCoreAsync(new OperationPlan(FormatUserText("Plan_ReinstallUninstall", "Reinstall {0}: uninstall", target.Package.Id), [uninstall]),
                        token, progress, removeCompletedUpdates: false, mapProgress: update => MapProgress(update, 0)).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    failures.Add(target.Package.Id);
                    AddActivity(ActivityCategory.Packages, ActivitySeverity.Warning, target.Package.Id,
                        UserText("Activity_ReinstallUninstallFailed", "Uninstall did not complete; the app was not reinstalled."));
                    continue;
                }

                try
                {
                    await WaitForRemovalAsync(target.Package, token).ConfigureAwait(false);
                }
                catch (InvalidOperationException exception)
                {
                    failures.Add(target.Package.Id);
                    var error = new ClassifiedWingetError(WingetErrorKind.Unknown, exception.Message);
                    RecordOperationResults([new(uninstall, new(-1, string.Empty, string.Empty), error, 0)]);
                    continue;
                }
                catch (OperationCanceledException)
                {
                    // Recorded against the install: it is what was cancelled, and the uninstall result stays as it is.
                    var error = new ClassifiedWingetError(WingetErrorKind.Cancelled, UserText("Activity_ReinstallRemovalCancelled",
                        "Cancelled while waiting for the uninstaller, which may still be running. Nothing was reinstalled. Check whether the app is still installed; if it is not, install it again from Packages."));
                    RecordOperationResults([new(new PackageSelection(target.Package, PackageAction.Install),
                        new(-1, string.Empty, string.Empty), error, 0)]);
                    throw;
                }

                var install = new PackageSelection(target.Package, PackageAction.Install);
                try
                {
                    await WaitForNameRemovalAsync(target, token).ConfigureAwait(false);
                    // The old copy is gone by id: a same-named entry must not turn the install into "already present".
                    await ExecutePlanCoreAsync(new OperationPlan(FormatUserText("Plan_ReinstallInstall", "Reinstall {0}: install", target.Package.Id), [install]),
                        token, progress, mapProgress: update => MapProgress(update, 1), checkInstalledByName: false).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    failures.Add(target.Package.Id);
                    ReportInterruptedReinstall(target.Package);
                }
                catch (OperationCanceledException)
                {
                    ReportInterruptedReinstall(target.Package);
                    throw;
                }
            }

            token.ThrowIfCancellationRequested();
            if (failures.Count != 0)
            {
                throw new InvalidOperationException(FormatUserText("Error_ReinstallBatchFailed",
                    "Reinstallation did not complete for: {0}. See the operation results.", string.Join(", ", failures)));
            }

            CompletePackageProgress(targets.Length, progress);
        }, UserText("Error_ReinstallRemovalUnconfirmed", "Unable to confirm that the app was uninstalled."));

    private void ReportInterruptedReinstall(PackageIdentity package) =>
        AddActivity(ActivityCategory.Packages, ActivitySeverity.Error, package.Id,
            UserText("Activity_ReinstallInstallFailed", "The previous version was uninstalled but the new one failed to install. Install it again from Packages."));

    private async Task WaitForRemovalAsync(PackageIdentity package, CancellationToken cancellationToken)
    {
        var waited = global::System.Diagnostics.Stopwatch.StartNew();
        var announced = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = await packageResolver.CheckInstalledStatusAsync(package, cancellationToken).ConfigureAwait(false);
            if (!status.IsInstalled)
            {
                return;
            }

            if (!announced)
            {
                announced = true;
                AddActivity(ActivityCategory.Packages, ActivitySeverity.Information, package.Id,
                    UserText("Activity_ReinstallWaiting", "The uninstaller is still running. Finish its window; the new version installs as soon as the old one is gone."));
            }

            if (waited.Elapsed > TimeSpan.FromMinutes(10))
            {
                throw new InvalidOperationException(
                    FormatUserText("Error_ReinstallStillInstalled", "{0} is still installed. Finish or close its uninstaller, then try again.", package.Id));
            }

            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
        }
    }

    // Best effort: lets the old entry leave the installed list before installing, without ever blocking the install.
    private async Task WaitForNameRemovalAsync(PackageUpdate target, CancellationToken cancellationToken)
    {
        // The name from the update row is the installed entry's own; it falls back to the id when winget gives none.
        if (string.IsNullOrWhiteSpace(target.Name) ||
            string.Equals(target.Name, target.Package.Id, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ReinstallNameWaitLimit);
        try
        {
            while ((await packageResolver.FindInstalledByNameAsync(target.Name, limit.Token).ConfigureAwait(false)).IsInstalled)
            {
                await Task.Delay(ReinstallNamePollInterval, limit.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            appLogger?.LogDebug("Name removal wait ended for {PackageId}: {Message}", target.Package.Id, exception.Message);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    public async Task<ApplicationActionResult> ScanWindowsUpdatesAsync(
        WindowsUpdateOptions options,
        CancellationToken callerCancellationToken)
    {
        return await RunAsync(
                ApplicationBusyState.ScanningWindowsUpdates,
                AppPage.WindowsUpdates,
                callerCancellationToken,
                async cancellationToken =>
                {
                    RequireWindowsUpdate();
                    var outcome = await windowsUpdateService.ScanAsync(options, cancellationToken).ConfigureAwait(false);
                    RecordWindowsServiceWarnings(outcome.Warnings);
                    if (!outcome.Succeeded)
                    {
                        throw new InvalidOperationException(outcome.Error?.Message ?? UserText("Error_WindowsScanFailed", "Windows Update scan failed."));
                    }

                    UpdateState(() =>
                    {
                        windowsUpdates.Clear();
                        windowsUpdates.AddRange(outcome.Rows
                        .DistinctBy(update => WindowsUpdateFingerprint(update.Identity))
                        .OrderBy(update => update.Title, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(update => update.Identity.UpdateId, StringComparer.OrdinalIgnoreCase));
                        windowsUpdateSelection.ReplaceAvailable(windowsUpdates.Select(update => update.Identity));
                    });
                    AddActivity(ActivityCategory.WindowsUpdate, ActivitySeverity.Information, UserText("Activity_WindowsScanCompleted", "Windows Update scan completed"), FormatUserText("Activity_WindowsUpdateCount", "{0} update(s).", ReadState(() => windowsUpdates.Count)));
                },
                UserText("Error_WindowsScanUnavailable", "Unable to scan Windows Update."))
            .ConfigureAwait(false);
    }

    public ApplicationActionResult ToggleWindowsUpdate(WindowsUpdateIdentity update) =>
        ToggleSelection(AppPage.WindowsUpdates, windowsUpdateSelection, update);

    public ApplicationActionResult ToggleAllWindowsUpdates() => Run(AppPage.WindowsUpdates, windowsUpdateSelection.ToggleAll);

    public ApplicationActionResult SetWindowsUpdatesSelection(IEnumerable<WindowsUpdateIdentity> updates, bool isSelected) =>
        Run(AppPage.WindowsUpdates, () => { foreach (var u in updates) windowsUpdateSelection.SetSelected(u, isSelected); });

    public Task<ApplicationActionResult> InstallSelectedWindowsUpdatesAsync(
        WindowsUpdateOptions options,
        CancellationToken callerCancellationToken,
        IProgress<OperationProgress>? progress = null) =>
        InstallWindowsUpdatesAsync(options, false, callerCancellationToken, progress);

    public Task<ApplicationActionResult> InstallAllWindowsUpdatesAsync(
        WindowsUpdateOptions options,
        CancellationToken callerCancellationToken,
        IProgress<OperationProgress>? progress = null) =>
        InstallWindowsUpdatesAsync(options with { DownloadOnly = false, ShowHidden = false }, true, callerCancellationToken, progress);

    private async Task<ApplicationActionResult> InstallWindowsUpdatesAsync(
        WindowsUpdateOptions options,
        bool all,
        CancellationToken callerCancellationToken,
        IProgress<OperationProgress>? progress)
    {
        return await RunAsync(
                ApplicationBusyState.InstallingWindowsUpdates,
                AppPage.WindowsUpdates,
                callerCancellationToken,
                async cancellationToken =>
                {
                    RequireWindowsUpdate();
                    var (selected, searchFirst) = ReadState(() =>
                    {
                        var identities = all
                            ? windowsUpdates.Where(update => !update.IsHidden).Select(update => update.Identity).ToArray()
                            : windowsUpdateSelection.Selected.ToArray();
                        return (identities, OfferingServices(identities));
                    });
                    if (selected.Length == 0)
                    {
                        throw new InvalidOperationException(all
                            ? UserText("Error_NoVisibleWindowsUpdates", "Scan for available Windows updates before installing all.")
                            : UserText("Error_SelectWindowsUpdates", "Select at least one Windows update before installing."));
                    }

                    UpdateState(lastWindowsUpdateResults.Clear);
                    AddActivity(ActivityCategory.WindowsUpdate, ActivitySeverity.Information, UserText("Activity_WindowsInstallStarted", "Windows Update install started"), FormatUserText("Activity_WindowsUpdateCount", "{0} update(s).", selected.Length));
                    UpdateState(() => operationProgress = new OperationProgress("WindowsUpdate", WingetProgressPhase.Starting, 0, 0, selected.Length));
                    var forwardingProgress = new InlineProgress<OperationProgress>(update =>
                    {
                        UpdateState(() => operationProgress = update);
                        progress?.Report(update);
                        NotifyStateChanged();
                    });
                    var outcome = await windowsUpdateService.InstallAsync(selected, options with { SearchFirst = searchFirst }, cancellationToken, forwardingProgress).ConfigureAwait(false);
                    RecordWindowsServiceWarnings(outcome.Warnings);
                    // A failed or cancelled outcome can still carry rows for updates already processed: record them before reporting the error.
                    var selectedKeys = selected.Select(WindowsUpdateFingerprint).ToHashSet(StringComparer.Ordinal);
                    var rows = outcome.Rows.Where(result => selectedKeys.Contains(WindowsUpdateFingerprint(result.Identity))).ToArray();
                    RecordWindowsInstallResults(rows);
                    if (outcome.IsCancelled)
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }

                    if (!outcome.Succeeded)
                    {
                        var errorMsg = !string.IsNullOrWhiteSpace(outcome.Error?.Message)
                            ? outcome.Error.Message
                            : UserText("Error_WindowsInstallFailed", "Windows Update install failed.");
                        throw new InvalidOperationException(errorMsg);
                    }

                    var resultKeys = outcome.Rows.Select(result => WindowsUpdateFingerprint(result.Identity)).ToArray();
                    if (resultKeys.Length != selectedKeys.Count ||
                        resultKeys.Distinct(StringComparer.Ordinal).Count() != selectedKeys.Count ||
                        resultKeys.Any(key => !selectedKeys.Contains(key)))
                    {
                        throw new InvalidOperationException(UserText("Error_WindowsIncompleteResult", "Windows Update did not return a result for every selected update and revision. Scan again before retrying."));
                    }

                    var failedUpdates = rows.Where(result => !result.Succeeded).ToArray();
                    if (failedUpdates.Length > 0)
                    {
                        var failedTitles = string.Join(", ", failedUpdates.Select(f => f.Title));
                        throw new InvalidOperationException(FormatUserText("Error_WindowsUpdatesFailedFor", "One or more Windows updates failed: {0}", failedTitles));
                    }

                    UpdateState(() => operationProgress = operationProgress! with { Phase = WingetProgressPhase.Completed, Percentage = 100, PackagePercentage = 100, CompletedPackages = selected.Length });
                    progress?.Report(ReadState(() => operationProgress!));
                },
                UserText("Error_WindowsInstallUnavailable", "Unable to install Windows updates."))
            .ConfigureAwait(false);
    }

    /// <summary>The services that offered these updates in the last scan. Read it together with the selection.</summary>
    private WindowsUpdateOfferingService[] OfferingServices(IEnumerable<WindowsUpdateIdentity> selected)
    {
        var keys = selected.Select(WindowsUpdateFingerprint).ToHashSet(StringComparer.Ordinal);
        return windowsUpdates.Where(update => keys.Contains(WindowsUpdateFingerprint(update.Identity)))
            .Select(update => update.Service)
            .OfType<WindowsUpdateOfferingService>()
            .Distinct()
            .ToArray();
    }

    /// <summary>Shows and logs the additional services that were not searched, also when the operation failed.</summary>
    private void RecordWindowsServiceWarnings(IReadOnlyList<WindowsUpdateServiceWarning> warnings)
    {
        foreach (var warning in warnings)
        {
            var service = string.IsNullOrWhiteSpace(warning.ServiceName) ? warning.ServiceId : $"{warning.ServiceName} ({warning.ServiceId})";
            var message = warning.Reason == WindowsUpdateServiceWarningReason.TimedOut
                ? FormatUserText("Activity_WindowsServiceTimedOut", "{0} did not respond within 2 minutes. Its updates may be missing.", service)
                : FormatUserText("Activity_WindowsServiceFailed", "The search on {0} failed. Its updates may be missing. Details: {1}", service, warning.Detail ?? string.Empty);
            AddActivity(ActivityCategory.WindowsUpdate, ActivitySeverity.Warning, UserText("Activity_WindowsServiceSkipped", "Update service not searched"), message);
        }
    }

    private void RecordWindowsInstallResults(IReadOnlyList<WindowsUpdateInstallResult> rows)
    {
        UpdateState(() => lastWindowsUpdateResults.AddRange(rows));
        foreach (var result in rows)
        {
            var severity = result.Succeeded ? ActivitySeverity.Success : ActivitySeverity.Error;
            var logMessage = result.Succeeded
                ? UserText("Activity_WindowsCompleted", "Completed.")
                : DescribeWindowsFailure(result);
            AddActivity(ActivityCategory.WindowsUpdate, severity, result.Title, logMessage);
            Logger?.Invoke(
                result.Succeeded ? AppLogLevel.Verbose : AppLogLevel.Error,
                $"[Windows Update Result] Title: {result.Title}, Succeeded: {result.Succeeded}, ResultCode: {result.ResultCode}, Message: {result.Message}",
                nameof(InstallWindowsUpdatesAsync));
        }

        if (rows.Any(result => result.RebootRequired))
        {
            AddActivity(ActivityCategory.WindowsUpdate, ActivitySeverity.Information, UserText("Activity_RestartRequired", "Restart required"), UserText("Activity_WindowsRestartAfterInstall", "One or more Windows updates require a restart."));
        }
    }

    private string DescribeWindowsFailure(WindowsUpdateInstallResult result)
    {
        var code = FormatUserText("Activity_ResultCode", "Result Code: {0}", result.ResultCode);
        return string.IsNullOrWhiteSpace(result.Message) ? code : $"{result.Message} ({code})";
    }

    internal static string CleanVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version)) return string.Empty;

        int firstDigitIndex = -1;
        for (int i = 0; i < version.Length; i++)
        {
            if (char.IsDigit(version[i]))
            {
                firstDigitIndex = i;
                break;
            }
        }

        if (firstDigitIndex >= 0)
        {
            return version[firstDigitIndex..].Trim();
        }

        return version.Trim();
    }

    internal static bool IsUpToDate(string? installed, string? available)
    {
        if (string.IsNullOrWhiteSpace(installed)) return false;
        if (string.IsNullOrWhiteSpace(available)) return false;

        installed = CleanVersion(installed);
        available = CleanVersion(available);

        if (Version.TryParse(installed, out var installedVer) && Version.TryParse(available, out var availableVer))
        {
            return installedVer >= availableVer;
        }

        // WinGet owns the ordering of versions outside System.Version's numeric format.
        return false;
    }
}
