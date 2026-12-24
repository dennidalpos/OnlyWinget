using OnlyWinget.Application.System;
using OnlyWinget.Application.WindowsUpdate;
using OnlyWinget.Application.Winget;
using OnlyWinget.Infrastructure.System;
using OnlyWinget.Infrastructure.WindowsUpdate;

namespace OnlyWinget.Tests;

public sealed class PowerShellWindowsUpdateJobTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletedOrFailedEndAlwaysCleansUp(bool failEnd)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var directory = Directory.CreateTempSubdirectory("OnlyWinget-WUA-test-");
        var trace = Path.Combine(directory.FullName, "trace.txt");
        try
        {
            var script = FixtureScript(trace, complete: true, failEnd);
            var result = await CreateService().RunPowerShellAsync(script, CancellationToken.None);
            Assert.True(result.ExitCode == (failEnd ? 1 : 0), result.StandardError);
            Assert.True(File.Exists(trace), result.StandardError);
            Assert.Equal("end,cleanup", await File.ReadAllTextAsync(trace));
            if (!failEnd) { Assert.Contains("completed", result.StandardOutput, StringComparison.Ordinal); }
        }
        finally
        {
            if (File.Exists(trace)) { File.Delete(trace); }
            directory.Delete();
        }
    }

    [Fact]
    public async Task NonAsciiTextIsReadBackUnchanged()
    {
        if (!OperatingSystem.IsWindows()) { return; }

        // Windows PowerShell writes the console code page by default, for example 850, while the app reads UTF-8.
        var result = await CreateService().RunPowerShellAsync(
            "'Qualità € 日本'; [Console]::Error.WriteLine('Perché')", CancellationToken.None);

        Assert.Equal("Qualità € 日本", result.StandardOutput.Trim());
        Assert.Contains("Perché", result.StandardError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ActiveCancellationWaitsForCleanupAndReportsNativeCleanupFailure(bool failCleanup, bool timeout)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var directory = Directory.CreateTempSubdirectory("OnlyWinget-WUA-test-");
        var trace = Path.Combine(directory.FullName, "trace.txt");
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var script = FixtureScript(trace, complete: false, failEnd: false);
            if (failCleanup)
            {
                script = script.Replace("($this.Calls -join ','))", "($this.Calls -join ',')); throw 'fixture cleanup failure'", StringComparison.Ordinal);
            }
            var task = CreateService().RunPowerShellAsync(script,
                cancellation.Token, timeout: TimeSpan.FromSeconds(timeout ? 10 : 60), standardErrorLines: new InlineProgress<string>(line =>
                {
                    if (line == "job-started") { started.TrySetResult(); }
                }));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(20));
            if (!timeout) { cancellation.Cancel(); }
            if (failCleanup)
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => task);
                Assert.Contains("state is uncertain", error.Message, StringComparison.Ordinal);
            }
            else if (timeout)
            {
                await Assert.ThrowsAsync<TimeoutException>(() => task);
            }
            else
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            }
            Assert.Equal("abort,cleanup", await File.ReadAllTextAsync(trace));
        }
        finally
        {
            cancellation.Cancel();
            if (File.Exists(trace)) { File.Delete(trace); }
            directory.Delete();
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task IncompleteSelectionOrUnsuccessfulSearchCannotAcceptEulaOrStartDownload(int searchResult)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var fixture = $$"""
$fixtureUpdate = [pscustomobject]@{ Identity = [pscustomobject]@{ UpdateID = 'available'; RevisionNumber = 1 }; Title = 'fixture'; EulaAccepted = $false }
$fixtureUpdate | Add-Member ScriptMethod AcceptEula { throw 'FORBIDDEN EULA MUTATION' }
$fixtureSearcher = [pscustomobject]@{ Result = [pscustomobject]@{ ResultCode = {{searchResult}}; Updates = @($fixtureUpdate) } }
$fixtureSearcher | Add-Member ScriptMethod BeginSearch {
    param($criteria, $callback, $state)
    $fakeJob = [pscustomobject]@{}
    $fakeJob | Add-Member ScriptMethod CleanUp { }
    $callback.Invoke($fakeJob, $null)
    return $fakeJob
}
$fixtureSearcher | Add-Member ScriptMethod EndSearch { param($job) return $this.Result }
$fixtureSession = [pscustomobject]@{ Searcher = $fixtureSearcher }
$fixtureSession | Add-Member ScriptMethod CreateUpdateSearcher { return $this.Searcher }
$fixtureSession | Add-Member ScriptMethod CreateUpdateDownloader { throw 'FORBIDDEN DOWNLOAD' }
function New-Object {
    param([Parameter(Position=0)][string]$TypeName, [string]$ComObject)
    switch ($ComObject) {
        'Microsoft.Update.Session' { return $fixtureSession }
        'Microsoft.Update.UpdateColl' { return ,([Collections.ArrayList]::new()) }
        default { return Microsoft.PowerShell.Utility\New-Object -TypeName $TypeName }
    }
}
""";
        var service = new PowerShellWindowsUpdateService(new FixtureRunner(fixture), new AvailableCapabilities());
        var result = await service.InstallAsync(
            [new WindowsUpdateIdentity("available", 1), new WindowsUpdateIdentity("available", 2)], new(), CancellationToken.None);
        Assert.False(result.Succeeded);
        Assert.DoesNotContain("FORBIDDEN", result.Error?.Message ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains(searchResult == 2 ? "not found" : "search did not complete", result.Error?.Message ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailedAdditionalServicesAreReportedAsWarningsByScanAndInstall()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        const string fixture = """
$fixtureUpdate = [pscustomobject]@{ Identity = [pscustomobject]@{ UpdateID = 'available'; RevisionNumber = 1 }; Title = 'fixture'; EulaAccepted = $true; Categories = @(); KBArticleIDs = @(); MaxDownloadSize = 0; IsDownloaded = $false; RebootRequired = $false }
$unnamedService = [pscustomobject]@{ ServiceID = 'unnamed-id' }
$unnamedService | Add-Member ScriptProperty Name { throw 'fixture name failure' }
$fixtureSession = [pscustomobject]@{}
$fixtureSession | Add-Member ScriptMethod CreateUpdateDownloader { throw 'FORBIDDEN DOWNLOAD' }
$fixtureSession | Add-Member ScriptMethod CreateUpdateSearcher {
    $searcher = [pscustomobject]@{ ServerSelection = 0; ServiceID = ''; Result = [pscustomobject]@{ ResultCode = 2; Updates = @($fixtureUpdate) } }
    $searcher | Add-Member ScriptMethod BeginSearch {
        param($criteria, $callback, $state)
        if ($this.ServiceID) { throw 'fixture service failure' }
        $fakeJob = [pscustomobject]@{}
        $fakeJob | Add-Member ScriptMethod CleanUp { }
        $callback.Invoke($fakeJob, $null)
        return $fakeJob
    }
    $searcher | Add-Member ScriptMethod EndSearch { param($job) return $this.Result }
    return $searcher
}
function New-Object {
    param([Parameter(Position=0)][string]$TypeName, [string]$ComObject)
    switch ($ComObject) {
        'Microsoft.Update.Session' { return $fixtureSession }
        'Microsoft.Update.ServiceManager' { return [pscustomobject]@{ Services = @($unnamedService, [pscustomobject]@{ ServiceID = 'extra-id'; Name = 'Extra service' }) } }
        'Microsoft.Update.UpdateColl' { return ,([Collections.ArrayList]::new()) }
        default { return Microsoft.PowerShell.Utility\New-Object -TypeName $TypeName }
    }
}
""";
        var service = new PowerShellWindowsUpdateService(new FixtureRunner(fixture), new AvailableCapabilities());

        var scan = await service.ScanAsync(new(), CancellationToken.None);
        var install = await service.InstallAsync(
            [new WindowsUpdateIdentity("available", 1), new WindowsUpdateIdentity("missing", 1)], new(), CancellationToken.None);
        var failedInstall = await service.InstallAsync([new WindowsUpdateIdentity("available", 1)], new(), CancellationToken.None);

        Assert.True(scan.Succeeded, scan.Error?.Message);
        Assert.Single(scan.Rows);
        Assert.False(install.Succeeded);
        Assert.Contains("not found", install.Error?.Message);
        Assert.False(failedInstall.Succeeded);
        Assert.Contains("FORBIDDEN DOWNLOAD", failedInstall.Error?.Message);
        Assert.Empty(failedInstall.Warnings);
        foreach (var warnings in new[] { scan.Warnings, install.Warnings })
        {
            Assert.Equal(["unnamed-id", "extra-id"], warnings.Select(warning => warning.ServiceId));
            Assert.Equal("Extra service", warnings[1].ServiceName);
            Assert.All(warnings, warning =>
            {
                Assert.Equal(WindowsUpdateServiceWarningReason.Failed, warning.Reason);
                Assert.Contains("fixture service failure", warning.Detail);
            });
        }
    }

    [Theory]
    [InlineData("powershell.exe")]
    [InlineData("pwsh.exe")]
    public async Task DownloadOnlyNeverTouchesTheInstaller(string host)
    {
        if (!IsHostAvailable(host)) { return; }
        var (result, calls, phases) = await RunInstallFixtureAsync(host, "$forbidInstaller = $true", new WindowsUpdateOptions { DownloadOnly = true });

        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Equal(["first", "second"], result.Rows.Select(row => row.Identity.UpdateId));
        Assert.All(result.Rows, row => AssertDownloaded(row));
        Assert.Equal(["download:first", "download:second"], calls);
        Assert.DoesNotContain(WingetProgressPhase.Installing, phases);
        Assert.Equal(WingetProgressPhase.Completed, phases[^1]);
        AssertBrokenServiceWarning(result);
    }

    [Theory]
    [InlineData("powershell.exe", false)]
    [InlineData("powershell.exe", true)]
    [InlineData("pwsh.exe", false)]
    [InlineData("pwsh.exe", true)]
    public async Task LaterServiceDownloadFailureKeepsTheRowsAlreadyProcessed(string host, bool downloadOnly)
    {
        if (!IsHostAvailable(host)) { return; }
        var (result, calls, phases) = await RunInstallFixtureAsync(host, "$failDownload = 'second'", new WindowsUpdateOptions { DownloadOnly = downloadOnly });

        Assert.False(result.Succeeded);
        var row = Assert.Single(result.Rows);
        Assert.Equal(new WindowsUpdateIdentity("first", 1), row.Identity);
        if (downloadOnly) { AssertDownloaded(row); }
        else { AssertInstalled(row); }
        Assert.Equal(
            "Windows Update download did not complete successfully. Installation was not started. Updates from an earlier service were already processed; check Windows Update before retrying.",
            result.Error?.Message);
        Assert.Equal(downloadOnly ? ["download:first", "download:second"] : ["download:first", "install:first", "download:second"], calls);
        Assert.Equal(WingetProgressPhase.Failed, phases[^1]);
        AssertBrokenServiceWarning(result);
    }

    [Theory]
    [InlineData("powershell.exe")]
    [InlineData("pwsh.exe")]
    public async Task FirstServiceDownloadFailureReturnsNoRows(string host)
    {
        if (!IsHostAvailable(host)) { return; }
        var (result, calls, _) = await RunInstallFixtureAsync(host, "$failDownload = 'first'", new());

        Assert.False(result.Succeeded);
        Assert.Empty(result.Rows);
        Assert.Equal("Windows Update download did not complete successfully. Installation was not started.", result.Error?.Message);
        Assert.Equal(["download:first"], calls);
        AssertBrokenServiceWarning(result);
    }

    [Theory]
    [InlineData("powershell.exe", "first", "$failEnd")]
    [InlineData("powershell.exe", "second", "$failResult")]
    [InlineData("powershell.exe", "second", "$emptyResult")]
    [InlineData("pwsh.exe", "first", "$failEnd")]
    [InlineData("pwsh.exe", "second", "$failResult")]
    [InlineData("pwsh.exe", "second", "$emptyResult")]
    public async Task UnreadableResultsAfterAnInstallationAreReported(string host, string updateId, string failure)
    {
        if (!IsHostAvailable(host)) { return; }
        var (result, calls, _) = await RunInstallFixtureAsync(host, $"{failure} = '{updateId}'", new());

        Assert.False(result.Succeeded);
        Assert.Contains($"install:{updateId}", calls);
        Assert.Contains("The installation had already ended, but not all its results could be read.", result.Error?.Message);
        Assert.EndsWith("heck Windows Update before retrying.", result.Error?.Message);
        if (updateId == "first")
        {
            Assert.Empty(result.Rows);
            Assert.DoesNotContain("earlier service", result.Error?.Message);
        }
        else
        {
            AssertInstalled(Assert.Single(result.Rows));
            Assert.Contains("Updates from an earlier service were already processed", result.Error?.Message);
        }
        AssertBrokenServiceWarning(result);
    }

    [Theory]
    [InlineData("powershell.exe")]
    [InlineData("pwsh.exe")]
    public async Task InstallReturnsTheResultOfEveryService(string host)
    {
        if (!IsHostAvailable(host)) { return; }
        var (result, calls, phases) = await RunInstallFixtureAsync(host, "$failedUpdate = 'second'", new());

        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Equal(2, result.Rows.Count);
        AssertInstalled(result.Rows[0]);
        Assert.Equal(
            new WindowsUpdateInstallResult(new WindowsUpdateIdentity("second", 1), "Title second", false, true, "4", "The operation failed for all the updates. (0x80240022)"),
            result.Rows[1]);
        Assert.Equal(["download:first", "install:first", "download:second", "install:second"], calls);
        Assert.Contains(WingetProgressPhase.Installing, phases);
        Assert.Equal(WingetProgressPhase.Completed, phases[^1]);
        AssertBrokenServiceWarning(result);
    }

    [Theory]
    [InlineData("powershell.exe", false)]
    [InlineData("powershell.exe", true)]
    [InlineData("pwsh.exe", false)]
    [InlineData("pwsh.exe", true)]
    public async Task CancellationDuringALaterServiceKeepsTheRowsAlreadyProcessed(string host, bool abortFails)
    {
        if (!IsHostAvailable(host)) { return; }
        using var cancellation = new CancellationTokenSource();
        var fixture = new InstallFixtureRun($"$hang = 'download:second'; $failAbort = ${abortFails}")
        {
            CancelOn = "fixture:download:second",
            Cancellation = cancellation
        };

        var result = await fixture.InstallAsync(host);

        Assert.False(result.Succeeded);
        AssertInstalled(Assert.Single(result.Rows));
        Assert.Equal(result.Rows, fixture.ProcessedRows);
        Assert.Equal(["download:first", "install:first", "download:second"], fixture.Calls);
        // Only a confirmed stop is a cancellation.
        Assert.Equal(!abortFails, result.IsCancelled);
        AssertBrokenServiceWarning(result);
        if (abortFails)
        {
            Assert.Contains("state is uncertain", result.Error?.Message);
            Assert.DoesNotContain("##OWU-ROW##", result.Error?.Message);
        }
    }

    [Theory]
    [InlineData("powershell.exe", false)]
    [InlineData("powershell.exe", true)]
    [InlineData("pwsh.exe", false)]
    [InlineData("pwsh.exe", true)]
    public async Task LateCancellationKeepsTheResultOfAnInstallationThatHasEnded(string host, bool unreadableResult)
    {
        if (!IsHostAvailable(host)) { return; }
        using var cancellation = new CancellationTokenSource();
        var fixture = new InstallFixtureRun("$awaitCancel = 'second'" + (unreadableResult ? "; $failResult = 'second'" : string.Empty))
        {
            CancelOn = "awaiting cancellation",
            Cancellation = cancellation
        };

        var result = await fixture.InstallAsync(host);

        Assert.True(cancellation.IsCancellationRequested);
        Assert.False(result.IsCancelled);
        Assert.Equal(!unreadableResult, result.Succeeded);
        Assert.Equal(unreadableResult ? ["first"] : ["first", "second"], result.Rows.Select(row => row.Identity.UpdateId));
        if (unreadableResult)
        {
            Assert.Contains("The installation had already ended", result.Error?.Message);
        }
    }

    [Theory]
    [InlineData("powershell.exe")]
    [InlineData("pwsh.exe")]
    public async Task CancellationWithoutProcessedRowsIsThrown(string host)
    {
        if (!IsHostAvailable(host)) { return; }
        using var cancellation = new CancellationTokenSource();
        var fixture = new InstallFixtureRun("$hang = 'download:first'") { CancelOn = "fixture:download:first", Cancellation = cancellation };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.InstallAsync(host));

        Assert.Empty(fixture.ProcessedRows);
    }

    [Theory]
    [InlineData("powershell.exe", false)]
    [InlineData("powershell.exe", true)]
    [InlineData("pwsh.exe", false)]
    [InlineData("pwsh.exe", true)]
    public async Task AdditionalServiceOverTheLimitIsAWarningAndBlocksTheInstallationOnlyWhileItMayBeActive(string host, bool ignoresAbort)
    {
        if (!IsHostAvailable(host)) { return; }
        var setup = "$hang = 'search:broken-id'" + (ignoresAbort ? "; $ignoreAbort = 'search:broken-id'" : string.Empty);

        var scans = new InstallFixtureRun(setup).ScanAsync(host);
        var installFixture = new InstallFixtureRun(setup);
        var install = await installFixture.InstallAsync(host);
        var scan = await scans;

        Assert.True(scan.Succeeded, scan.Error?.Message);
        Assert.Equal(["first", "second"], scan.Rows.Select(row => row.Identity.UpdateId));
        Assert.Equal([new(null), new("extra-id")], scan.Rows.Select(row => row.Service!));
        foreach (var warnings in new[] { scan.Warnings, install.Warnings })
        {
            Assert.Equal(new WindowsUpdateServiceWarning("broken-id", "Broken", WindowsUpdateServiceWarningReason.TimedOut), Assert.Single(warnings));
        }

        Assert.Equal(!ignoresAbort, install.Succeeded);
        if (ignoresAbort)
        {
            Assert.Contains("Installation was not started", install.Error?.Message);
            Assert.Empty(installFixture.Calls);
        }
        else
        {
            Assert.Equal(2, install.Rows.Count);
        }
    }

    [Theory]
    [InlineData("powershell.exe")]
    [InlineData("pwsh.exe")]
    public async Task CancellationWhileATimedOutSearchMayBeActiveIsUncertain(string host)
    {
        if (!IsHostAvailable(host)) { return; }
        using var cancellation = new CancellationTokenSource();
        var fixture = new InstallFixtureRun("$hang = 'search:broken-id', 'search:extra-id'; $ignoreAbort = 'search:broken-id'")
        {
            CancelOn = "searched:extra-id",
            Cancellation = cancellation
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.InstallAsync(host));

        Assert.Contains("state is uncertain", error.Message);
        Assert.Empty(fixture.Calls);
    }

    [Theory]
    [InlineData("powershell.exe")]
    [InlineData("pwsh.exe")]
    public async Task DefaultServiceHasNoLimitOfItsOwn(string host)
    {
        if (!IsHostAvailable(host)) { return; }
        using var cancellation = new CancellationTokenSource();
        var fixture = new InstallFixtureRun("$hang = 'search:'") { CancelOn = "searched:", CancelDelay = TimeSpan.FromSeconds(1.5), Cancellation = cancellation };

        // With a limit the script would end with an error long before the cancellation.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.InstallAsync(host));
    }

    [Theory]
    [InlineData("powershell.exe")]
    [InlineData("pwsh.exe")]
    public async Task InstallSearchesTheOfferingServicesFirstAndStopsWhenAllAreFound(string host)
    {
        if (!IsHostAvailable(host)) { return; }
        const string blocked = "$hang = 'search:broken-id'; $ignoreAbort = 'search:broken-id'";
        WindowsUpdateIdentity first = new("first", 1), second = new("second", 1);

        var runs = await Task.WhenAll(
            RunAsync([second], new WindowsUpdateOfferingService("EXTRA-ID")),
            RunAsync([first], new WindowsUpdateOfferingService(null)),
            RunAsync([first, second], new WindowsUpdateOfferingService("extra-id"), new WindowsUpdateOfferingService(null)),
            RunAsync([first], new WindowsUpdateOfferingService("extra-id")),
            RunAsync([second]));

        Assert.Equal([["extra-id"], [""], ["", "extra-id"], ["extra-id", ""], ["", "broken-id", "extra-id"]], runs.Select(run => run.Searches));
        Assert.All(runs[..4], run => Assert.True(run.Result.Succeeded, run.Result.Error?.Message));
        Assert.All(runs[..4], run => Assert.Empty(run.Result.Warnings));
        Assert.Contains("Installation was not started", runs[4].Result.Error?.Message);

        async Task<(WindowsUpdateOperationOutcome<WindowsUpdateInstallResult> Result, IReadOnlyList<string> Searches)> RunAsync(
            WindowsUpdateIdentity[] selected, params WindowsUpdateOfferingService[] searchFirst)
        {
            var fixture = new InstallFixtureRun(blocked) { Selected = selected };
            return (await fixture.InstallAsync(host, new WindowsUpdateOptions { SearchFirst = searchFirst }), fixture.Searches);
        }
    }

    [Fact]
    public async Task InstallScriptLeavesRoomForLargeSelections()
    {
        var runner = new RecordingRunner();
        var updates = Enumerable.Range(1, 35).Select(_ => new WindowsUpdateIdentity(Guid.NewGuid().ToString(), 200)).ToArray();

        var options = new WindowsUpdateOptions { SearchFirst = [new(null), .. Enumerable.Range(1, 3).Select(_ => new WindowsUpdateOfferingService(Guid.NewGuid().ToString()))] };

        await new PowerShellWindowsUpdateService(runner, new AvailableCapabilities()).InstallAsync(updates, options, CancellationToken.None);

        // CreateProcess accepts at most 32,767 characters, executable path included.
        Assert.InRange(runner.ArgumentLength, 1, 32_767 - 260);
    }

    private static void AssertDownloaded(WindowsUpdateInstallResult row) =>
        Assert.Equal(new WindowsUpdateInstallResult(row.Identity, "Title " + row.Identity.UpdateId, true, false, "2", "Downloaded; not installed."), row);

    private static void AssertInstalled(WindowsUpdateInstallResult row) =>
        Assert.Equal(new WindowsUpdateInstallResult(new WindowsUpdateIdentity("first", 1), "Title first", true, true, "2", null), row);

    private static void AssertBrokenServiceWarning(WindowsUpdateOperationOutcome<WindowsUpdateInstallResult> result) =>
        Assert.Equal("broken-id", Assert.Single(result.Warnings).ServiceId);

    private static bool IsHostAvailable(string host) =>
        OperatingSystem.IsWindows() && (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(directory => File.Exists(Path.Combine(directory.Trim('"'), host)));

    private static async Task<(WindowsUpdateOperationOutcome<WindowsUpdateInstallResult> Result, IReadOnlyList<string> Calls, IReadOnlyList<WingetProgressPhase> Phases)> RunInstallFixtureAsync(
        string host, string setup, WindowsUpdateOptions options)
    {
        var fixture = new InstallFixtureRun(setup);
        var result = await fixture.InstallAsync(host, options);
        return (result, fixture.Calls, fixture.Phases);
    }

    // The default service offers 'first', 'broken-id' cannot be searched and 'extra-id' offers 'second'.
    private sealed class InstallFixtureRun(string setup)
    {
        public WindowsUpdateIdentity[] Selected { get; init; } = [new("first", 1), new("second", 1)];
        public CancellationTokenSource? Cancellation { get; init; }
        public string? CancelOn { get; init; }
        public TimeSpan CancelDelay { get; init; }
        public List<WingetProgressPhase> Phases { get; } = [];
        public List<WindowsUpdateInstallResult> ProcessedRows { get; } = [];
        public IReadOnlyList<string> Calls { get; private set; } = [];
        public IReadOnlyList<string> Searches { get; private set; } = [];

        public Task<WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>> InstallAsync(string host, WindowsUpdateOptions? options = null) =>
            RunAsync(host, service => service.InstallAsync(Selected, options ?? new(), Cancellation?.Token ?? CancellationToken.None,
                new InlineProgress<OperationProgress>(progress => Phases.Add(progress.Phase))));

        public Task<WindowsUpdateOperationOutcome<WindowsUpdateItem>> ScanAsync(string host) =>
            RunAsync(host, service => service.ScanAsync(new(), CancellationToken.None));

        private async Task<T> RunAsync<T>(string host, Func<PowerShellWindowsUpdateService, Task<T>> run)
        {
            var directory = Directory.CreateTempSubdirectory("OnlyWinget-WUA-test-");
            var fixturePath = Path.Combine(directory.FullName, "fixture.ps1");
            var lines = new List<string>();
            try
            {
                // Loaded from a file: the fixture and the install script together exceed the command line limit.
                await File.WriteAllTextAsync(fixturePath, setup + "\n" + InstallFixture);
                var runner = new FixtureRunner($". '{fixturePath.Replace("'", "''", StringComparison.Ordinal)}'", host)
                {
                    ErrorLine = line =>
                    {
                        lines.Add(line);
                        if (line == CancelOn) Cancellation!.CancelAfter(CancelDelay);
                    }
                };
                var result = await run(new PowerShellWindowsUpdateService(runner, new AvailableCapabilities(),
                    new InlineProgress<IReadOnlyList<WindowsUpdateInstallResult>>(ProcessedRows.AddRange))
                {
                    AdditionalServiceLimit = TimeSpan.FromSeconds(0.5),
                    AbortGrace = TimeSpan.FromSeconds(0.5)
                });
                Assert.DoesNotContain(lines, line => line.StartsWith("fixture:FORBIDDEN", StringComparison.Ordinal));
                return result;
            }
            finally
            {
                Calls = Lines("fixture:");
                Searches = Lines("searched:");
                directory.Delete(recursive: true);
            }

            string[] Lines(string prefix) =>
                lines.Where(line => line.StartsWith(prefix, StringComparison.Ordinal)).Select(line => line[prefix.Length..]).ToArray();
        }
    }

    private const string InstallFixture = """
function Write-FixtureCall { param($Call) [Console]::Error.WriteLine("fixture:$Call") }
function New-FixtureJob {
    param($Callback, $Name)
    $fakeJob = [pscustomobject]@{ Callback = $Callback; Hung = $hang -contains $Name; Name = $Name; IsCompleted = $false }
    $fakeJob | Add-Member ScriptMethod RequestAbort {
        if ($failAbort) { throw 'fixture abort failure' }
        if ($ignoreAbort -notcontains $this.Name) { $this.Hung = $false; $this.Callback.Invoke($this, $null) }
    }
    $fakeJob | Add-Member ScriptMethod CleanUp {
        # The real CleanUp waits for a job that has not stopped.
        if ($this.Hung -and -not $failAbort) { Write-FixtureCall 'FORBIDDEN CLEANUP'; throw 'FORBIDDEN CLEANUP' }
    }
    if (-not $fakeJob.Hung) { $Callback.Invoke($fakeJob, $null) }
    return $fakeJob
}
$fixtureSession = [pscustomobject]@{}
$fixtureSession | Add-Member ScriptMethod CreateUpdateSearcher {
    $searcher = [pscustomobject]@{ ServerSelection = 0; ServiceID = '' }
    $searcher | Add-Member ScriptMethod BeginSearch {
        param($criteria, $callback, $state)
        [Console]::Error.WriteLine("searched:$($this.ServiceID)")
        if ($this.ServiceID -eq 'broken-id' -and $hang -notcontains 'search:broken-id') { throw 'fixture service failure' }
        return New-FixtureJob $callback "search:$($this.ServiceID)"
    }
    $searcher | Add-Member ScriptMethod EndSearch {
        param($job)
        $id = if ($this.ServiceID) { 'second' } else { 'first' }
        $update = [pscustomobject]@{ Identity = [pscustomobject]@{ UpdateID = $id; RevisionNumber = 1 }; Title = "Title $id"; EulaAccepted = $true }
        return [pscustomobject]@{ ResultCode = 2; Updates = @($update) }
    }
    return $searcher
}
$fixtureSession | Add-Member ScriptMethod CreateUpdateDownloader {
    $downloader = [pscustomobject]@{ Updates = $null }
    $downloader | Add-Member ScriptMethod BeginDownload {
        param($progressCallback, $callback, $state)
        Write-FixtureCall "download:$($this.Updates[0].Identity.UpdateID)"
        return New-FixtureJob $callback "download:$($this.Updates[0].Identity.UpdateID)"
    }
    $downloader | Add-Member ScriptMethod EndDownload {
        param($job)
        $code = if ($failDownload -eq $this.Updates[0].Identity.UpdateID) { 4 } else { 2 }
        return [pscustomobject]@{ ResultCode = $code }
    }
    return $downloader
}
$fixtureSession | Add-Member ScriptMethod CreateUpdateInstaller {
    if ($forbidInstaller) { Write-FixtureCall 'FORBIDDEN INSTALLER'; throw 'FORBIDDEN INSTALLER' }
    $installer = [pscustomobject]@{ Updates = $null }
    $installer | Add-Member ScriptMethod BeginInstall {
        param($progressCallback, $callback, $state)
        Write-FixtureCall "install:$($this.Updates[0].Identity.UpdateID)"
        return New-FixtureJob $callback "install:$($this.Updates[0].Identity.UpdateID)"
    }
    $installer | Add-Member ScriptMethod EndInstall {
        param($job)
        $id = $this.Updates[0].Identity.UpdateID
        if ($awaitCancel -eq $id) { [Console]::Error.WriteLine('awaiting cancellation'); [void]$cancellationEvent.WaitOne(10000) }
        if ($failEnd -eq $id) { throw 'fixture end failure' }
        $install = [pscustomobject]@{ RebootRequired = $true; Id = $id }
        $install | Add-Member ScriptMethod GetUpdateResult {
            param($index)
            if ($failResult -eq $this.Id) { throw 'fixture result failure' }
            if ($emptyResult -eq $this.Id) { return $null }
            if ($failedUpdate -eq $this.Id) { return [pscustomobject]@{ ResultCode = 4; HResult = -2145124318 } }
            return [pscustomobject]@{ ResultCode = 2; HResult = 0 }
        }
        return $install
    }
    return $installer
}
function New-Object {
    param([Parameter(Position=0)][string]$TypeName, [string]$ComObject)
    switch ($ComObject) {
        '' { return Microsoft.PowerShell.Utility\New-Object -TypeName $TypeName }
        'Microsoft.Update.Session' { return $fixtureSession }
        'Microsoft.Update.ServiceManager' { return [pscustomobject]@{ Services = @([pscustomobject]@{ ServiceID = 'broken-id'; Name = 'Broken' }, [pscustomobject]@{ ServiceID = 'extra-id'; Name = 'Extra' }) } }
        'Microsoft.Update.UpdateColl' { return ,([Collections.ArrayList]::new()) }
        default { Write-FixtureCall "FORBIDDEN COM $ComObject"; throw "FORBIDDEN COM $ComObject" }
    }
}
""";

    private sealed class AvailableCapabilities : ISystemCapabilityService
    {
        public Task<SystemCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new SystemCapabilities(true, true, true, true, null));
    }

    private sealed class RecordingRunner : IExternalProcessRunner
    {
        public int ArgumentLength { get; private set; }

        public Task<ExternalProcessResult> RunAsync(string command, IReadOnlyList<string> arguments, CancellationToken cancellationToken,
            IProgress<string>? standardOutputLines = null, TimeSpan? timeout = null, IProgress<string>? standardErrorLines = null)
        {
            ArgumentLength = arguments.Sum(argument => argument.Length + 1);
            return Task.FromResult(new ExternalProcessResult(0, """{"succeeded":false}""", string.Empty));
        }
    }

    private sealed class FixtureRunner(string fixture, string? host = null) : IExternalProcessRunner
    {
        public Action<string>? ErrorLine { get; init; }

        public async Task<ExternalProcessResult> RunAsync(string command, IReadOnlyList<string> arguments, CancellationToken cancellationToken,
            IProgress<string>? standardOutputLines = null, TimeSpan? timeout = null, IProgress<string>? standardErrorLines = null)
        {
            var script = global::System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(arguments[^1]));
            var fixtureArguments = arguments.ToArray();
            fixtureArguments[^1] = Convert.ToBase64String(global::System.Text.Encoding.Unicode.GetBytes(fixture + "\n" + script));
            return await new ProcessExternalProcessRunner().RunAsync(host ?? command, fixtureArguments, cancellationToken, standardOutputLines, timeout,
                new InlineProgress<string>(line =>
                {
                    standardErrorLines?.Report(line);
                    ErrorLine?.Invoke(line);
                }));
        }
    }

    private static PowerShellWindowsUpdateService CreateService() =>
        new(new ProcessExternalProcessRunner(), new UnusedCapabilities());

    private sealed class UnusedCapabilities : ISystemCapabilityService
    {
        public Task<SystemCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The worker fixture must not probe or modify the machine.");
    }

    private static string FixtureScript(string trace, bool complete, bool failEnd) => $$"""
$fixtureJob = [pscustomobject]@{ Trace = '{{trace.Replace("'", "''", StringComparison.Ordinal)}}'; Calls = (New-Object 'Collections.Generic.List[string]') }
$fixtureJob | Add-Member ScriptMethod RequestAbort { $this.Calls.Add('abort') }
$fixtureJob | Add-Member ScriptMethod CleanUp { $this.Calls.Add('cleanup'); [IO.File]::WriteAllText($this.Trace, ($this.Calls -join ',')) }
Invoke-OnlyWingetUpdateJob -Begin {
    param($callback)
    if (${{complete}}) { $callback.Invoke($fixtureJob, $null) }
    [Console]::Error.WriteLine('job-started')
    $fixtureJob
} -End {
    param($value)
    $value.Calls.Add('end')
    if (${{failEnd}}) { throw 'fixture End failure' }
    'completed'
}
""";
}
