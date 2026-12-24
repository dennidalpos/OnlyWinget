using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using OnlyWinget.Application.System;
using OnlyWinget.Application.WindowsUpdate;
using OnlyWinget.Application.Winget;

namespace OnlyWinget.Infrastructure.WindowsUpdate;

/// <summary>
/// Builds the WUApi search criteria string. Pure string logic shared by the native COM path
/// (<see cref="ComWindowsUpdateService"/>) and mirrors PowerShellWindowsUpdateService.ApplyOptions,
/// so it is kept outside the [SupportedOSPlatform("windows")] type to stay unit-testable on any OS.
/// </summary>
public static class WindowsUpdateSearchCriteria
{
    public static string Build(WindowsUpdateOptions options)
    {
        if (!options.IncludeSoftware && !options.IncludeDrivers)
        {
            throw new ArgumentException("Select software updates, drivers, or both.", nameof(options));
        }

        var typeCriteria = (options.IncludeSoftware, options.IncludeDrivers) switch
        {
            (true, false) => " and Type='Software'",
            (false, true) => " and Type='Driver'",
            _ => string.Empty
        };

        var browseCriteria = options.IncludeOptionalUpdates
            ? string.Empty
            : " and BrowseOnly=0";

        // Hidden updates are what Settings lists under "Hidden updates"; every other scan skips them.
        var hiddenCriteria = options.ShowHidden ? "IsHidden=1" : "IsHidden=0";
        return $"IsInstalled=0 and {hiddenCriteria}{typeCriteria}{browseCriteria}";
    }
}

/// <summary>
/// Chooses which Windows Update services a scan, install or hide/show queries. The primary search (null) keeps the
/// existing behaviour: the default service, or Microsoft Update when that option is on. Windows Settings also offers
/// updates from other registered services, such as the Windows Insider flighting service that delivers cumulative
/// updates and drivers on Insider builds, so every other registered service is searched too. The Store service is
/// excluded (apps, not Windows updates), and so are Windows Update and Microsoft Update, which the primary search covers.
/// </summary>
public static class WindowsUpdateServiceTargets
{
    public const string MicrosoftUpdateServiceId = "7971f918-a847-4430-9279-4a52d1efe18d";
    public const string WindowsUpdateServiceId = "9482f4b4-e343-43b6-b170-9a65bc822c77";
    public const string StoreServiceId = "855e8a7c-ecb4-4ca3-b045-1dfa50104289";

    public static IReadOnlyList<string> ExcludedServiceIds { get; } =
        [MicrosoftUpdateServiceId, WindowsUpdateServiceId, StoreServiceId];

    /// <summary>The service IDs to search after the primary search, in registration order, without duplicates.</summary>
    public static IReadOnlyList<string> AdditionalServices(IEnumerable<string?> registeredServiceIds)
    {
        ArgumentNullException.ThrowIfNull(registeredServiceIds);
        return registeredServiceIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!.Trim())
            .Where(id => !ExcludedServiceIds.Contains(id, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>The primary search (null) followed by every additional service.</summary>
    public static IReadOnlyList<string?> All(IEnumerable<string?> registeredServiceIds) =>
        [null, .. AdditionalServices(registeredServiceIds)];
}

[SupportedOSPlatform("windows")]
public sealed class ComWindowsUpdateService(
    PowerShellWindowsUpdateService fallbackService,
    ILogger<ComWindowsUpdateService>? logger = null,
    IProgress<IReadOnlyList<WindowsUpdateInstallResult>>? processedRows = null) : IWindowsUpdateService
{
    private const string ProgId = "Microsoft.Update.Session";
    private const int ScanAttempts = 3;

    public async Task<WindowsUpdateOperationOutcome<WindowsUpdateItem>> ScanAsync(
        WindowsUpdateOptions options,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows())
        {
            var sessionType = Type.GetTypeFromProgID(ProgId);
            for (var attempt = 1; sessionType is not null; attempt++)
            {
                try
                {
                    var outcome = await Task.Run(() => ScanNativeComAsync(options, cancellationToken), cancellationToken).ConfigureAwait(false);
                    if (outcome is not null && outcome.Succeeded)
                    {
                        logger?.LogInformation("Windows Update COM scan completed successfully via Microsoft.Update.Session with {Count} updates.", outcome.Rows.Count);
                        return outcome;
                    }

                    break;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (WindowsUpdateComCompletionException ex)
                {
                    return WindowsUpdateOperationOutcome<WindowsUpdateItem>.Failure(new WindowsUpdateError(ex.Message), string.Empty);
                }
                catch (COMException ex) when (WindowsUpdateErrorCodes.IsTransient(ex.HResult) && attempt < ScanAttempts)
                {
                    // The service was restarting or busy (for example right after an installer ran). The PowerShell
                    // fallback drives the same API and would hit the same condition, so wait and retry first.
                    var delay = TimeSpan.FromSeconds(2 * attempt * attempt);
                    logger?.LogWarning(
                        "Windows Update COM scan hit a transient error {Description}; retrying in {Delay}s (attempt {Attempt}/{Max}).",
                        WindowsUpdateErrorCodes.Describe(ex.HResult), delay.TotalSeconds, attempt, ScanAttempts);
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    var description = ex is COMException comException ? WindowsUpdateErrorCodes.Describe(comException.HResult) : null;
                    logger?.LogWarning(ex, "Windows Update COM Interop failed ({Description}). Falling back to PowerShell execution.", description ?? ex.Message);
                    break;
                }
            }
        }

        var fallback = await fallbackService.ScanAsync(options, cancellationToken).ConfigureAwait(false);
        logger?.LogInformation(
            "Windows Update PowerShell fallback scan finished: succeeded {Succeeded}, {Count} updates{Error}.",
            fallback.Succeeded, fallback.Rows.Count, fallback.Error is null ? string.Empty : $", error: {fallback.Error.Message}");
        return fallback;
    }

    public async Task<WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>> InstallAsync(
        IReadOnlyList<WindowsUpdateIdentity> updates,
        WindowsUpdateOptions options,
        CancellationToken cancellationToken,
        IProgress<OperationProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(updates);
        cancellationToken.ThrowIfCancellationRequested();
        var warnings = new List<WindowsUpdateServiceWarning>();

        if (OperatingSystem.IsWindows() && updates.Count > 0)
        {
            try
            {
                var sessionType = Type.GetTypeFromProgID(ProgId);
                if (sessionType is not null)
                {
                    var outcome = await Task.Run(() => InstallNativeComAsync(updates, options, warnings, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
                    if (outcome is not null)
                    {
                        logger?.LogInformation("Windows Update COM installation returned {Count} results; successful outcome: {Succeeded}.", outcome.Rows.Count, outcome.Succeeded);
                        return outcome with { Warnings = warnings };
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (COMException ex) when (ex.HResult == unchecked((int)0x80040154))
            {
                logger?.LogWarning(ex, "Windows Update COM is not registered. Falling back to PowerShell execution.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger?.LogError(ex, "Windows Update COM install failed; automatic retry is disabled to avoid repeating installation.");
                return WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>.Failure(new WindowsUpdateError(DescribeFailure(ex)), string.Empty) with { Warnings = warnings };
            }
        }

        return await fallbackService.InstallAsync(updates, options, cancellationToken, progress).ConfigureAwait(false);
    }

    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Windows Update COM dynamic invocation is protected by try-catch fallback.")]
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "Windows Update ProgID type instantiation.")]
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Windows Update COM dynamic invocation is protected by try-catch fallback.")]
    private async Task<WindowsUpdateOperationOutcome<WindowsUpdateItem>?> ScanNativeComAsync(WindowsUpdateOptions options, CancellationToken cancellationToken)
    {
        if (Type.GetTypeFromProgID(ProgId) is null) return null;

        var warnings = new List<WindowsUpdateServiceWarning>();
        var items = await CollectScanAsync(ResolveSearchTargets(),
            (serviceId, token) => SearchServiceAsync(serviceId, options, token), warnings, cancellationToken).ConfigureAwait(false);
        return WindowsUpdateOperationOutcome<WindowsUpdateItem>.Success(items, "COM Native Search Completed") with { Warnings = warnings };
    }

    /// <summary>Merges the services by update ID and revision. The first service that offers an update is remembered.</summary>
    internal static async Task<IReadOnlyList<WindowsUpdateItem>> CollectScanAsync(
        IReadOnlyList<WindowsUpdateSearchTarget> searchTargets,
        Func<string?, CancellationToken, Task<List<WindowsUpdateItem>>> search,
        List<WindowsUpdateServiceWarning> warnings,
        CancellationToken cancellationToken)
    {
        var items = new List<WindowsUpdateItem>();
        var seen = new HashSet<WindowsUpdateIdentity>();
        await WindowsUpdateServiceSearch.RunAsync(
            searchTargets,
            (target, token) => search(target.ServiceId, token),
            (target, found) =>
            {
                var service = new WindowsUpdateOfferingService(target.ServiceId);
                items.AddRange(found.Where(item => seen.Add(item.Identity)).Select(item => item with { Service = service }));
                return true;
            },
            warnings, cancellationToken).ConfigureAwait(false);
        return items;
    }

    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Windows Update COM dynamic invocation is protected by try-catch fallback.")]
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Windows Update COM dynamic invocation is protected by try-catch fallback.")]
    private static async Task<List<WindowsUpdateItem>> SearchServiceAsync(
        string? serviceId, WindowsUpdateOptions options, CancellationToken cancellationToken)
    {
        object? sessionObj = null;
        object? searcherObj = null;
        object? searchResultObj = null;
        object? updateCollectionObject = null;
        try
        {
            dynamic session = CreateSession();
            sessionObj = (object)session;
            dynamic searcher = session.CreateUpdateSearcher();
            searcherObj = (object)searcher;
            ConfigureSearcher(searcher, serviceId, options);

            dynamic searchResult = await RunComJobAsync(
                callback => searcher.BeginSearch(WindowsUpdateSearchCriteria.Build(options), callback, null),
                job => searcher.EndSearch(job), cancellationToken).ConfigureAwait(false);
            searchResultObj = (object)searchResult;
            if (Convert.ToInt32(searchResult.ResultCode) != 2)
            {
                throw new InvalidOperationException("Windows Update search did not complete successfully.");
            }

            dynamic updateCollection = searchResult.Updates;
            updateCollectionObject = (object)updateCollection;

            var items = new List<WindowsUpdateItem>();
            int count = updateCollection.Count;
            for (int i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                dynamic update = updateCollection.Item(i);
                try { items.Add(MapNativeUpdate((object)update)); }
                finally { TryReleaseCom((object)update); }
            }

            return items;
        }
        finally
        {
            TryReleaseCom(updateCollectionObject);
            TryReleaseCom(searchResultObj);
            TryReleaseCom(searcherObj);
            TryReleaseCom(sessionObj);
        }
    }

    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "WUA automation metadata is supplied by the operating system.")]
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050", Justification = "WUA automation requires the runtime binder.")]
    internal static WindowsUpdateItem MapNativeUpdate(object nativeUpdate)
    {
        dynamic update = nativeUpdate;
        object? identityObject = null;
        object? categoriesObject = null;
        object? articlesObject = null;
        try
        {
            dynamic identity = update.Identity;
            identityObject = (object)identity;
            dynamic categoryCollection = update.Categories;
            categoriesObject = (object)categoryCollection;
            var categories = new List<string>();
            var categoryIds = new List<string>();
            for (var index = 0; index < (int)categoryCollection.Count; index++)
            {
                object category = categoryCollection.Item(index);
                try
                {
                    string? name = ((dynamic)category).Name;
                    if (!string.IsNullOrWhiteSpace(name)) categories.Add(name);
                    try
                    {
                        string? categoryId = ((dynamic)category).CategoryID;
                        if (!string.IsNullOrWhiteSpace(categoryId)) categoryIds.Add(categoryId);
                    }
                    catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
                    {
                        // The category has no ID: classification falls back to the title.
                    }
                }
                finally { TryReleaseCom(category); }
            }

            dynamic articleCollection = update.KBArticleIDs;
            articlesObject = (object)articleCollection;
            var articles = new List<string>();
            for (var index = 0; index < (int)articleCollection.Count; index++)
            {
                string? article = articleCollection.Item(index);
                if (!string.IsNullOrWhiteSpace(article)) articles.Add(article.Trim());
            }

            string? severity = update.MsrcSeverity;
            var title = (string)update.Title;
            // Real WUA updates always expose these; only the hide/uninstall extras are optional.
            var isHidden = false;
            var isUninstallable = false;
            try { isHidden = Convert.ToBoolean(update.IsHidden); }
            catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
            try { isUninstallable = Convert.ToBoolean(update.IsUninstallable); }
            catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
            return new WindowsUpdateItem(
                new WindowsUpdateIdentity((string)identity.UpdateID, (int)identity.RevisionNumber),
                title,
                (string?)update.Description,
                string.IsNullOrWhiteSpace(severity) ? null : severity,
                categories,
                articles,
                Convert.ToUInt64(update.MaxDownloadSize),
                Convert.ToBoolean(update.IsDownloaded),
                Convert.ToBoolean(update.RebootRequired),
                WindowsUpdateClassifier.FromCategoryIds(categoryIds, title),
                isHidden,
                isUninstallable);
        }
        finally
        {
            TryReleaseCom(articlesObject);
            TryReleaseCom(categoriesObject);
            TryReleaseCom(identityObject);
        }
    }

    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Windows Update COM dynamic invocation is protected by try-catch fallback.")]
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "Windows Update ProgID type instantiation.")]
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Windows Update COM dynamic invocation is protected by try-catch fallback.")]
    private async Task<WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>?> InstallNativeComAsync(
        IReadOnlyList<WindowsUpdateIdentity> targetUpdates,
        WindowsUpdateOptions options,
        List<WindowsUpdateServiceWarning> warnings,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (Type.GetTypeFromProgID(ProgId) is null) return null;

        var groups = new List<InstallGroup>();

        try
        {
            var searchError = await FindInstallGroupsAsync(
                ResolveSearchTargets(), options.SearchFirst, targetUpdates,
                (serviceId, targetMap, matchedKeys, token) => FindInstallGroupAsync(serviceId, options, targetMap, matchedKeys, token),
                groups, warnings, cancellationToken).ConfigureAwait(false);
            if (searchError is not null)
            {
                return WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>.Failure(searchError, string.Empty);
            }

            cancellationToken.ThrowIfCancellationRequested();
            foreach (var group in groups)
            {
                dynamic collection = group.Collection;
                for (int i = 0; i < group.Items.Count; i++)
                {
                    dynamic update = collection.Item(i);
                    if (!Convert.ToBoolean(update.EulaAccepted))
                    {
                        update.AcceptEula();
                    }
                }
            }

            var outcome = await ProcessInstallGroupsAsync(
                groups,
                (group, token) => DownloadAndInstallAsync(group, options, targetUpdates.Count, progress, token),
                options.DownloadOnly ? "COM Native Download Completed" : "COM Native Install Completed",
                logger, cancellationToken, processedRows).ConfigureAwait(false);
            if (outcome.Succeeded)
            {
                progress?.Report(new OperationProgress("WindowsUpdate", WingetProgressPhase.Completed, 100, targetUpdates.Count, targetUpdates.Count));
            }

            return outcome;
        }
        finally
        {
            foreach (var group in groups)
            {
                ReleaseGroup(group);
            }
        }
    }

    /// <summary>
    /// Processes one group at a time and stops at the first failure or cancellation. Earlier groups may already be
    /// installed, so their rows are returned with the failure or cancellation, also when the later group throws. A first
    /// group that throws has no rows to keep: the exception reaches the caller, which decides whether the PowerShell
    /// fallback is safe. Rows are also reported after each group, for a caller that may lose the final outcome.
    /// </summary>
    internal static async Task<WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>> ProcessInstallGroupsAsync(
        IReadOnlyList<InstallGroup> groups,
        Func<InstallGroup, CancellationToken, Task<WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>>> process,
        string completedOutput,
        ILogger? logger,
        CancellationToken cancellationToken,
        IProgress<IReadOnlyList<WindowsUpdateInstallResult>>? processedRows = null)
    {
        var results = new List<WindowsUpdateInstallResult>();
        foreach (var group in groups)
        {
            WindowsUpdateOperationOutcome<WindowsUpdateInstallResult> outcome;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                outcome = await process(group, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (results.Count > 0 && cancellationToken.IsCancellationRequested)
            {
                logger?.LogInformation("Windows Update COM install was cancelled after {Count} updates from earlier services were processed.", results.Count);
                return WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>.Cancelled(results);
            }
            catch (Exception ex) when (results.Count > 0 && ex is not OutOfMemoryException)
            {
                logger?.LogError(ex, "Windows Update COM install failed after {Count} updates from earlier services were processed.", results.Count);
                outcome = WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>.Failure(new WindowsUpdateError(DescribeFailure(ex)), string.Empty);
            }

            if (outcome.Error is not null)
            {
                return results.Count == 0
                    ? outcome
                    : new WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>(false, results, string.Empty,
                        new WindowsUpdateError($"{outcome.Error.Message} Updates from an earlier service were already processed; check Windows Update before retrying."));
            }

            results.AddRange(outcome.Rows);
            processedRows?.Report(outcome.Rows);
        }

        return WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>.Success(results, completedOutput);
    }

    private static string DescribeFailure(Exception exception) =>
        exception is COMException com ? WindowsUpdateErrorCodes.Describe(com.HResult) ?? exception.Message : exception.Message;

    internal sealed record InstallGroup(object Session, object Collection, List<(string Title, WindowsUpdateIdentity Identity)> Items);

    private static void ReleaseGroup(InstallGroup group)
    {
        TryReleaseCom(group.Collection);
        TryReleaseCom(group.Session);
    }

    private static string UpdateKey(WindowsUpdateIdentity update) => $"{update.UpdateId}|{update.RevisionNumber}";

    /// <summary>
    /// Fills <paramref name="groups"/> with the selected updates, one group per service that offers them, and stops
    /// searching when all are found. The services in <paramref name="searchFirst"/> come first, so an unrelated service
    /// that does not respond is not reached while they still offer the updates. Returns the reason when the installation must not start.
    /// </summary>
    internal static async Task<WindowsUpdateError?> FindInstallGroupsAsync(
        IReadOnlyList<WindowsUpdateSearchTarget> searchTargets,
        IReadOnlyList<WindowsUpdateOfferingService> searchFirst,
        IReadOnlyList<WindowsUpdateIdentity> targetUpdates,
        Func<string?, IReadOnlyDictionary<string, WindowsUpdateIdentity>, HashSet<string>, CancellationToken, Task<InstallGroup>> find,
        List<InstallGroup> groups,
        List<WindowsUpdateServiceWarning> warnings,
        CancellationToken cancellationToken,
        TimeProvider? timeProvider = null)
    {
        var targetMap = targetUpdates.ToDictionary(UpdateKey, StringComparer.OrdinalIgnoreCase);
        var matchedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Each update is installed through the service that offered it, one service at a time. A search gets its own
        // copy of the matched keys, so one that fails or is left behind cannot mark an update as found.
        var searchesEnded = await WindowsUpdateServiceSearch.RunAsync(
            WindowsUpdateServiceSearch.Order(searchTargets, searchFirst),
            (target, token) => find(target.ServiceId, targetMap, new HashSet<string>(matchedKeys, StringComparer.OrdinalIgnoreCase), token),
            (_, group) =>
            {
                if (group.Items.Count == 0)
                {
                    ReleaseGroup(group);
                    return true;
                }

                groups.Add(group);
                matchedKeys.UnionWith(group.Items.Select(item => UpdateKey(item.Identity)));
                return matchedKeys.Count < targetMap.Count;
            },
            warnings, cancellationToken, timeProvider).ConfigureAwait(false);

        if (matchedKeys.Count != targetMap.Count)
        {
            return new WindowsUpdateError("Some selected Windows updates or revisions were not found. Scan again before installing.");
        }

        // Do not change the system while Windows Update may still be working on a search it did not abort.
        return searchesEnded
            ? null
            : new WindowsUpdateError("Windows Update did not confirm that the search on an additional service has stopped. Installation was not started. Restart Windows or try again later.");
    }

    /// <summary>Searches one service and collects the selected updates it offers. The group keeps its own session.</summary>
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Windows Update COM dynamic invocation is protected by try-catch fallback.")]
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "Windows Update ProgID type instantiation.")]
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Windows Update COM dynamic invocation is protected by try-catch fallback.")]
    private static async Task<InstallGroup> FindInstallGroupAsync(
        string? serviceId,
        WindowsUpdateOptions options,
        IReadOnlyDictionary<string, WindowsUpdateIdentity> targetMap,
        HashSet<string> matchedKeys,
        CancellationToken cancellationToken)
    {
        object? sessionObj = null;
        object? searcherObj = null;
        object? searchResultObj = null;
        object? collectionObj = null;
        var keep = false;
        try
        {
            dynamic session = CreateSession();
            sessionObj = (object)session;
            dynamic searcher = session.CreateUpdateSearcher();
            searcherObj = (object)searcher;
            ConfigureSearcher(searcher, serviceId, options);

            dynamic searchResult = await RunComJobAsync(
                callback => searcher.BeginSearch(WindowsUpdateSearchCriteria.Build(options), callback, null),
                job => searcher.EndSearch(job), cancellationToken).ConfigureAwait(false);
            searchResultObj = (object)searchResult;
            if (Convert.ToInt32(searchResult.ResultCode) != 2)
            {
                throw new InvalidOperationException(serviceId is null
                    ? "Windows Update search did not complete successfully. Installation was not started."
                    : "Windows Update search did not complete successfully.");
            }

            var updateCollectionType = Type.GetTypeFromProgID("Microsoft.Update.UpdateColl");
            dynamic collection = Activator.CreateInstance(updateCollectionType ?? Type.GetTypeFromCLSID(new Guid("1361661A-2A21-4226-928E-2E31A2F69527"))!)!;
            collectionObj = (object)collection;

            var items = new List<(string Title, WindowsUpdateIdentity Identity)>();
            dynamic availableUpdates = searchResult.Updates;
            int availableCount = availableUpdates.Count;
            for (int i = 0; i < availableCount; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                dynamic update = availableUpdates.Item(i);
                dynamic identity = update.Identity;
                string updateId = identity.UpdateID?.ToString() ?? string.Empty;
                int revisionNumber = Convert.ToInt32(identity.RevisionNumber);
                var key = $"{updateId}|{revisionNumber}";

                if (targetMap.TryGetValue(key, out var targetIdent) && matchedKeys.Add(key))
                {
                    collection.Add(update);
                    items.Add((update.Title?.ToString() ?? updateId, targetIdent));
                }
            }

            keep = true;
            return new InstallGroup(sessionObj, collectionObj, items);
        }
        finally
        {
            if (!keep) TryReleaseCom(collectionObj);
            TryReleaseCom(searchResultObj);
            TryReleaseCom(searcherObj);
            if (!keep) TryReleaseCom(sessionObj);
        }
    }

    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Windows Update COM dynamic invocation is protected by try-catch fallback.")]
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Windows Update COM dynamic invocation is protected by try-catch fallback.")]
    private static async Task<WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>> DownloadAndInstallAsync(
        InstallGroup group,
        WindowsUpdateOptions options,
        int totalCount,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        dynamic session = group.Session;
        dynamic installCollection = group.Collection;
        var matchedItems = group.Items;

        progress?.Report(new OperationProgress("WindowsUpdate", WingetProgressPhase.Downloading, 0, 0, totalCount));

        dynamic downloader = session.CreateUpdateDownloader();
        downloader.Updates = installCollection;
        object? downloadResultObj = null;
        try
        {
            dynamic downloadResult = await RunComJobAsync(
                callback => downloader.BeginDownload(new WindowsUpdateCompletionCallback(), callback, null),
                job => downloader.EndDownload(job), cancellationToken).ConfigureAwait(false);
            downloadResultObj = (object)downloadResult;
            if (Convert.ToInt32(downloadResult.ResultCode) != 2)
            {
                return WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>.Failure(
                    new WindowsUpdateError("Windows Update download did not complete successfully. Installation was not started."), string.Empty);
            }
        }
        finally
        {
            TryReleaseCom(downloadResultObj);
            TryReleaseCom((object)downloader);
        }

        if (options.DownloadOnly)
        {
            // Same as Settings' "Download" without "Install": updates stay staged for a later install.
            var downloaded = matchedItems
                .Select(item => new WindowsUpdateInstallResult(item.Identity, item.Title, true, false, "2", "Downloaded; not installed."))
                .ToList();
            return WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>.Success(downloaded, "COM Native Download Completed");
        }

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new OperationProgress("WindowsUpdate", WingetProgressPhase.Installing, 0, 0, totalCount));

        dynamic installer = session.CreateUpdateInstaller();
        installer.Updates = installCollection;
        object? installResultObj = null;
        try
        {
            dynamic installResult = await RunComJobAsync(
                callback => installer.BeginInstall(new WindowsUpdateCompletionCallback(), callback, null),
                job => installer.EndInstall(job), cancellationToken).ConfigureAwait(false);
            installResultObj = (object)installResult;

            bool overallRebootRequired = Convert.ToBoolean(installResult.RebootRequired);
            var results = new List<WindowsUpdateInstallResult>();

            for (int i = 0; i < matchedItems.Count; i++)
            {
                var (title, identity) = matchedItems[i];
                dynamic updateResult = installResult.GetUpdateResult(i);
                int resultCode = Convert.ToInt32(updateResult.ResultCode);
                int hResult = Convert.ToInt32(updateResult.HResult);
                // OperationResultCode: 2 succeeded, 3 succeeded with errors, 4 failed, 5 aborted.
                bool succeeded = resultCode == 2;
                bool itemReboot = overallRebootRequired || Convert.ToBoolean(updateResult.RebootRequired);

                results.Add(new WindowsUpdateInstallResult(
                    identity,
                    title,
                    succeeded,
                    itemReboot,
                    resultCode.ToString(),
                    succeeded
                        ? "Installed via Direct COM"
                        : DescribeInstallFailure(resultCode, hResult)));
            }

            return WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>.Success(results, "COM Native Install Completed");
        }
        finally
        {
            TryReleaseCom(installResultObj);
            TryReleaseCom((object)installer);
        }
    }

    /// <summary>Message for a per-update install result: the result-code name plus the decoded HRESULT.</summary>
    internal static string DescribeInstallFailure(int resultCode, int hResult)
    {
        var state = resultCode switch
        {
            3 => "Installed with errors",
            4 => "Installation failed",
            5 => "Installation was aborted",
            _ => $"Installation ended with result code {resultCode}"
        };
        var detail = WindowsUpdateErrorCodes.Describe(hResult);
        return detail is null ? state + "." : $"{state}: {detail}";
    }

    /// <summary>Every search creates its own session, so one that is left behind shares nothing with later work.</summary>
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "Windows Update ProgID type instantiation.")]
    internal static object CreateSession()
    {
        var sessionType = Type.GetTypeFromProgID(ProgId)
            ?? throw new InvalidOperationException("Windows Update Agent is not available.");
        return Activator.CreateInstance(sessionType)!;
    }

    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "WUA automation job methods are provided by the operating system.")]
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050", Justification = "WUA automation job methods are provided by the operating system.")]
    internal static Task<object> RunComJobAsync(Func<object, object> begin, Func<dynamic, object> end, CancellationToken cancellationToken) =>
        WindowsUpdateComJob.RunAsync(begin, job => end(job), job => ((dynamic)job).RequestAbort(), job =>
        {
            try
            {
                ((dynamic)job).CleanUp();
            }
            finally
            {
                TryReleaseCom(job);
            }
        }, cancellationToken);

    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Windows Update COM dynamic invocation is protected by try-catch fallback.")]
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "Windows Update ProgID type instantiation.")]
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Windows Update COM dynamic invocation is protected by try-catch fallback.")]
    internal static void ConfigureSearcher(dynamic searcher, string? serviceId, WindowsUpdateOptions options)
    {
        if (serviceId is null)
        {
            TryRegisterMicrosoftUpdateService(searcher, options);
            return;
        }

        searcher.ServerSelection = 3; // ssOthers
        searcher.ServiceID = serviceId;
    }

    /// <summary>The primary search plus every other registered service (see <see cref="WindowsUpdateServiceTargets"/>).</summary>
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Windows Update COM dynamic invocation is protected by try-catch fallback.")]
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "Windows Update ProgID type instantiation.")]
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Windows Update COM dynamic invocation is protected by try-catch fallback.")]
    internal static IReadOnlyList<WindowsUpdateSearchTarget> ResolveSearchTargets()
    {
        object? serviceManagerObj = null;
        try
        {
            var serviceManagerType = Type.GetTypeFromProgID("Microsoft.Update.ServiceManager");
            if (serviceManagerType is null)
            {
                return [new(null)];
            }

            dynamic serviceManager = Activator.CreateInstance(serviceManagerType)!;
            serviceManagerObj = (object)serviceManager;
            dynamic services = serviceManager.Services;
            var registered = new List<string?>();
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int count = services.Count;
            for (int i = 0; i < count; i++)
            {
                dynamic service = services.Item(i);
                try
                {
                    string? id = service.ServiceID?.ToString();
                    registered.Add(id);
                    string? name = ReadServiceName((object)service);
                    if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name)) names[id.Trim()] = name.Trim();
                }
                finally { TryReleaseCom((object)service); }
            }

            return WindowsUpdateServiceTargets.All(registered)
                .Select(id => new WindowsUpdateSearchTarget(id, id is null ? null : names.GetValueOrDefault(id)))
                .ToArray();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Service discovery is optional: search the primary service only.
            return [new(null)];
        }
        finally
        {
            TryReleaseCom(serviceManagerObj);
        }
    }

    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Windows Update COM dynamic invocation is protected by try-catch fallback.")]
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "Windows Update ProgID type instantiation.")]
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Windows Update COM dynamic invocation is protected by try-catch fallback.")]
    internal static void TryRegisterMicrosoftUpdateService(dynamic searcher, WindowsUpdateOptions options)
    {
        if (!options.IncludeMicrosoftUpdates)
        {
            return;
        }

        object? serviceManagerObj = null;
        try
        {
            var serviceManagerType = Type.GetTypeFromProgID("Microsoft.Update.ServiceManager");
            if (serviceManagerType is null)
            {
                return;
            }

            dynamic serviceManager = Activator.CreateInstance(serviceManagerType)!;
            serviceManagerObj = (object)serviceManager;

            dynamic services = serviceManager.Services;
            int count = services.Count;
            for (int i = 0; i < count; i++)
            {
                dynamic service = services.Item(i);
                string serviceId = service.ServiceID?.ToString() ?? string.Empty;
                if (string.Equals(serviceId, WindowsUpdateServiceTargets.MicrosoftUpdateServiceId, StringComparison.OrdinalIgnoreCase))
                {
                    searcher.ServerSelection = 3; // ssOthers
                    searcher.ServiceID = serviceId;
                    break;
                }
            }
        }
        catch
        {
            // Continue with the default Windows Update service. Optional service discovery must not block scanning/installing.
        }
        finally
        {
            TryReleaseCom(serviceManagerObj);
        }
    }

    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "WUA automation metadata is supplied by the operating system.")]
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050", Justification = "WUA automation requires the runtime binder.")]
    private static string? ReadServiceName(object service)
    {
        try
        {
            return ((dynamic)service).Name?.ToString();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The name is only used in warnings.
            return null;
        }
    }

    internal static void TryReleaseCom(object? comObj)
    {
        if (comObj is not null && Marshal.IsComObject(comObj))
        {
            try
            {
                Marshal.ReleaseComObject(comObj);
            }
            catch
            {
                // Ignore COM release errors
            }
        }
    }
}
