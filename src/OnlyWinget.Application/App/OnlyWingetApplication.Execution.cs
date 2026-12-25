using Microsoft.Extensions.Logging;
using OnlyWinget.Application.Activity;
using OnlyWinget.Application.System;
using OnlyWinget.Application.Winget;
using OnlyWinget.Domain.Operations;
using OnlyWinget.Domain.Packages;
using OnlyWinget.Domain.Presets;

namespace OnlyWinget.Application.App;

public sealed partial class OnlyWingetApplication
{
    public async Task<ApplicationActionResult> ApplyActivePresetAsync(
        PackageAction action,
        CancellationToken cancellationToken,
        IProgress<OperationProgress>? progress = null)
    {
        var plan = ReadState(() =>
        {
            var active = RequireActivePreset();
            var includedPackages = active.Packages
                .Where(package => presetInstallSelection.Selected.Contains(package))
                .ToArray();
            return operationPlanner.CreatePresetPlan(new Preset(active.Name, includedPackages), action);
        });
        return await ExecutePlanAsync(plan, AppPage.Presets, cancellationToken, progress).ConfigureAwait(false);
    }

    public ApplicationActionResult ClearActivity() =>
        Run(AppPage.Activity, () =>
        {
            activity.Clear();
            ClearErrors(AppPage.Activity);
        });

    public ApplicationActionResult RestoreActivity(IEnumerable<ActivityEntry> entries) =>
        Run(AppPage.Activity, () =>
        {
            ArgumentNullException.ThrowIfNull(entries);
            activity.Clear();
            activity.AddRange(entries);
            ClearErrors(AppPage.Activity);
        });

    /// <summary>Starts work outside the guarded operations, such as a file export: like them, it clears the errors of its page.</summary>
    public void BeginExternalOperation(AppPage page) => Run(page, () => ClearErrors(page));

    /// <summary>Reports a failure outside the guarded operations on the page that raised it. A running operation is left untouched.</summary>
    public ApplicationActionResult ReportExternalFailure(AppPage page, string message) =>
        Run(page, () => throw new InvalidOperationException(
            string.IsNullOrWhiteSpace(message) ? "External operation failed." : message.Trim()));

    private Task<ApplicationActionResult> ExecutePlanAsync(
        OperationPlan plan,
        AppPage page,
        CancellationToken cancellationToken,
        IProgress<OperationProgress>? progress) =>
        RunAsync(ApplicationBusyState.ExecutingOperation, page, cancellationToken, async token =>
        {
            RequireWinget();
            if (plan.HasWork) UpdateState(lastOperationResults.Clear);
            await ExecutePlanCoreAsync(plan, token, progress).ConfigureAwait(false);
        }, "Unable to complete the operation.");

    private async Task ExecutePlanCoreAsync(
        OperationPlan plan,
        CancellationToken cancellationToken,
        IProgress<OperationProgress>? progress,
        bool removeCompletedUpdates = true,
        Func<OperationProgress, OperationProgress>? mapProgress = null,
        bool checkInstalledByName = true)
    {
        if (!plan.HasWork)
        {
            throw new InvalidOperationException("Select at least one package before applying an operation.");
        }

        var validatedSelections = new List<PackageSelection>();
        var validationFailures = new List<OperationExecutionResult>();
        var completedValidation = new HashSet<PackageSelection>();

        try
        {
            foreach (var selection in plan.Selections)
            {
                try
                {
                    if (selection.Action == PackageAction.Uninstall)
                    {
                        // WinGet validates one installed match; remote show is unnecessary.
                        cancellationToken.ThrowIfCancellationRequested();
                        validatedSelections.Add(selection);
                        continue;
                    }

                    var validated = await ValidatePackageAsync(selection.Package, cancellationToken).ConfigureAwait(false);

                    // Skip packages whose installed version already satisfies the action.
                    if (selection.Action is PackageAction.Install or PackageAction.Upgrade)
                    {
                        var installedStatus = await packageResolver.CheckInstalledStatusAsync(validated.Package, cancellationToken).ConfigureAwait(false);
                        if (checkInstalledByName && !installedStatus.IsInstalled && selection.Action == PackageAction.Install &&
                            !string.IsNullOrWhiteSpace(validated.Name) &&
                            !string.Equals(validated.Name, validated.Package.Id, StringComparison.OrdinalIgnoreCase))
                        {
                            // The same product can be installed under another id (an EXE build winget correlates
                            // to Google.Chrome.EXE while the list asks for Google.Chrome): installing again fails.
                            installedStatus = await packageResolver.FindInstalledByNameAsync(validated.Name, cancellationToken).ConfigureAwait(false);
                        }

                        if (installedStatus.IsInstalled)
                        {
                            var skipMessage = selection.Action switch
                            {
                                PackageAction.Install when installedStatus.InstalledId is { } installedId =>
                                    $"Package is already present as {installedId} (Installed: {installedStatus.InstalledVersion}).",
                                PackageAction.Install => $"Package is already present (Installed: {installedStatus.InstalledVersion}).",
                                PackageAction.Upgrade when IsUpToDate(installedStatus.InstalledVersion, validated.Version) =>
                                    $"Package is already updated (Installed: {installedStatus.InstalledVersion}, Available: {validated.Version}).",
                                _ => null
                            };

                            if (skipMessage is not null)
                            {
                                var resultRow = new WingetCommandResult(0, skipMessage, string.Empty);
                                var executionResult = new OperationExecutionResult(
                                    new PackageSelection(validated.Package, selection.Action, selection.InstalledName),
                                    resultRow,
                                    null, AttemptCount: 0);
                                completedValidation.Add(selection);
                                RecordOperationResults([executionResult]);
                                continue;
                            }
                        }
                    }

                    validatedSelections.Add(new PackageSelection(validated.Package, selection.Action, selection.InstalledName));
                }
                catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
                {
                    var error = new ClassifiedWingetError(WingetErrorKind.Unknown, exception.Message);
                    var failedResult = new OperationExecutionResult(selection,
                        new WingetCommandResult(-1, string.Empty, exception.Message), error, AttemptCount: 0);
                    validationFailures.Add(failedResult);
                    completedValidation.Add(selection);
                    RecordOperationResults([failedResult]);
                    if (!ContinueOperationsAfterFailure) throw;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            RecordOperationResults(plan.Selections.Where(selection => !completedValidation.Contains(selection))
                .Select(selection => new OperationExecutionResult(selection,
                    new WingetCommandResult(-1, string.Empty, string.Empty),
                    new ClassifiedWingetError(WingetErrorKind.Cancelled, "Operation cancelled before this package started."),
                    AttemptCount: 0)).ToArray());
            throw;
        }

        var validatedPlan = new OperationPlan(plan.Name, validatedSelections);
        if (validatedSelections.Count > 0)
        {
            AddActivity(ActivityCategory.Packages, ActivitySeverity.Information, "Operation started", plan.Name);
            var starting = new OperationProgress(string.Empty, WingetProgressPhase.Starting, 0, 0, 0, plan.Selections.Count);
            UpdateState(() => operationProgress = mapProgress?.Invoke(starting) ?? starting);
            var forwardingProgress = new InlineProgress<OperationProgress>(update =>
            {
                var reported = mapProgress?.Invoke(update) ?? update;
                UpdateState(() => operationProgress = reported);
                progress?.Report(reported);
                NotifyStateChanged();
            });
            OperationExecutionSummary summary;
            try
            {
                summary = await operationExecutor.ExecuteAsync(
                validatedPlan,
                cancellationToken,
                forwardingProgress,
                ContinueOperationsAfterFailure,
                MaxPackageOperationRetries,
                    BypassHashValidation).ConfigureAwait(false);
            }
            catch (OperationExecutionCanceledException exception)
            {
                RecordOperationResults(exception.Summary.Results, removeCompletedUpdates);
                await InspectIncompleteOperationsAsync(exception.Summary.Results).ConfigureAwait(false);
                throw;
            }
            RecordOperationResults(summary.Results, removeCompletedUpdates);
            await InspectIncompleteOperationsAsync(summary.Results).ConfigureAwait(false);

            if (!summary.Succeeded || validationFailures.Count > 0)
            {
                var failedPackages = summary.Results
                    .Where(r => !r.Succeeded)
                    .Select(DescribeFailure)
                    .Concat(validationFailures.Select(f => $"{f.Selection.Package.Id} (validation)"))
                    .Distinct()
                    .ToArray();
                var detail = failedPackages.Length > 0
                    ? $"One or more winget operations failed: {string.Join(", ", failedPackages)}"
                    : "One or more winget operations failed.";
                throw new InvalidOperationException(detail);
            }

            if (mapProgress is null)
            {
                CompletePackageProgress(plan.Selections.Count, progress);
            }
        }
        else if (validationFailures.Count > 0)
        {
            throw new InvalidOperationException("One or more winget operations failed.");
        }
    }

    private void CompletePackageProgress(int total, IProgress<OperationProgress>? progress)
    {
        UpdateState(() => operationProgress = new OperationProgress(operationProgress?.PackageId ?? string.Empty,
            WingetProgressPhase.Completed, 100, 100, total, total));
        progress?.Report(ReadState(() => operationProgress!));
    }

    // A failed or cancelled installer may have changed the system. Probe it independently for the activity log.
    private async Task InspectIncompleteOperationsAsync(
        IReadOnlyList<OperationExecutionResult> results)
    {
        var incomplete = results
            .Where(result => !result.Succeeded
                && result.Selection.Action is PackageAction.Install or PackageAction.Upgrade
                && result.AttemptCount > 0)
            .ToArray();
        if (incomplete.Length == 0)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        foreach (var result in incomplete)
        {
            var package = result.Selection.Package;
            try
            {
                var status = await packageResolver.CheckInstalledStatusAsync(package, timeout.Token).ConfigureAwait(false);
                var state = status.IsInstalled
                    ? $"still installed (version {status.InstalledVersion}); the {result.Selection.Action.ToString().ToLowerInvariant()} did not complete."
                    : result.Selection.Action == PackageAction.Upgrade
                        ? "the installed version could not be confirmed by id, so the package was left unchanged."
                        : "not installed.";
                AddActivity(ActivityCategory.Packages, ActivitySeverity.Warning, package.Id, $"State after the failed operation: {state}");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                appLogger?.LogDebug("Installed-state check after failure skipped for {PackageId}: {Message}", package.Id, exception.Message);
            }
        }
    }

    private string DescribeFailure(OperationExecutionResult result)
    {
        var id = result.Selection.Package.Id;
        if (result.Error is not { } error)
        {
            return id;
        }

        var code = error.ExitCodeHex ?? $"0x{unchecked((uint)result.CommandResult.ExitCode):X8}";
        if (error.Kind == WingetErrorKind.Cancelled)
        {
            return id;
        }

        var guidance = WingetErrorGuidance.For(error.Kind, result.Selection.Action, LocalizeUserText);
        return guidance is null ? $"{id} ({code} {error.Kind})" : $"{id} ({code} {error.Kind}): {guidance}";
    }

    private void LogToApplicationLog(AppLogLevel level, string message)
    {
        if (appLogger is null)
        {
            return;
        }

        var logLevel = level switch
        {
            AppLogLevel.Error => LogLevel.Error,
            AppLogLevel.Warning => LogLevel.Warning,
            AppLogLevel.Information => LogLevel.Information,
            _ => LogLevel.Debug
        };
        appLogger.Log(logLevel, "{Message}", message);
    }

    private static string SingleLine(string text, int maxLength = 400)
    {
        var line = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(part => part.Any(char.IsLetter)));
        return line.Length <= maxLength ? line : line[..maxLength] + "...";
    }

    private void RecordOperationResults(IReadOnlyList<OperationExecutionResult> results, bool removeCompletedUpdates = true)
    {
        UpdateState(() =>
        {
            lastOperationResults.AddRange(results);
            if (!removeCompletedUpdates) return;
            var succeededPackages = results.Where(result => result.Succeeded)
                .Select(result => result.Selection.Package).ToHashSet();
            updates.RemoveAll(update => succeededPackages.Contains(update.Package));
            updateSelection.ReplaceAvailable(updates.Select(update => update.Package));
        });
        foreach (var result in results)
        {
            var severity = result.Error?.Kind is WingetErrorKind.NoUpdates or WingetErrorKind.AlreadyInstalled
                or WingetErrorKind.RebootRequired
                ? ActivitySeverity.Warning
                : result.Succeeded ? ActivitySeverity.Success : ActivitySeverity.Error;
            AddActivity(ActivityCategory.Packages, severity, result.Selection.Package.Id, CreateOperationActivityMessage(result));
            var packageResultLine =
                $"[Package Result] ID: {result.Selection.Package.Id}, Action: {result.Selection.Action}, Succeeded: {result.Succeeded}, " +
                $"ExitCode: 0x{unchecked((uint)result.CommandResult.ExitCode):X8}, Kind: {result.Error?.Kind.ToString() ?? "None"}, " +
                $"Attempts: {result.AttemptCount}, StdErr: {SingleLine(result.CommandResult.StandardError)}, StdOut: {SingleLine(result.CommandResult.StandardOutput)}";
            Logger?.Invoke(result.Succeeded ? AppLogLevel.Verbose : AppLogLevel.Error, packageResultLine, nameof(ExecutePlanAsync));
            LogToApplicationLog(result.Succeeded ? AppLogLevel.Information : AppLogLevel.Error, packageResultLine);
        }
    }

    private string CreateOperationActivityMessage(OperationExecutionResult result)
    {
        var exitCode = result.CommandResult.ExitCode;
        var exitCodeSuffix = exitCode != 0
            ? $" (Exit code: {exitCode} / 0x{exitCode:X8})"
            : string.Empty;
        var attemptSuffix = result.AttemptCount > 1
            ? $" (Attempts: {result.AttemptCount})"
            : string.Empty;

        if (result.Error is not null)
        {
            var baseMsg = string.IsNullOrWhiteSpace(result.CommandResult.StandardError)
                ? result.Error.Message
                : $"{result.Error.Message} {result.CommandResult.StandardError.Trim()}";
            var guidance = WingetErrorGuidance.For(result.Error.Kind, result.Selection.Action, LocalizeUserText);
            return baseMsg + exitCodeSuffix + attemptSuffix + (guidance is null ? string.Empty : " " + FormatUserText("WingetGuidance_NextStep", "What to do: {0}", guidance));
        }

        var output = result.CommandResult.StandardOutput.Trim();
        if (!string.IsNullOrWhiteSpace(output))
        {
            return output + exitCodeSuffix + attemptSuffix;
        }

        var errorOutput = result.CommandResult.StandardError.Trim();
        var finalMsg = string.IsNullOrWhiteSpace(errorOutput) ? "Completed." : errorOutput;
        return finalMsg + exitCodeSuffix + attemptSuffix;
    }

    private void AddActivity(ActivityCategory category, ActivitySeverity severity, string title, string message)
    {
        UpdateState(() =>
        {
            activity.Add(new ActivityEntry(clock.GetUtcNow(), severity, title, message, category));
        });
        var logLevel = severity switch
        {
            ActivitySeverity.Error => AppLogLevel.Error,
            ActivitySeverity.Warning => AppLogLevel.Warning,
            _ => AppLogLevel.Information
        };
        Logger?.Invoke(logLevel, $"[Activity] {title}: {message}", nameof(AddActivity));
        if (logLevel != AppLogLevel.Information)
        {
            // Success/info activity is already visible in the UI; warnings and errors are what a log reader needs.
            LogToApplicationLog(logLevel, $"[Activity] {title}: {SingleLine(message, 500)}");
        }
    }
}
