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
        foreach (var warnings in new[] { scan.Warnings, install.Warnings, failedInstall.Warnings })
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

    [Fact]
    public async Task InstallScriptLeavesRoomForLargeSelections()
    {
        var runner = new RecordingRunner();
        var updates = Enumerable.Range(1, 35).Select(_ => new WindowsUpdateIdentity(Guid.NewGuid().ToString(), 200)).ToArray();

        await new PowerShellWindowsUpdateService(runner, new AvailableCapabilities()).InstallAsync(updates, new(), CancellationToken.None);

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

    // The default service offers 'first', 'extra-id' offers 'second' and 'broken-id' cannot be searched.
    private static async Task<(WindowsUpdateOperationOutcome<WindowsUpdateInstallResult> Result, IReadOnlyList<string> Calls, IReadOnlyList<WingetProgressPhase> Phases)> RunInstallFixtureAsync(
        string host, string setup, WindowsUpdateOptions options)
    {
        var directory = Directory.CreateTempSubdirectory("OnlyWinget-WUA-test-");
        var fixturePath = Path.Combine(directory.FullName, "fixture.ps1");
        try
        {
            // Loaded from a file: the fixture and the install script together exceed the command line limit.
            await File.WriteAllTextAsync(fixturePath, setup + "\n" + InstallFixture);
            var runner = new FixtureRunner($". '{fixturePath.Replace("'", "''", StringComparison.Ordinal)}'", host);
            var phases = new List<WingetProgressPhase>();
            var result = await new PowerShellWindowsUpdateService(runner, new AvailableCapabilities()).InstallAsync(
                [new WindowsUpdateIdentity("first", 1), new WindowsUpdateIdentity("second", 1)], options, CancellationToken.None,
                new InlineProgress<OperationProgress>(progress => phases.Add(progress.Phase)));
            const string prefix = "fixture:";
            var calls = runner.StandardError.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Where(line => line.StartsWith(prefix, StringComparison.Ordinal))
                .Select(line => line[prefix.Length..]).ToArray();
            Assert.DoesNotContain(calls, call => call.StartsWith("FORBIDDEN", StringComparison.Ordinal));
            return (result, calls, phases);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private const string InstallFixture = """
function Write-FixtureCall { param($Call) [Console]::Error.WriteLine("fixture:$Call") }
function New-FixtureJob {
    param($Callback)
    $fakeJob = [pscustomobject]@{}
    $fakeJob | Add-Member ScriptMethod CleanUp { }
    $Callback.Invoke($fakeJob, $null)
    return $fakeJob
}
$fixtureSession = [pscustomobject]@{}
$fixtureSession | Add-Member ScriptMethod CreateUpdateSearcher {
    $searcher = [pscustomobject]@{ ServerSelection = 0; ServiceID = '' }
    $searcher | Add-Member ScriptMethod BeginSearch {
        param($criteria, $callback, $state)
        if ($this.ServiceID -eq 'broken-id') { throw 'fixture service failure' }
        return New-FixtureJob $callback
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
        return New-FixtureJob $callback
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
        return New-FixtureJob $callback
    }
    $installer | Add-Member ScriptMethod EndInstall {
        param($job)
        $id = $this.Updates[0].Identity.UpdateID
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
        'Microsoft.Update.ServiceManager' { return [pscustomobject]@{ Services = @([pscustomobject]@{ ServiceID = 'extra-id'; Name = 'Extra' }, [pscustomobject]@{ ServiceID = 'broken-id'; Name = 'Broken' }) } }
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
        public string StandardError { get; private set; } = string.Empty;

        public async Task<ExternalProcessResult> RunAsync(string command, IReadOnlyList<string> arguments, CancellationToken cancellationToken,
            IProgress<string>? standardOutputLines = null, TimeSpan? timeout = null, IProgress<string>? standardErrorLines = null)
        {
            var script = global::System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(arguments[^1]));
            var fixtureArguments = arguments.ToArray();
            fixtureArguments[^1] = Convert.ToBase64String(global::System.Text.Encoding.Unicode.GetBytes(fixture + "\n" + script));
            var result = await new ProcessExternalProcessRunner().RunAsync(host ?? command, fixtureArguments, cancellationToken, standardOutputLines, timeout, standardErrorLines);
            StandardError = result.StandardError;
            return result;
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
