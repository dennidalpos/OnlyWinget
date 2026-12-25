using OnlyWinget.Application.Activity;
using OnlyWinget.Application.Winget;
using OnlyWinget.Domain.Operations;
using OnlyWinget.Domain.Packages;
using OnlyWinget.Domain.Presets;

namespace OnlyWinget.Application.App;

public sealed partial class OnlyWingetApplication
{
    public async Task<ApplicationActionResult> SearchAsync(string query, CancellationToken callerCancellationToken)
    {
        return await RunAsync(
                ApplicationBusyState.Searching,
                AppPage.Search,
                callerCancellationToken,
                async cancellationToken =>
                {
                    RequireWinget();
                    var enabledSources = GetEnabledSourceNames();
                    if (enabledSources.Count == 0)
                    {
                        throw new InvalidOperationException(UserText("Error_EnableSourceForSearch", "Enable at least one winget source before searching."));
                    }

                    var outcomes = await Task.WhenAll(enabledSources.Select(async source =>
                    {
                        var outcome = await packageSearch.SearchAsync(new PackageSearchRequest(query, source), cancellationToken)
                            .ConfigureAwait(false);
                        return (Source: source, Outcome: outcome);
                    })).ConfigureAwait(false);
                    var sourceErrors = outcomes.Where(item => !item.Outcome.Succeeded)
                        .Select(item => $"{item.Source}: {item.Outcome.Error?.Message ?? "winget search failed."}")
                        .ToArray();
                    var distinctResults = outcomes.Where(item => item.Outcome.Succeeded)
                        .SelectMany(item => item.Outcome.Rows)
                        .DistinctBy(result => result.Package)
                        .OrderBy(result => result.Name, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(result => result.Package.Id, StringComparer.OrdinalIgnoreCase)
                        .ToArray();

                    if (distinctResults.Length == 0 && sourceErrors.Length > 0)
                    {
                        throw new InvalidOperationException(string.Join(Environment.NewLine, sourceErrors));
                    }

                    var metadataFailureCount = await RefreshPackageMetadataAsync(
                            distinctResults.Select(result => result.Package),
                            cancellationToken)
                        .ConfigureAwait(false);
                    UpdateState(() =>
                    {
                        searchResults.Clear();
                        searchResults.AddRange(distinctResults);
                        searchSelection.ReplaceAvailable(distinctResults.Select(result => result.Package));
                    });
                    AddActivity(ActivityCategory.Packages, ActivitySeverity.Information, UserText("Activity_SearchCompleted", "Search completed"), FormatUserText("Activity_ResultCount", "{0} result(s).", distinctResults.Length));
                    if (sourceErrors.Length > 0)
                    {
                        AddActivity(
                            ActivityCategory.Packages, ActivitySeverity.Warning,
                            UserText("Activity_SourcesNotSearched", "Some sources could not be searched"),
                            string.Join(Environment.NewLine, sourceErrors));
                    }

                    if (metadataFailureCount > 0)
                    {
                        AddActivity(
                            ActivityCategory.Packages, ActivitySeverity.Warning,
                            UserText("Activity_PublishersUnresolved", "Some package publishers could not be resolved"),
                            FormatUserText("Activity_PackageCount", "{0} package(s).", metadataFailureCount));
                    }
                },
                UserText("Error_SearchFailed", "Unable to search packages."))
            .ConfigureAwait(false);
    }

    public ApplicationActionResult ToggleSearchResult(PackageIdentity package) => ToggleSelection(AppPage.Search, searchSelection, package);

    public ApplicationActionResult ToggleAllSearchResults() => Run(AppPage.Search, searchSelection.ToggleAll);

    public ApplicationActionResult SetSearchResultsSelection(IEnumerable<PackageIdentity> packages, bool isSelected) =>
        Run(AppPage.Search, () => { foreach (var p in packages) searchSelection.SetSelected(p, isSelected); });

    public async Task<ApplicationActionResult> AddSelectedSearchResultsToActivePresetAsync(CancellationToken callerCancellationToken)
    {
        return await RunAsync(
                ApplicationBusyState.Searching,
                AppPage.Search,
                callerCancellationToken,
                async cancellationToken =>
                {
                    RequireWinget();
                    var active = EnsureActivePreset();
                    var packages = active.Packages.ToList();
                    var added = 0;
                    foreach (var selected in ReadState(() => searchSelection.Selected.ToArray()))
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        var resolution = await ValidatePackageAsync(selected, cancellationToken).ConfigureAwait(false);
                        var package = resolution.Package;
                        if (packages.Contains(package))
                        {
                            continue;
                        }

                        packages.Add(package);
                        added++;
                    }

                    ReplacePreset(active.Name, new Preset(active.Name, packages), active.Name);
                    AddActivity(ActivityCategory.Packages, ActivitySeverity.Success, UserText("Activity_SearchPackagesAdded", "Search packages added"), FormatUserText("Activity_PackageCount", "{0} package(s).", added));
                },
                UserText("Error_AddSelectedFailed", "Unable to add selected packages."))
            .ConfigureAwait(false);
    }

    public async Task<ApplicationActionResult> InstallSelectedSearchResultsDirectAsync(
        CancellationToken callerCancellationToken,
        IProgress<OperationProgress>? progress = null)
    {
        RequireWinget();
        var selected = ReadState(() => searchSelection.Selected.ToArray());
        if (selected.Length == 0)
        {
            return ApplicationActionResult.Failure(UserText("Error_SelectPackagesToInstall", "Select at least one package to install."));
        }

        var selections = selected.Select(p => new PackageSelection(p, PackageAction.Install)).ToArray();
        var plan = new OperationPlan(UserText("Plan_SearchInstall", "Direct Search Install"), selections);
        return await ExecutePlanAsync(plan, AppPage.Search, callerCancellationToken, progress).ConfigureAwait(false);
    }

    public async Task<ApplicationActionResult> RefreshWorkspacePackageMetadataAsync(CancellationToken callerCancellationToken)
    {
        return await RunAsync(
                ApplicationBusyState.ValidatingPackages,
                AppPage.Home,
                callerCancellationToken,
                async cancellationToken =>
                {
                    RequireWinget();
                    var packages = ReadState(() => workspace.Presets
                        .SelectMany(preset => preset.Packages)
                        .Distinct()
                        .ToArray());
                    await RefreshPackageMetadataAsync(packages, cancellationToken).ConfigureAwait(false);

                    int count;
                    lock (stateLock)
                    {
                        count = packageMetadata.Count;
                    }
                    AddActivity(ActivityCategory.Packages, ActivitySeverity.Information, UserText("Activity_MetadataRefreshed", "Package metadata refreshed"), FormatUserText("Activity_PackageCount", "{0} package(s).", count));
                },
                UserText("Error_MetadataRefreshFailed", "Unable to refresh package metadata."))
            .ConfigureAwait(false);
    }

    private Dictionary<PackageIdentity, PackageResolution> SnapshotPackageMetadata()
    {
        lock (stateLock)
        {
            return packageMetadata.ToDictionary(pair => pair.Key, pair => pair.Value.Resolution);
        }
    }

    private async Task<PackageResolution> ValidatePackageAsync(
        PackageIdentity package,
        CancellationToken cancellationToken)
    {
        var enabledSources = GetEnabledSourceNames();
        if (enabledSources.Count == 0)
        {
            throw new InvalidOperationException(UserText("Error_EnableSourceForAdd", "Enable at least one winget source before adding packages."));
        }

        if (package.Source is { } requestedSource)
        {
            if (!enabledSources.Contains(requestedSource, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(FormatUserText("Error_SourceDisabled", "Source '{0}' is disabled or unavailable.", requestedSource));
            }

            var resolution = await packageResolver.ResolveAsync(package, cancellationToken).ConfigureAwait(false);
            if (!resolution.IsResolved)
            {
                throw new InvalidOperationException(resolution.Error?.Message ?? FormatUserText("Error_PackageNotInSource", "Package '{0}' was not found in source '{1}'.", package.Id, requestedSource));
            }

            UpdateState(() =>
            {
                packageMetadata[resolution.Package] = new CachedPackageResolution(resolution, clock.GetUtcNow());
            });
            return resolution;
        }

        var matches = new List<PackageResolution>();
        using var semaphore = new SemaphoreSlim(4);
        var resolveTasks = enabledSources.Select(async source =>
        {
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var resolution = await packageResolver.ResolveAsync(
                        new PackageIdentity(package.Id, source),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (resolution.IsResolved)
                {
                    lock (matches)
                    {
                        matches.Add(resolution);
                    }
                }
            }
            finally
            {
                semaphore.Release();
            }
        }).ToArray();
        await Task.WhenAll(resolveTasks).ConfigureAwait(false);

        if (matches.Count == 0)
        {
            throw new InvalidOperationException(FormatUserText("Error_PackageNotInSources", "Package '{0}' was not found in any enabled source.", package.Id));
        }

        if (matches.Count > 1)
        {
            throw new InvalidOperationException(FormatUserText("Error_PackageInMultipleSources", "Package '{0}' exists in multiple enabled sources. Specify a source.", package.Id));
        }

        var match = matches[0];
        UpdateState(() =>
        {
            packageMetadata[match.Package] = new CachedPackageResolution(match, clock.GetUtcNow());
        });
        return match;
    }

    private async Task<int> RefreshPackageMetadataAsync(
        IEnumerable<PackageIdentity> packages,
        CancellationToken cancellationToken)
    {
        var unresolvedCount = 0;
        var distinctPackages = packages
            .Distinct()
            .Where(package =>
            {
                lock (stateLock)
                {
                    return !packageMetadata.TryGetValue(package, out var cached) ||
                        clock.GetUtcNow() - cached.ResolvedAt >= PackageMetadataCacheDuration;
                }
            })
            .ToArray();

        using var semaphore = new SemaphoreSlim(4);
        var tasks = distinctPackages.Select(async package =>
        {
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var resolution = await packageResolver.ResolveAsync(package, cancellationToken).ConfigureAwait(false);
                if (resolution.IsResolved)
                {
                    var cached = new CachedPackageResolution(resolution, clock.GetUtcNow());
                    UpdateState(() =>
                    {
                        packageMetadata[package] = cached;
                        packageMetadata[resolution.Package] = cached;
                    });
                }
                else
                {
                    Interlocked.Increment(ref unresolvedCount);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                ExceptionLogger?.Invoke(exception.Message, exception);
                Interlocked.Increment(ref unresolvedCount);
            }
            finally
            {
                semaphore.Release();
            }
        }).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return unresolvedCount;
    }
}
