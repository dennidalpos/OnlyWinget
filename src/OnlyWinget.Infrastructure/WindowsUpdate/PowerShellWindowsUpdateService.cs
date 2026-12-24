using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using OnlyWinget.Application.System;
using OnlyWinget.Application.WindowsUpdate;
using OnlyWinget.Application.Winget;

namespace OnlyWinget.Infrastructure.WindowsUpdate;

public sealed class PowerShellWindowsUpdateService(
    IExternalProcessRunner commandRunner,
    ISystemCapabilityService capabilityService,
    IProgress<IReadOnlyList<WindowsUpdateInstallResult>>? processedRows = null) : IWindowsUpdateService
{
    // Settable so tests do not wait in real time.
    internal global::System.TimeSpan AdditionalServiceLimit { get; init; } = WindowsUpdateServiceSearch.AdditionalServiceLimit;
    internal global::System.TimeSpan AbortGrace { get; init; } = WindowsUpdateServiceSearch.AbortGrace;
    internal global::System.TimeSpan InstallLimit { get; init; } = global::System.TimeSpan.FromMinutes(30);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<WindowsUpdateOperationOutcome<WindowsUpdateItem>> ScanAsync(
        WindowsUpdateOptions options,
        CancellationToken cancellationToken)
    {
        var unavailable = await GetUnavailableReasonAsync(cancellationToken).ConfigureAwait(false);
        if (unavailable is not null)
        {
            return WindowsUpdateOperationOutcome<WindowsUpdateItem>.Failure(
                new WindowsUpdateError(unavailable),
                string.Empty);
        }

        var script = ApplyOptions(ScanScript, options);
        var result = await RunPowerShellAsync(script, cancellationToken, global::System.TimeSpan.FromMinutes(10)).ConfigureAwait(false);
        var envelope = ReadEnvelope<WindowsUpdateItemDto>(result);
        var outcome = envelope.Succeeded
            ? WindowsUpdateOperationOutcome<WindowsUpdateItem>.Success(
                envelope.Rows.Select(row => row.ToModel()).ToArray(),
                result.StandardOutput)
            : WindowsUpdateOperationOutcome<WindowsUpdateItem>.Failure(
                new WindowsUpdateError(envelope.Error ?? "Windows Update scan failed.", result.StandardError),
                result.StandardOutput);
        return outcome with { Warnings = envelope.ToWarnings() };
    }

    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "WindowsUpdate DTO types are known statically.")]
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050", Justification = "WindowsUpdate DTO types are known statically.")]
    public async Task<WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>> InstallAsync(
        IReadOnlyList<WindowsUpdateIdentity> updates,
        WindowsUpdateOptions options,
        CancellationToken cancellationToken,
        IProgress<OperationProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(updates);
        var unavailable = await GetUnavailableReasonAsync(cancellationToken).ConfigureAwait(false);
        if (unavailable is not null)
        {
            return WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>.Failure(
                new WindowsUpdateError(unavailable),
                string.Empty);
        }

        // One short key per update, because the selection shares the command line limit with the script.
        var selectedJson = JsonSerializer.Serialize(
            updates.Select(update => $"{update.UpdateId}|{update.RevisionNumber.ToString(global::System.Globalization.CultureInfo.InvariantCulture)}"),
            JsonOptions);
        var script = ApplyOptions(InstallScript, options)
            .Replace("__SELECTED_JSON__", EscapePowerShellHereString(selectedJson), StringComparison.Ordinal);

        // The script reports each processed update at once: after a cancellation its final output may be missing.
        var processed = new ConcurrentQueue<WindowsUpdateInstallResult>();
        var errorLines = new InlineProgress<string>(line =>
        {
            if (line.StartsWith(WindowsUpdateProgressParser.RowPrefix, StringComparison.Ordinal))
            {
                var row = JsonSerializer.Deserialize<WindowsUpdateInstallResultDto>(line[WindowsUpdateProgressParser.RowPrefix.Length..], JsonOptions)!.ToModel();
                processed.Enqueue(row);
                processedRows?.Report([row]);
            }
            else if (progress is not null && WindowsUpdateProgressParser.Parse(line, updates.Count) is { } parsed)
            {
                progress.Report(parsed);
            }
        });

        ExternalProcessResult result;
        var envelope = new WindowsUpdateEnvelope<WindowsUpdateInstallResultDto>(false, [], null);
        try
        {
            result = await RunPowerShellAsync(script, cancellationToken, InstallLimit, errorLines, output =>
            {
                envelope = ReadEnvelope<WindowsUpdateInstallResultDto>(output);
                return envelope.Succeeded || envelope.InstallEnded;
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!processed.IsEmpty)
        {
            return WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>.Cancelled(processed.ToArray()) with { Warnings = envelope.ToWarnings() };
        }
        catch (Exception ex) when (!processed.IsEmpty && ex is TimeoutException or InvalidOperationException)
        {
            return new WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>(false, processed.ToArray(), string.Empty,
                new WindowsUpdateError(ex.Message + " Some updates were already processed; check Windows Update before retrying."))
            { Warnings = envelope.ToWarnings() };
        }

        if (envelope.Succeeded)
        {
            progress?.Report(new OperationProgress(
                "WindowsUpdate",
                WingetProgressPhase.Completed,
                100,
                updates.Count,
                updates.Count));
        }
        else
        {
            progress?.Report(new OperationProgress(
                "WindowsUpdate",
                WingetProgressPhase.Failed,
                100,
                0,
                updates.Count));
        }

        // A failed outcome keeps the rows of the updates that were already processed.
        var outcome = envelope.Succeeded
            ? WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>.Success(
                envelope.Rows.Select(row => row.ToModel()).ToArray(),
                result.StandardOutput)
            : new WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>(
                false,
                envelope.Rows is { Count: > 0 } rows ? rows.Select(row => row.ToModel()).ToArray() : processed.ToArray(),
                result.StandardOutput,
                new WindowsUpdateError(envelope.Error ?? "Windows Update install failed.", WindowsUpdateProgressParser.StripMarkerLines(result.StandardError)));
        return outcome with { Warnings = envelope.ToWarnings() };
    }

    /// <param name="hasEnded">
    /// Reads the output and tells whether the work had ended before a cancellation or timeout reached it. Its result is
    /// then returned, as in the COM path, because the changes have already been made.
    /// </param>
    internal async Task<ExternalProcessResult> RunPowerShellAsync(
        string script,
        CancellationToken cancellationToken,
        global::System.TimeSpan? timeout = null,
        IProgress<string>? standardErrorLines = null,
        Func<ExternalProcessResult, bool>? hasEnded = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var eventName = @"Local\OnlyWinget-WUA-" + Guid.NewGuid().ToString("N");
        using var cancellationEvent = OperatingSystem.IsWindows()
            ? new EventWaitHandle(false, EventResetMode.ManualReset, eventName)
            : new EventWaitHandle(false, EventResetMode.ManualReset);
        using var timeoutCancellation = new CancellationTokenSource(timeout ?? global::System.TimeSpan.FromMinutes(10));
        using var requestedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCancellation.Token);
        using var stopProcess = new CancellationTokenSource();
        using var registration = requestedCancellation.Token.Register(() =>
        {
            cancellationEvent.Set();
            stopProcess.CancelAfter(global::System.TimeSpan.FromSeconds(30));
        });
        requestedCancellation.Token.ThrowIfCancellationRequested();
        var executable = OnlyWinget.Infrastructure.System.PowerShellExecutableProvider.GetPreferredExecutable();
        var wrappedScript = PowerShellWindowsUpdateJob.Script.Replace("__CANCELLATION_EVENT__", eventName, StringComparison.Ordinal)
            .Replace("__ABORT_GRACE_MS__", ToMilliseconds(AbortGrace), StringComparison.Ordinal)
            + "\ntry {\n" + script + "\n} finally { $cancellationEvent.Dispose() }";
        // Indentation and comment lines are dropped: the encoded script and the selected updates must fit the Windows
        // command line limit.
        wrappedScript = Regex.Replace(wrappedScript, @"(\r?\n *(#[^\r\n]*)?)+", "\n");
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(wrappedScript));
        ExternalProcessResult result;
        try
        {
            result = await commandRunner.RunAsync(
                executable,
                ["-NoProfile", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded],
                stopProcess.Token,
                timeout: Timeout.InfiniteTimeSpan,
                standardErrorLines: standardErrorLines)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopProcess.IsCancellationRequested)
        {
            throw new TimeoutException("Windows Update did not finish cancellation within 30 seconds. Its native operation may still be running; do not retry automatically.");
        }

        var ended = hasEnded?.Invoke(result) ?? false;
        if (result.StandardError.Contains("##OWU-ABORT-FAILED##", StringComparison.Ordinal)
            || result.StandardError.Contains("##OWU-CLEANUP-FAILED##", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Windows Update native cancellation or cleanup failed. Its operation state is uncertain; do not retry automatically. "
                + WindowsUpdateProgressParser.StripMarkerLines(result.StandardError));
        }

        // As in the COM path, a cancellation is only confirmed when every search is known to have stopped.
        if (requestedCancellation.IsCancellationRequested && result.StandardError.Contains(WindowsUpdateProgressParser.SearchActiveMarker, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The operation was cancelled, but Windows Update did not confirm that a search has stopped. Its state is uncertain. Check Windows Update before retrying.");
        }

        if (ended)
        {
            return result;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (timeoutCancellation.IsCancellationRequested)
        {
            throw new TimeoutException("Windows Update timed out; cancellation was requested and the worker exited.");
        }

        return result;
    }

    private async Task<string?> GetUnavailableReasonAsync(CancellationToken cancellationToken)
    {
        var capabilities = await capabilityService.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        return capabilities.CanUseWindowsUpdate ? null : capabilities.WindowsUpdateUnavailableMessage;
    }

    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "WindowsUpdate DTO types are known statically.")]
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050", Justification = "WindowsUpdate DTO types are known statically.")]
    private static WindowsUpdateEnvelope<T> ReadEnvelope<T>(ExternalProcessResult result)
    {
        if (string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            return new WindowsUpdateEnvelope<T>(
                false,
                [],
                string.IsNullOrWhiteSpace(result.StandardError) ? "Windows Update returned no output." : WindowsUpdateProgressParser.StripMarkerLines(result.StandardError).Trim());
        }

        try
        {
            var envelope = JsonSerializer.Deserialize<WindowsUpdateEnvelope<T>>(result.StandardOutput, JsonOptions);
            return envelope ?? new WindowsUpdateEnvelope<T>(false, [], "Windows Update returned invalid output.");
        }
        catch (JsonException)
        {
            return new WindowsUpdateEnvelope<T>(false, [], result.StandardOutput.Trim());
        }
    }

    private static string EscapePowerShellHereString(string value) =>
        value.Replace("'@", "' + \"@\" + '", StringComparison.Ordinal);

    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "WindowsUpdate DTO types are known statically.")]
    [global::System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050", Justification = "WindowsUpdate DTO types are known statically.")]
    private string ApplyOptions(string script, WindowsUpdateOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var criteria = WindowsUpdateSearchCriteria.Build(options);
        var optionsJson = JsonSerializer.Serialize(
            new WindowsUpdateOptionsDto(
                criteria,
                options.IncludeMicrosoftUpdates,
                options.DownloadOnly,
                [.. WindowsUpdateServiceTargets.ExcludedServiceIds.Select(id => id.ToLowerInvariant())],
                [.. options.SearchFirst.Select(service => service.ServiceId ?? string.Empty)]),
            JsonOptions);
        return script.Replace("__OPTIONS_JSON__", EscapePowerShellHereString(optionsJson), StringComparison.Ordinal)
            .Replace("__SERVICE_LIMIT_MS__", ToMilliseconds(AdditionalServiceLimit), StringComparison.Ordinal);
    }

    private static string ToMilliseconds(global::System.TimeSpan value) =>
        ((long)value.TotalMilliseconds).ToString(global::System.Globalization.CultureInfo.InvariantCulture);

    // Both scripts search the primary service and every other registered service except the excluded ones, mirroring
    // WindowsUpdateServiceTargets and WindowsUpdateServiceSearch in the COM path. The default service has an empty ID in
    // the JSON, and each search has its own session, so one that is left behind shares nothing with later work.
    private const string ScanScript = """
$ErrorActionPreference = 'Stop'
$warnings = @()
$serviceNames = @{}
try {
    $options = @'
__OPTIONS_JSON__
'@ | ConvertFrom-Json
    $serviceIds = @($null)
    try {
        $serviceManager = New-Object -ComObject Microsoft.Update.ServiceManager
        foreach ($service in @($serviceManager.Services)) {
            $id = [string]$service.ServiceID
            if ($id -and -not (@($options.excludedServiceIds) -contains $id.ToLowerInvariant()) -and -not ($serviceIds -contains $id)) {
                $serviceIds += $id
                try { $serviceNames[$id] = [string]$service.Name }
                catch { } # The name is only used in warnings.
            }
        }
    }
    catch {
        # Service discovery is optional: search the primary service only.
    }

    $rows = @()
    $seen = @{}
    foreach ($serviceId in $serviceIds) {
        try {
            $searchState.timedOut = $false
            $limit = if ($null -eq $serviceId) { 0 } else { __SERVICE_LIMIT_MS__ }
            $session = New-Object -ComObject Microsoft.Update.Session
            $searcher = $session.CreateUpdateSearcher()
            if ($null -ne $serviceId) {
                $searcher.ServerSelection = 3
                $searcher.ServiceID = $serviceId
            }
            elseif ([bool]$options.includeMicrosoftUpdates) {
                try {
                    $microsoftUpdate = @((New-Object -ComObject Microsoft.Update.ServiceManager).Services) | Where-Object {
                        $_.ServiceID -eq '7971f918-a847-4430-9279-4a52d1efe18d'
                    } | Select-Object -First 1
                    if ($null -ne $microsoftUpdate) {
                        $searcher.ServerSelection = 3
                        $searcher.ServiceID = [string]$microsoftUpdate.ServiceID
                    }
                }
                catch {
                    # Continue with the default Windows Update service. Optional service discovery must not block scanning.
                }
            }
            $search = Invoke-OnlyWingetUpdateJob -Begin { param($callback) $searcher.BeginSearch([string]$options.criteria, $callback, $null) } -End { param($job) $searcher.EndSearch($job) } -LimitMs $limit
            if ([int]$search.ResultCode -ne 2) { throw 'Windows Update search did not complete successfully.' }
        }
        catch {
            if ($null -eq $serviceId -or $cancellationEvent.WaitOne(0)) { throw }
            $warnings += [pscustomobject]@{
                serviceId = [string]$serviceId
                serviceName = [string]$serviceNames[$serviceId]
                timedOut = $searchState.timedOut
                detail = [string]$_.Exception.Message
            }
            continue
        }

        foreach ($update in $search.Updates) {
            $key = "$([string]$update.Identity.UpdateID)|$([int]$update.Identity.RevisionNumber)".ToLowerInvariant()
            if ($seen.ContainsKey($key)) { continue }
            $seen[$key] = $true
            $categories = @()
            foreach ($category in $update.Categories) {
                if ($category.Name) {
                    $categories += [string]$category.Name
                }
            }

            $rows += [pscustomobject]@{
                updateId = [string]$update.Identity.UpdateID
                revisionNumber = [int]$update.Identity.RevisionNumber
                title = [string]$update.Title
                description = [string]$update.Description
                severity = [string]$update.MsrcSeverity
                categories = $categories
                knowledgeBaseArticles = @($update.KBArticleIDs | ForEach-Object { [string]$_ })
                maxDownloadSize = [uint64]$update.MaxDownloadSize
                isDownloaded = [bool]$update.IsDownloaded
                rebootRequired = [bool]$update.RebootRequired
                serviceId = [string]$serviceId
            }
        }
    }

    [pscustomobject]@{
        succeeded = $true
        rows = $rows
        error = $null
        warnings = $warnings
    } | ConvertTo-Json -Depth 8 -Compress
}
catch {
    [pscustomobject]@{
        succeeded = $false
        rows = @()
        error = $_.Exception.Message
        warnings = $warnings
    } | ConvertTo-Json -Depth 8 -Compress
}
""";

    private const string InstallScript = """
$ErrorActionPreference = 'Stop'
$warnings = @()
$serviceNames = @{}
$rows = @()
$processedGroups = 0
$state = @{ installed = $false }
try {
    $options = @'
__OPTIONS_JSON__
'@ | ConvertFrom-Json
    $selected = @'
__SELECTED_JSON__
'@ | ConvertFrom-Json
    if ($null -eq $selected) {
        $selected = @()
    }
    if ($selected -isnot [System.Array]) {
        $selected = @($selected)
    }

    $serviceIds = @($null)
    try {
        $serviceManager = New-Object -ComObject Microsoft.Update.ServiceManager
        foreach ($service in @($serviceManager.Services)) {
            $id = [string]$service.ServiceID
            if ($id -and -not (@($options.excludedServiceIds) -contains $id.ToLowerInvariant()) -and -not ($serviceIds -contains $id)) {
                $serviceIds += $id
                try { $serviceNames[$id] = [string]$service.Name }
                catch { } # The name is only used in warnings.
            }
        }
    }
    catch {
        # Service discovery is optional: search the primary service only.
    }

    # The services that offered the selected updates come first; both parts keep the scan order.
    $first = @($options.searchFirst)
    $serviceIds = @($serviceIds | Where-Object { $first -contains [string]$_ }) + @($serviceIds | Where-Object { $first -notcontains [string]$_ })

    # One group per service: each update is installed through the service that offered it.
    $groups = @()
    $matched = @{}
    foreach ($serviceId in $serviceIds) {
        try {
            $searchState.timedOut = $false
            $limit = if ($null -eq $serviceId) { 0 } else { __SERVICE_LIMIT_MS__ }
            $session = New-Object -ComObject Microsoft.Update.Session
            $searcher = $session.CreateUpdateSearcher()
            if ($null -ne $serviceId) {
                $searcher.ServerSelection = 3
                $searcher.ServiceID = $serviceId
            }
            elseif ([bool]$options.includeMicrosoftUpdates) {
                try {
                    $microsoftUpdate = @((New-Object -ComObject Microsoft.Update.ServiceManager).Services) | Where-Object {
                        $_.ServiceID -eq '7971f918-a847-4430-9279-4a52d1efe18d'
                    } | Select-Object -First 1
                    if ($null -ne $microsoftUpdate) {
                        $searcher.ServerSelection = 3
                        $searcher.ServiceID = [string]$microsoftUpdate.ServiceID
                    }
                }
                catch {
                    # Continue with the default Windows Update service. Optional service discovery must not block scanning.
                }
            }
            $search = Invoke-OnlyWingetUpdateJob -Begin { param($callback) $searcher.BeginSearch([string]$options.criteria, $callback, $null) } -End { param($job) $searcher.EndSearch($job) } -LimitMs $limit
            if ([int]$search.ResultCode -ne 2) { throw 'Windows Update search did not complete successfully. Installation was not started.' }
        }
        catch {
            if ($null -eq $serviceId -or $cancellationEvent.WaitOne(0)) { throw }
            $warnings += [pscustomobject]@{
                serviceId = [string]$serviceId
                serviceName = [string]$serviceNames[$serviceId]
                timedOut = $searchState.timedOut
                detail = [string]$_.Exception.Message
            }
            continue
        }

        $collection = New-Object -ComObject Microsoft.Update.UpdateColl
        $metadata = @()
        foreach ($wanted in $selected) {
            if ($matched.ContainsKey($wanted)) { continue }
            foreach ($update in $search.Updates) {
                if ("$([string]$update.Identity.UpdateID)|$([int]$update.Identity.RevisionNumber)" -ieq $wanted) {
                    [void]$collection.Add($update)
                    $matched[$wanted] = $true
                    $metadata += [pscustomobject]@{
                        updateId = [string]$update.Identity.UpdateID
                        revisionNumber = [int]$update.Identity.RevisionNumber
                        title = [string]$update.Title
                    }
                    break
                }
            }
        }

        if ($collection.Count -gt 0) {
            $groups += ,([pscustomobject]@{ session = $session; collection = $collection; metadata = $metadata })
        }
        if ($matched.Count -eq $selected.Count) { break }
    }

    if ($matched.Count -eq 0 -or $matched.Count -ne $selected.Count) {
        [pscustomobject]@{
            succeeded = $false
            rows = @()
            error = 'Selected Windows updates were not found. Run scan again.'
            warnings = $warnings
        } | ConvertTo-Json -Depth 8 -Compress
        exit 0
    }

    if ($searchState.active.Count -gt 0) {
        throw 'Windows Update did not confirm that the search on an additional service has stopped. Installation was not started. Restart Windows or try again later.'
    }
    if ($cancellationEvent.WaitOne(0)) { throw [OperationCanceledException]::new() }

    foreach ($group in $groups) {
        foreach ($update in $group.collection) {
            if (-not $update.EulaAccepted) { $update.AcceptEula() }
        }
    }

    foreach ($group in $groups) {
        $state.installed = $false
        $collection = $group.collection
        [Console]::Error.WriteLine("##OWU-PROGRESS##Downloading##0")
        $downloader = $group.session.CreateUpdateDownloader()
        $downloader.Updates = $collection
        $downloadResult = Invoke-OnlyWingetUpdateJob -Begin { param($callback, $progressCallback) $downloader.BeginDownload($progressCallback, $callback, $null) } -End { param($job) $downloader.EndDownload($job) }
        if ([int]$downloadResult.ResultCode -ne 2) {
            throw 'Windows Update download did not complete successfully. Installation was not started.'
        }
        [Console]::Error.WriteLine("##OWU-PROGRESS##Downloading##100")

        if ([bool]$options.downloadOnly) {
            foreach ($item in $group.metadata) {
                $row = [pscustomobject]@{
                    updateId = [string]$item.updateId
                    revisionNumber = [int]$item.revisionNumber
                    title = [string]$item.title
                    succeeded = $true
                    rebootRequired = $false
                    resultCode = '2'
                    hResult = 0
                    message = 'Downloaded; not installed.'
                }
                $rows += $row
                [Console]::Error.WriteLine('##OWU-ROW##' + ($row | ConvertTo-Json -Compress))
            }
            $processedGroups++
            continue
        }

        [Console]::Error.WriteLine("##OWU-PROGRESS##Installing##0")
        $installer = $group.session.CreateUpdateInstaller()
        $installer.Updates = $collection
        $install = Invoke-OnlyWingetUpdateJob -Begin { param($callback, $progressCallback) $installer.BeginInstall($progressCallback, $callback, $null) } -End { param($job) $state.installed = $true; $installer.EndInstall($job) }
        [Console]::Error.WriteLine("##OWU-PROGRESS##Installing##100")
        for ($index = 0; $index -lt $collection.Count; $index++) {
            $updateResult = $install.GetUpdateResult($index)
            if ($null -eq $updateResult.ResultCode) { throw 'Windows Update returned no result for an update.' }
            $item = $group.metadata[$index]
            $succeeded = $updateResult.ResultCode -eq 2
            $row = [pscustomobject]@{
                updateId = [string]$item.updateId
                revisionNumber = [int]$item.revisionNumber
                title = [string]$item.title
                succeeded = [bool]$succeeded
                rebootRequired = [bool]$install.RebootRequired
                resultCode = [string]$updateResult.ResultCode
                hResult = [int]$updateResult.HResult
            }
            $rows += $row
            [Console]::Error.WriteLine('##OWU-ROW##' + ($row | ConvertTo-Json -Compress))
        }
        $processedGroups++
    }

    [pscustomobject]@{
        succeeded = $true
        rows = $rows
        error = $null
        warnings = $warnings
    } | ConvertTo-Json -Depth 8 -Compress
}
catch {
    # Rows already collected describe real changes: return them with the error.
    $message = $_.Exception.Message
    if ($state.installed) { $message += ' The installation had already ended, but not all its results could be read.' }
    if ($processedGroups -gt 0) { $message += ' Updates from an earlier service were already processed; check Windows Update before retrying.' }
    elseif ($state.installed) { $message += ' Check Windows Update before retrying.' }
    [pscustomobject]@{
        succeeded = $false
        rows = $rows
        error = $message
        warnings = $warnings
        installEnded = $state.installed
    } | ConvertTo-Json -Depth 8 -Compress
}
""";

    private sealed record WindowsUpdateEnvelope<T>(
        [property: JsonPropertyName("succeeded")] bool Succeeded,
        [property: JsonPropertyName("rows")] IReadOnlyList<T> Rows,
        [property: JsonPropertyName("error")] string? Error,
        [property: JsonPropertyName("warnings")] IReadOnlyList<WindowsUpdateWarningDto>? Warnings = null,
        [property: JsonPropertyName("installEnded")] bool InstallEnded = false)
    {
        public IReadOnlyList<WindowsUpdateServiceWarning> ToWarnings() =>
            Warnings?.Select(warning => warning.ToModel()).ToArray() ?? [];
    }

    private sealed record WindowsUpdateWarningDto(
        [property: JsonPropertyName("serviceId")] string ServiceId,
        [property: JsonPropertyName("serviceName")] string? ServiceName,
        [property: JsonPropertyName("detail")] string? Detail,
        [property: JsonPropertyName("timedOut")] bool TimedOut = false)
    {
        public WindowsUpdateServiceWarning ToModel() =>
            TimedOut
                ? new(ServiceId, ServiceName, WindowsUpdateServiceWarningReason.TimedOut)
                : new(ServiceId, ServiceName, WindowsUpdateServiceWarningReason.Failed, Detail);
    }

    private sealed record WindowsUpdateOptionsDto(
        [property: JsonPropertyName("criteria")] string Criteria,
        [property: JsonPropertyName("includeMicrosoftUpdates")] bool IncludeMicrosoftUpdates,
        [property: JsonPropertyName("downloadOnly")] bool DownloadOnly,
        [property: JsonPropertyName("excludedServiceIds")] IReadOnlyList<string> ExcludedServiceIds,
        [property: JsonPropertyName("searchFirst")] IReadOnlyList<string> SearchFirst);

    private sealed record WindowsUpdateItemDto(
        [property: JsonPropertyName("updateId")] string UpdateId,
        [property: JsonPropertyName("revisionNumber")] int RevisionNumber,
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("description")] string? Description,
        [property: JsonPropertyName("severity")] string? Severity,
        [property: JsonPropertyName("categories")] IReadOnlyList<string>? Categories,
        [property: JsonPropertyName("knowledgeBaseArticles")] IReadOnlyList<string>? KnowledgeBaseArticles,
        [property: JsonPropertyName("maxDownloadSize")] ulong MaxDownloadSize,
        [property: JsonPropertyName("isDownloaded")] bool IsDownloaded,
        [property: JsonPropertyName("rebootRequired")] bool RebootRequired,
        [property: JsonPropertyName("serviceId")] string? ServiceId = null)
    {
        public WindowsUpdateItem ToModel() =>
            new(
                new WindowsUpdateIdentity(UpdateId, RevisionNumber),
                Title,
                Description,
                Severity,
                Categories ?? [],
                KnowledgeBaseArticles ?? [],
                MaxDownloadSize,
                IsDownloaded,
                RebootRequired,
                Service: ServiceId is null ? null : new WindowsUpdateOfferingService(ServiceId.Length == 0 ? null : ServiceId));
    }

    private sealed record WindowsUpdateInstallResultDto(
        [property: JsonPropertyName("updateId")] string UpdateId,
        [property: JsonPropertyName("revisionNumber")] int RevisionNumber,
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("succeeded")] bool Succeeded,
        [property: JsonPropertyName("rebootRequired")] bool RebootRequired,
        [property: JsonPropertyName("resultCode")] string ResultCode,
        [property: JsonPropertyName("hResult")] int HResult,
        [property: JsonPropertyName("message")] string? Message = null)
    {
        public WindowsUpdateInstallResult ToModel() =>
            new(
                new WindowsUpdateIdentity(UpdateId, RevisionNumber),
                Title,
                Succeeded,
                RebootRequired,
                ResultCode,
                Message ?? WindowsUpdateErrorCodes.Describe(HResult));
    }
}
