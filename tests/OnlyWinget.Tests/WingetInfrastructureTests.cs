using System.Runtime.Versioning;
using Microsoft.Extensions.Caching.Memory;
using OnlyWinget.Application.Operations;
using OnlyWinget.Application.Presentation;
using OnlyWinget.Application.System;
using OnlyWinget.Application.Winget;
using OnlyWinget.Application.WindowsUpdate;
using OnlyWinget.Infrastructure.System;
using OnlyWinget.Domain.Packages;
using OnlyWinget.Domain.Presets;
using OnlyWinget.Infrastructure.WindowsUpdate;
using OnlyWinget.Infrastructure.Winget;

namespace OnlyWinget.Tests;

public sealed class WingetInfrastructureTests
{
    [Theory]
    [InlineData(0x8A15000Fu)]
    [InlineData(0x8A150015u)]
    [InlineData(0x80070005u)]
    public async Task InstalledProbeFailuresAreNotReportedAsAbsence(uint code)
    {
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(unchecked((int)code), "", "Probe failed"));
        var resolver = new WingetPackageResolver(runner, new(), new());
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => resolver.CheckInstalledStatusAsync(new("Pkg.A"), CancellationToken.None));
        Assert.Contains($"0x{code:X8}", failure.Message);
        Assert.Contains("Probe failed", failure.Message);
    }

    [Fact]
    public async Task InstalledProbeRecognizesNativeNoMatch()
    {
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(unchecked((int)0x8A150014), "Kein Paket", ""));
        var resolver = new WingetPackageResolver(runner, new(), new());
        Assert.False((await resolver.CheckInstalledStatusAsync(new("Pkg.A"), CancellationToken.None)).IsInstalled);
    }

    [Fact]
    public async Task NameProbeReturnsTheInstalledEntryUnderItsOwnId()
    {
        var output = "Name          Id                            Version\n" +
            "---------------------------------------------------------\n" +
            "Google Chrome ARP\\Machine\\X86\\Google Chrome 159.0.8154.59\n";
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(0, output, ""));
        var resolver = new WingetPackageResolver(runner, new(), new());

        var status = await resolver.FindInstalledByNameAsync("Google Chrome", CancellationToken.None);

        Assert.True(status.IsInstalled);
        Assert.Equal("159.0.8154.59", status.InstalledVersion);
        Assert.Equal("ARP\\Machine\\X86\\Google Chrome", status.InstalledId);
        Assert.Equal(
            ["list", "--name", "Google Chrome", "--exact", "--accept-source-agreements", "--disable-interactivity"],
            Assert.Single(runner.Calls));
    }

    [Theory]
    [InlineData(0x8A150014u, "No installed package found matching input criteria.")]
    [InlineData(0x8A15000Fu, "")]
    [InlineData(0u, "Name               Id                 Version\n---------------------------------------------\nGoogle Chrome Beta Google.Chrome.Beta 160.0\n")]
    public async Task NameProbeReportsAbsenceWithoutAnExactNameMatch(uint code, string output)
    {
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(unchecked((int)code), output, ""));
        var resolver = new WingetPackageResolver(runner, new(), new());

        var status = await resolver.FindInstalledByNameAsync("Google Chrome", CancellationToken.None);

        Assert.False(status.IsInstalled);
        Assert.Null(status.InstalledId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("--source")]
    [InlineData("Name\"; evil")]
    public async Task NameProbeRejectsUnsafeNamesWithoutRunningWinget(string name)
    {
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(0, "", ""));
        var resolver = new WingetPackageResolver(runner, new(), new());

        Assert.False((await resolver.FindInstalledByNameAsync(name, CancellationToken.None)).IsInstalled);
        Assert.Empty(runner.Calls);
    }

    [Theory]
    [InlineData("unreadable success output")]
    [InlineData("Name  Id     Version\n--------------------\nApp   Pkg.A  1\nApp   Pkg.A  2")]
    public async Task InstalledProbeRejectsUnreadableOrAmbiguousSuccess(string output)
    {
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(0, output, ""));
        var resolver = new WingetPackageResolver(runner, new(), new());
        await Assert.ThrowsAsync<InvalidOperationException>(() => resolver.CheckInstalledStatusAsync(new("Pkg.A"), CancellationToken.None));
    }

    [Theory]
    [InlineData(0x8A150002u, WingetErrorKind.Unknown)]
    [InlineData(0x8A150005u, WingetErrorKind.Cancelled)]
    [InlineData(0x8A15000Fu, WingetErrorKind.SourceUnavailable)]
    [InlineData(0x8A150011u, WingetErrorKind.HashMismatch)]
    [InlineData(0x8A150012u, WingetErrorKind.SourceUnavailable)]
    [InlineData(0x8A150014u, WingetErrorKind.NotFound)]
    [InlineData(0x8A150015u, WingetErrorKind.SourceUnavailable)]
    [InlineData(0x8A150016u, WingetErrorKind.Unknown)]
    [InlineData(0x8A150017u, WingetErrorKind.NotFound)]
    [InlineData(0x800704C7u, WingetErrorKind.Cancelled)]
    [InlineData(0x8A15002Bu, WingetErrorKind.NoUpdates)]
    [InlineData(0x8A150045u, WingetErrorKind.SourceUnavailable)]
    [InlineData(0x8A15005Eu, WingetErrorKind.SourceUnavailable)]
    [InlineData(0x8A15006Au, WingetErrorKind.Cancelled)]
    [InlineData(0x8A150077u, WingetErrorKind.Cancelled)]
    [InlineData(0x8A15010Cu, WingetErrorKind.Cancelled)]
    [InlineData(0x8A150114u, WingetErrorKind.CannotUpgrade)]
    [InlineData(0x8A150115u, WingetErrorKind.Unknown)]
    public void NativeReturnCodesMatchMicrosoftDefinitions(uint code, WingetErrorKind expected)
    {
        var result = new WingetErrorClassifier().Classify(new WingetCommandResult(unchecked((int)code), "", "Ausführung fehlgeschlagen"));
        Assert.Equal(expected, result!.Kind);
    }

    [Theory]
    [InlineData(0x8A150002u)]
    [InlineData(0x8A15000Fu)]
    [InlineData(0x8A150012u)]
    [InlineData(0x8A150015u)]
    [InlineData(0x8A150016u)]
    [InlineData(0x8A150011u)]
    [InlineData(0x8A15005Eu)]
    [InlineData(0x8A150115u)]
    public async Task NativeDeterministicFailuresNeverStartAnotherPackageAttempt(uint code)
    {
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(unchecked((int)code), "", "Invalid operation"),
            new WingetCommandResult(0, "Must not be executed", ""));
        var executor = new WingetOperationExecutor(runner, new(), new(), retryDelay: TimeSpan.Zero);
        var plan = new OperationPlanner().CreatePresetPlan(new Preset("Fixture", [new PackageIdentity("Pkg.A")]), PackageAction.Install);
        var summary = await executor.ExecuteAsync(plan, CancellationToken.None, maxRetries: 2);
        Assert.False(summary.Succeeded);
        Assert.Equal(1, Assert.Single(summary.Results).AttemptCount);
        Assert.Single(runner.Calls);
    }

    [Fact]
    public void InvalidArgumentsCannotBeRelabelledByHashOrCancellationText()
    {
        var result = new WingetErrorClassifier().Classify(new WingetCommandResult(unchecked((int)0x8A150002),
            "InstallerHashOverride cancelled", ""));
        Assert.Equal(WingetErrorKind.Unknown, result!.Kind);
    }

    [Theory]
    [InlineData("search", unchecked((int)0x8A15005E), "", "")]
    [InlineData("list", 1, "0x8A15005E", "")]
    [InlineData("upgrade", 1, "", "0x8a15005e")]
    [InlineData("install", 1, "The server certificate did not match", "")]
    [InlineData("source", 1, "", "The server certificate did not match")]
    public async Task CertificateFailurePreservesSourcesAndDoesNotRetry(
        string operation, int exitCode, string output, string error)
    {
        var processRunner = new RecordingExternalProcessRunner(new ExternalProcessResult(exitCode, output, error));
        var runner = new ProcessWingetCommandRunner(processRunner, new WingetProgressParser());
        var progress = new RecordingProgress<WingetProgress>();

        var result = await runner.RunAsync("winget", [operation], CancellationToken.None, progress);

        Assert.False(result.Succeeded);
        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(output, result.StandardOutput);
        Assert.Contains(error, result.StandardError, StringComparison.Ordinal);
        Assert.Contains("source configuration was not changed", result.StandardError, StringComparison.Ordinal);
        Assert.Contains("winget source list", result.StandardError, StringComparison.Ordinal);
        var call = Assert.Single(processRunner.CommandCalls);
        Assert.Equal(new[] { operation }, call.Arguments);
        Assert.Equal(WingetProgressPhase.Failed, progress.Values.Last().Phase);
    }

    [Fact]
    public async Task SuccessfulCommandDoesNotAddCertificateRecoveryDiagnostic()
    {
        var processRunner = new RecordingExternalProcessRunner(new ExternalProcessResult(0, "0x8A15005E", string.Empty));
        var runner = new ProcessWingetCommandRunner(processRunner, new WingetProgressParser());

        var result = await runner.RunAsync("winget", ["search"], CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Empty(result.StandardError);
        Assert.Single(processRunner.CommandCalls);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task CancelledWindowsUpdateOperationsDoNotInvokeComOrFallback()
    {
        var runner = new RecordingExternalProcessRunner();
        var capabilities = new SystemCapabilityService(runner);
        var service = new ComWindowsUpdateService(new PowerShellWindowsUpdateService(runner, capabilities));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ScanAsync(new(), cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.InstallAsync(
            [new WindowsUpdateIdentity("dummy", 1)], new(), cancellation.Token));
        Assert.Empty(runner.CommandCalls);
    }

    [Theory]
    [InlineData(17762, false)]
    [InlineData(17763, true)]
    [InlineData(22000, true)]
    public async Task SystemCapabilityServiceUsesInjectedWindowsBuild(int build, bool supported)
    {
        var runner = new RecordingExternalProcessRunner(
            new ExternalProcessResult(0, "v1.9.0", string.Empty),
            new ExternalProcessResult(0, "7.5.0", string.Empty),
            new ExternalProcessResult(0, "5.1.0", string.Empty),
            new ExternalProcessResult(0, "available", string.Empty));
        var service = new SystemCapabilityService(runner, () => new Version(10, 0, build));

        var capabilities = await service.GetCapabilitiesAsync(CancellationToken.None);

        Assert.Equal(build, capabilities.WindowsBuildNumber);
        Assert.Equal(supported, capabilities.IsSupportedOs);
        Assert.Equal(supported, capabilities.IsWindowsUpdateComAvailable);
        Assert.Equal(supported, runner.CommandCalls.Any(call =>
            call.Arguments.Any(argument => argument.Contains("Microsoft.Update.Session", StringComparison.Ordinal))));
    }

    [Fact]
    public async Task SystemCapabilityServiceChecksRequiredCommandsAndWindowsUpdateCom()
    {
        var runner = new RecordingExternalProcessRunner(
            new ExternalProcessResult(0, "v1.9.0", string.Empty),
            new ExternalProcessResult(0, "5.1.0", string.Empty),
            new ExternalProcessResult(0, "available", string.Empty));
        var availability = new SystemCapabilityService(runner);

        var capabilities = await availability.GetCapabilitiesAsync(CancellationToken.None);

        Assert.True(capabilities.IsWingetAvailable);
        Assert.True(capabilities.IsPowerShellAvailable);
        Assert.True(capabilities.IsWindowsUpdateComAvailable);
        Assert.Equal("v1.9.0", capabilities.WingetVersion);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(Environment.OSVersion.Version.Build, capabilities.WindowsBuildNumber);
        }
        Assert.Contains(runner.CommandCalls, call => call.Command == "winget" && call.Arguments.SequenceEqual(["--version"]));
        Assert.Contains(runner.CommandCalls, call => call.Command == "powershell.exe");
    }

    [Fact]
    public async Task ProcessWingetCommandRunnerKeepsDisableInteractivityOnModernWinget()
    {
        var processRunner = new RecordingExternalProcessRunner(
            new ExternalProcessResult(0, "v1.9.0", string.Empty),
            new ExternalProcessResult(0, "search results", string.Empty));
        var runner = new ProcessWingetCommandRunner(processRunner, new WingetProgressParser());

        await runner.RunAsync("winget", ["search", "git", "--disable-interactivity"], CancellationToken.None);

        Assert.Contains(processRunner.CommandCalls, call =>
            call.Command == "winget" && call.Arguments.Contains("--disable-interactivity"));
    }

    [Fact]
    public async Task ProcessWingetCommandRunnerStripsDisableInteractivityOnOldWinget()
    {
        // Regression test: --disable-interactivity was introduced in winget v1.4. Older versions
        // reject it as an unrecognized argument, so ProcessWingetCommandRunner must detect the
        // installed version (once, cached) and omit the flag rather than let every command fail.
        var processRunner = new RecordingExternalProcessRunner(
            new ExternalProcessResult(0, "v1.2.10271", string.Empty),
            new ExternalProcessResult(0, "search results", string.Empty));
        var runner = new ProcessWingetCommandRunner(processRunner, new WingetProgressParser());

        await runner.RunAsync("winget", ["search", "git", "--disable-interactivity"], CancellationToken.None);

        var searchCall = Assert.Single(processRunner.CommandCalls, call => call.Arguments.Contains("search"));
        Assert.DoesNotContain("--disable-interactivity", searchCall.Arguments);
    }

    [Fact]
    public async Task ProcessWingetCommandRunnerChecksWingetVersionOnlyOnce()
    {
        var processRunner = new RecordingExternalProcessRunner(
            new ExternalProcessResult(0, "v1.2.10271", string.Empty),
            new ExternalProcessResult(0, "ok", string.Empty),
            new ExternalProcessResult(0, "ok", string.Empty));
        var runner = new ProcessWingetCommandRunner(processRunner, new WingetProgressParser());

        await runner.RunAsync("winget", ["search", "git", "--disable-interactivity"], CancellationToken.None);
        await runner.RunAsync("winget", ["list", "--disable-interactivity"], CancellationToken.None);

        Assert.Single(processRunner.CommandCalls, call => call.Arguments.SequenceEqual(["--version"]));
    }

    [Fact]
    public async Task WindowsUpdateServiceReturnsFailureWithoutRunningPowerShellWhenCapabilityIsMissing()
    {
        var runner = new RecordingExternalProcessRunner();
        var service = new PowerShellWindowsUpdateService(
            runner,
            new StubSystemCapabilityService(new SystemCapabilities(true, true, false, false, null)));

        var outcome = await service.ScanAsync(new WindowsUpdateOptions(), CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Contains("PowerShell is not available", outcome.Error?.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task WindowsUpdateOptionsConfigureDriversAndMicrosoftUpdateWithoutSupersededContent()
    {
        var runner = new RecordingExternalProcessRunner(
            new ExternalProcessResult(0, "{\"succeeded\":true,\"rows\":[],\"error\":null}", string.Empty));
        var service = new PowerShellWindowsUpdateService(
            runner,
            new StubSystemCapabilityService(new SystemCapabilities(true, true, true, true, null)));

        var outcome = await service.ScanAsync(
            new WindowsUpdateOptions(false, true, true),
            CancellationToken.None);

        Assert.True(outcome.Succeeded);
        var encoded = Assert.IsAssignableFrom<IReadOnlyList<string>>(runner.LastArguments).Last();
        var script = System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(encoded));
        Assert.Contains("IsInstalled=0 and IsHidden=0", script, StringComparison.Ordinal);
        Assert.Contains("Type=\\u0027Driver\\u0027", script, StringComparison.Ordinal);
        Assert.DoesNotContain("Type=\\u0027Software\\u0027", script, StringComparison.Ordinal);
        Assert.Contains("7971f918-a847-4430-9279-4a52d1efe18d", script, StringComparison.Ordinal);
        Assert.Contains("$serviceManager.Services", script, StringComparison.Ordinal);
        Assert.DoesNotContain("AddService2", script, StringComparison.Ordinal);
        Assert.DoesNotContain("includePotentiallySupersededUpdates", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WindowsUpdateServiceMapsPatchMetadata()
    {
        const string output = """
            {"succeeded":true,"rows":[{"updateId":"update-1","revisionNumber":3,"title":"Security update","description":"Fixes","severity":"Critical","categories":["Security"],"knowledgeBaseArticles":["5000001"],"maxDownloadSize":12345678,"isDownloaded":false,"rebootRequired":true}],"error":null}
            """;
        var runner = new RecordingExternalProcessRunner(
            new ExternalProcessResult(0, output, string.Empty));
        var service = new PowerShellWindowsUpdateService(
            runner,
            new StubSystemCapabilityService(new SystemCapabilities(true, true, true, true, null)));

        var outcome = await service.ScanAsync(new WindowsUpdateOptions(), CancellationToken.None);

        var update = Assert.Single(outcome.Rows);
        Assert.Equal(["5000001"], update.KnowledgeBaseArticles);
        Assert.Equal(12_345_678UL, update.MaxDownloadSize);
        Assert.True(update.RebootRequired);
    }

    [Fact]
    public async Task WindowsUpdateServiceMapsHResultToFriendlyInstallMessage()
    {
        // Regression test: install failures used to surface only the raw "HRESULT 0x..." text
        // (PowerShellWindowsUpdateService.cs). WU_E_* codes must now map to a human-readable message.
        var allUpdatesFailed = unchecked((int)0x80240022); // WU_E_ALL_UPDATES_FAILED
        var output = $$"""
            {"succeeded":true,"rows":[{"updateId":"update-1","revisionNumber":3,"title":"Security update","succeeded":false,"rebootRequired":false,"resultCode":"4","hResult":{{allUpdatesFailed}}}],"error":null}
            """;
        var runner = new RecordingExternalProcessRunner(new ExternalProcessResult(0, output, string.Empty));
        var service = new PowerShellWindowsUpdateService(
            runner,
            new StubSystemCapabilityService(new SystemCapabilities(true, true, true, true, null)));

        var outcome = await service.InstallAsync(
            [new WindowsUpdateIdentity("update-1", 3)],
            new WindowsUpdateOptions(),
            CancellationToken.None);

        var result = Assert.Single(outcome.Rows);
        Assert.False(result.Succeeded);
        Assert.Equal("The operation failed for all the updates. (0x80240022)", result.Message);
    }

    [Fact]
    public void OperationPlannerCreatesPresetPlan()
    {
        var planner = new OperationPlanner();
        var preset = new Preset("Default", [new PackageIdentity("Git.Git", "winget")]);

        var plan = planner.CreatePresetPlan(preset, PackageAction.Install);

        Assert.Equal("Default", plan.Name);
        Assert.True(plan.HasWork);
        Assert.Equal(PackageAction.Install, plan.Selections.Single().Action);
        Assert.Equal("Git.Git", plan.Selections.Single().Package.Id);
    }

    [Fact]
    public void ErrorClassifierDetectsKnownWingetFailures()
    {
        var classifier = new WingetErrorClassifier();

        var notFound = classifier.Classify(new WingetCommandResult(1, string.Empty, "No package found matching input criteria."));
        var notFoundIt = classifier.Classify(new WingetCommandResult(1, "Nessun pacchetto trovato con criteri di input corrispondenti.", string.Empty));
        var noUpdates = classifier.Classify(new WingetCommandResult(1, string.Empty, "No applicable update found."));
        var noUpdatesIt = classifier.Classify(new WingetCommandResult(1, string.Empty, "Non è stato trovato alcun aggiornamento applicabile. Una versione più recente del pacchetto è disponibile in un'origine configurata, ma non si applica al sistema o ai requisiti."));
        var noUpdatesEngMsg = classifier.Classify(new WingetCommandResult(1, string.Empty, "A newer version of the package is available in a configured source, but does not apply to the system or requirements."));
        var noInstalledIt = classifier.Classify(new WingetCommandResult(1, "Non è stato trovato alcun pacchetto installato corrispondente ai criteri di input.", string.Empty));
        var explicitTargetIt = classifier.Classify(new WingetCommandResult(1, "Per i pacchetti seguenti è disponibile un aggiornamento, ma è necessario un targeting esplicito per l'aggiornamento:", string.Empty));
        var cannotUpgradeIt = classifier.Classify(new WingetCommandResult(-1978334956, "Non è possibile aggiornare il pacchetto con WinGet. Utilizzare il metodo fornito dall'autore per aggiornare il pacchetto.", string.Empty));
        var cannotUpgradeEn = classifier.Classify(new WingetCommandResult(1, string.Empty, "Package cannot be upgraded with WinGet. Use provider's method to upgrade package."));
        var hashMismatchIt = classifier.Classify(new WingetCommandResult(unchecked((int)0x8A150011), "L'hash del programma di installazione non corrisponde.\nutilizzo: winget install...", string.Empty));
        var source = classifier.Classify(new WingetCommandResult(1, string.Empty, "Failed when searching source: winget"));

        Assert.Equal(WingetErrorKind.NotFound, notFound?.Kind);
        Assert.Equal(WingetErrorKind.NotFound, notFoundIt?.Kind);
        Assert.Equal(WingetErrorKind.NoUpdates, noUpdates?.Kind);
        Assert.Equal(WingetErrorKind.NoUpdates, noUpdatesIt?.Kind);
        Assert.Equal(WingetErrorKind.NoUpdates, noUpdatesEngMsg?.Kind);
        Assert.Equal(WingetErrorKind.NotFound, noInstalledIt?.Kind);
        Assert.Equal(WingetErrorKind.NoUpdates, explicitTargetIt?.Kind);
        Assert.Equal(WingetErrorKind.CannotUpgrade, cannotUpgradeIt?.Kind);
        Assert.Equal(WingetErrorKind.CannotUpgrade, cannotUpgradeEn?.Kind);
        Assert.Equal(WingetErrorKind.HashMismatch, hashMismatchIt?.Kind);
        Assert.DoesNotContain("utilizzo: winget", hashMismatchIt?.Message ?? string.Empty);
        Assert.False(classifier.IsRetryable(cannotUpgradeIt));
        Assert.False(classifier.IsRetryable(hashMismatchIt));
        Assert.Equal(WingetErrorKind.SourceUnavailable, source?.Kind);
    }

    [Fact]
    public void ErrorClassifierUsesExitCodeWhenMessageTextDoesNotMatchAnyKnownLocale()
    {
        // Exit codes captured live from a real winget v1.29.280 (it-IT) run on 2026-08-19:
        //   `winget search "zzz-definitely-nonexistent-package-xyz-123" --disable-interactivity` -> exit -1978335212 (0x8A150014)
        //   `winget upgrade Famatech.AdvancedIPScanner --disable-interactivity` (already up to date) -> exit -1978335189 (0x8A15002B)
        // The message text below is deliberately in a language none of the existing needles cover, so only
        // the exit code (not the text heuristics) can produce the correct classification.
        var classifier = new WingetErrorClassifier();

        var notFoundByExitCode = classifier.Classify(new WingetCommandResult(-1978335212, string.Empty, "Geen pakket gevonden dat overeenkomt met de invoercriteria."));
        var noUpdatesByExitCode = classifier.Classify(new WingetCommandResult(-1978335189, string.Empty, "Er zijn geen updates gevonden voor dit pakket."));
        var hashMismatchByExitCode = classifier.Classify(new WingetCommandResult(unchecked((int)0x8A150011), string.Empty, "Hash mismatch error in any language"));
        var cancelledByExitCode = classifier.Classify(new WingetCommandResult(unchecked((int)0x8A150005), string.Empty, "Operation cancelled in any language"));
        var errorCancelledByExitCode = classifier.Classify(new WingetCommandResult(unchecked((int)0x800704C7), string.Empty, "UAC prompt dismissed by user"));
        var sourceUnavailableByExitCode = classifier.Classify(new WingetCommandResult(unchecked((int)0x8A15005E), string.Empty, "Source unavailable error"));
        var cannotUpgradeByExitCode = classifier.Classify(new WingetCommandResult(unchecked((int)0x8A150114), string.Empty, "Cannot upgrade generic"));

        Assert.Equal(WingetErrorKind.NotFound, notFoundByExitCode?.Kind);
        Assert.Equal(WingetErrorKind.NoUpdates, noUpdatesByExitCode?.Kind);
        Assert.Equal(WingetErrorKind.HashMismatch, hashMismatchByExitCode?.Kind);
        Assert.Equal(WingetErrorKind.Cancelled, cancelledByExitCode?.Kind);
        Assert.Equal(WingetErrorKind.Cancelled, errorCancelledByExitCode?.Kind);
        Assert.Equal(WingetErrorKind.SourceUnavailable, sourceUnavailableByExitCode?.Kind);
        Assert.Equal(WingetErrorKind.CannotUpgrade, cannotUpgradeByExitCode?.Kind);
    }

    [Fact]
    public void ErrorClassifierExitCodeMatchIsNotOverriddenByUnrelatedTextHeuristics()
    {
        // The NotFound exit code is real (0x8A150014), but the accompanying text happens to also contain
        // "cancelled" - the exit code must win, not the later text heuristic.
        var classifier = new WingetErrorClassifier();

        var result = classifier.Classify(new WingetCommandResult(-1978335212, string.Empty, "Search cancelled: no package found matching input criteria."));

        Assert.Equal(WingetErrorKind.NotFound, result?.Kind);
    }

    [Fact]
    public void ErrorClassifierFallsBackToTextHeuristicsForUnrecognizedExitCodes()
    {
        var classifier = new WingetErrorClassifier();

        var result = classifier.Classify(new WingetCommandResult(1, string.Empty, "No package found matching input criteria."));

        Assert.Equal(WingetErrorKind.NotFound, result?.Kind);
    }

    [Theory]
    [InlineData("\u001b[32mDownloading 42%\u001b[0m", WingetProgressPhase.Downloading, 42, "Downloading 42%")]
    [InlineData("Scaricamento 7%", WingetProgressPhase.Downloading, 7, "Scaricamento 7%")]
    [InlineData("Installation 100%", WingetProgressPhase.Installing, 100, "Installation 100%")]
    [InlineData("Installing 101%", WingetProgressPhase.Installing, null, "Installing 101%")]
    [InlineData("Installing nope%", WingetProgressPhase.Installing, null, "Installing nope%")]
    [InlineData("\rDownloading 42%\r", WingetProgressPhase.Downloading, 42, "Downloading 42%")]
    [InlineData("Téléchargement 12%", WingetProgressPhase.Downloading, 12, "Téléchargement 12%")]
    [InlineData("Herunterladen 9%", WingetProgressPhase.Downloading, 9, "Herunterladen 9%")]
    public void ProgressParserHandlesAnsiLocalizedAndMalformedLines(
        string line,
        WingetProgressPhase expectedPhase,
        int? expectedPercentage,
        string expectedMessage)
    {
        var parsed = Assert.IsType<WingetProgress>(new WingetProgressParser().Parse(line));

        Assert.Equal(expectedPhase, parsed.Phase);
        Assert.Equal(expectedPercentage, parsed.Percentage);
        Assert.Equal(expectedMessage, parsed.Message);
    }

    [Theory]
    [InlineData("##OWU-PROGRESS##Downloading##42", WingetProgressPhase.Downloading, 42)]
    [InlineData("##OWU-PROGRESS##Installing##100", WingetProgressPhase.Installing, 100)]
    [InlineData("##OWU-PROGRESS##Installing##150", WingetProgressPhase.Installing, 100)]
    [InlineData("##OWU-PROGRESS##Downloading##-5", WingetProgressPhase.Downloading, 0)]
    public void WindowsUpdateProgressParserParsesMarkerLines(string line, WingetProgressPhase expectedPhase, int expectedPercent)
    {
        var parsed = WindowsUpdateProgressParser.Parse(line, totalUpdates: 3);

        Assert.NotNull(parsed);
        Assert.Equal(expectedPhase, parsed!.Phase);
        Assert.Equal(expectedPercent, parsed.Percentage);
        Assert.Equal(0, parsed.CompletedPackages);
        Assert.Equal(3, parsed.TotalPackages);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Downloading 42%")]
    [InlineData("##OWU-PROGRESS##Unknown##42")]
    [InlineData("##OWU-PROGRESS##Downloading##nope")]
    [InlineData("##OWU-PROGRESS##Downloading##42##extra")]
    public void WindowsUpdateProgressParserIgnoresNonMarkerOrMalformedLines(string line)
    {
        Assert.Null(WindowsUpdateProgressParser.Parse(line, totalUpdates: 1));
    }

    [Fact]
    public void WindowsUpdateProgressParserStripsMarkerLinesFromDiagnosticText()
    {
        var text = "##OWU-PROGRESS##Downloading##10\r\nActual error message\r\n##OWU-SEARCH-ACTIVE##\r\n##OWU-PROGRESS##Installing##50";

        var cleaned = WindowsUpdateProgressParser.StripMarkerLines(text);

        Assert.Equal("Actual error message", cleaned);
    }

    [Fact]
    public void ProgressParserIgnoresEmptyAndAnsiOnlyLines()
    {
        var parser = new WingetProgressParser();

        Assert.Null(parser.Parse("\r\n"));
        Assert.Null(parser.Parse("\u001b[0m"));
    }

    [Fact]
    public async Task PackageSearchRunsWingetSearchAndMapsRows()
    {
        const string output = """
            Name       Id                 Version Match        Source
            ---------------------------------------------------------
            Git        Git.Git            2.0.0   Moniker: git winget
            PowerToys  Microsoft.PowerToys 1.0.0               winget
            """;
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(0, output, string.Empty));
        var service = new WingetPackageSearchService(runner, new WingetTableParser(), new WingetErrorClassifier());

        var outcome = await service.SearchAsync(new PackageSearchRequest("git", "winget"), CancellationToken.None);

        Assert.Equal(
            ["search", "git", "--count", "1000", "--accept-source-agreements", "--disable-interactivity", "--source", "winget"],
            runner.LastArguments);
        Assert.True(outcome.Succeeded);
        Assert.Equal(2, outcome.Rows.Count);
        Assert.Equal("Git.Git", outcome.Rows[0].Package.Id);
        Assert.Equal("winget", outcome.Rows[0].Package.Source);
    }

    [Fact]
    public async Task PackageSearchUsesRequestedSourceWhenWingetOmitsSourceColumn()
    {
        const string output = """
            Name Id      Version
            --------------------
            Git  Git.Git 2.54.0
            """;
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(0, output, string.Empty));
        var service = new WingetPackageSearchService(runner, new WingetTableParser(), new WingetErrorClassifier());

        var outcome = await service.SearchAsync(new PackageSearchRequest("git", "winget"), CancellationToken.None);

        Assert.Equal("winget", Assert.Single(outcome.Rows).Package.Source);
    }

    [Fact]
    public async Task PackageSearchMapsLocalizedRows()
    {
        const string output = """
            Nome Id      Versione Origine
            ------------------------------
            Git  Git.Git 2.54.0   winget
            """;
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(0, output, string.Empty));
        var service = new WingetPackageSearchService(runner, new WingetTableParser(), new WingetErrorClassifier());

        var outcome = await service.SearchAsync(new PackageSearchRequest("Git.Git"), CancellationToken.None);

        var result = Assert.Single(outcome.Rows);
        Assert.Equal("Git", result.Name);
        Assert.Equal("2.54.0", result.Version);
        Assert.Equal("winget", result.Package.Source);
    }

    [Fact]
    public async Task PackageSearchReturnsStructuredFailure()
    {
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(1, string.Empty, "Failed when searching source: winget"));
        var service = new WingetPackageSearchService(runner, new WingetTableParser(), new WingetErrorClassifier());

        var outcome = await service.SearchAsync(new PackageSearchRequest("git"), CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal(WingetErrorKind.SourceUnavailable, outcome.Error?.Kind);
    }

    [Fact]
    public async Task PackageResolverRunsWingetShowAndMapsDetails()
    {
        const string output = """
            Found Git [Git.Git]
            Version: 2.0.0
            Publisher: The Git Development Community
            Source: winget
            Architecture: x64
            Architecture: arm64
            """;
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(0, output, string.Empty));
        var resolver = new WingetPackageResolver(runner, new WingetTableParser(), new WingetErrorClassifier());

        var resolution = await resolver.ResolveAsync(new PackageIdentity("Git.Git"), CancellationToken.None);

        Assert.Equal(["show", "--id", "Git.Git", "--exact", "--accept-source-agreements", "--disable-interactivity"], runner.LastArguments);
        Assert.True(resolution.IsResolved);
        Assert.Equal("Git", resolution.Name);
        Assert.Equal("2.0.0", resolution.Version);
        Assert.Equal("The Git Development Community", resolution.Publisher);
        Assert.Equal("winget", resolution.Package.Source);
        Assert.Equal(["x64", "arm64"], resolution.Architectures);
        Assert.Null(resolution.Error);
    }

    [Theory]
    [InlineData("Autore", "Google LLC")]
    [InlineData("Editore", "VideoLAN")]
    public async Task PackageResolverMapsLocalizedPublisherFromShowOutput(string publisherLabel, string publisher)
    {
        var output = $"""
            Trovato VLC media player [VideoLAN.VLC]
            Versione: 3.0.23
            {publisherLabel}: {publisher}
            """;
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(0, output, string.Empty));
        var resolver = new WingetPackageResolver(runner, new WingetTableParser(), new WingetErrorClassifier());

        var resolution = await resolver.ResolveAsync(new PackageIdentity("VideoLAN.VLC"), CancellationToken.None);

        Assert.True(resolution.IsResolved);
        Assert.Equal("VLC media player", resolution.Name);
        Assert.Equal("3.0.23", resolution.Version);
        Assert.Equal(publisher, resolution.Publisher);
    }

    [Fact]
    public async Task UpdateLoaderRunsWingetUpgradeAndMapsRows()
    {
        const string output = """
            Name  Id       Version  Available
            ----------------------------------
            Git   Git.Git  2.0.0    2.1.0
            """;
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(0, output, string.Empty));
        var loader = new WingetUpdateLoader(runner, new WingetTableParser(), new WingetErrorClassifier());

        var outcome = await loader.LoadUpdatesAsync("winget", CancellationToken.None);

        Assert.Equal(["upgrade", "--source", "winget", "--accept-source-agreements", "--disable-interactivity"], runner.LastArguments);
        var update = Assert.Single(outcome.Rows);
        Assert.Equal("Git.Git", update.Package.Id);
        Assert.Equal("winget", update.Package.Source);
        Assert.Equal("2.0.0", update.InstalledVersion);
        Assert.Equal("2.1.0", update.AvailableVersion);
    }

    [Fact]
    public async Task UpdateLoaderIgnoresLocalizedMessagesAfterTheTable()
    {
        const string output = """
            Nome      Id                        Versione  Disponibile     Origine
            ---------------------------------------------------------------------
            CCleaner  Piriform.CCleaner.Slim    6.41      6.41.0.11567   winget
            Per i pacchetti seguenti è disponibile un aggiornamento, ma è necessario un targeting esplicito.
            """;
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(0, output, string.Empty));
        var loader = new WingetUpdateLoader(runner, new WingetTableParser(), new WingetErrorClassifier());

        var outcome = await loader.LoadUpdatesAsync("winget", CancellationToken.None);

        var update = Assert.Single(outcome.Rows);
        Assert.Equal("Piriform.CCleaner.Slim", update.Package.Id);
    }

    [Theory]
    [InlineData(0, " \r\n-\r\nNo packages need an update.")]
    [InlineData(0, "Non sono stati trovati aggiornamenti disponibili.")]
    [InlineData(0, "1 package(s) have version numbers that cannot be determined. Use --include-unknown to see all results.")]
    [InlineData(unchecked((int)0x8A150014), "No installed package found matching input criteria.")]
    public async Task UpdateLoaderRecognizesEmptyResults(int exitCode, string output)
    {
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(exitCode, output, string.Empty));
        var loader = new WingetUpdateLoader(runner, new WingetTableParser(), new WingetErrorClassifier());

        var outcome = await loader.LoadUpdatesAsync("winget", CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Empty(outcome.Rows);
    }

    [Fact]
    public async Task UpdateLoaderPreservesNativeNoUpdatesClassification()
    {
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(unchecked((int)0x8A15002B), string.Empty, string.Empty));
        var loader = new WingetUpdateLoader(runner, new WingetTableParser(), new WingetErrorClassifier());

        var outcome = await loader.LoadUpdatesAsync("winget", CancellationToken.None);

        Assert.Equal(WingetErrorKind.NoUpdates, outcome.Error?.Kind);
        Assert.Empty(outcome.Rows);
    }

    [Theory]
    [InlineData("", "", "required columns")]
    [InlineData("-\r/", "", "required columns")]
    [InlineData("Name  Id       Version  Available\n----------------------------------", "", "readable package rows")]
    [InlineData("unrecognized command output", "", "required columns")]
    [InlineData("", "source warning", "required columns")]
    [InlineData("Name  Id       Version\n----------------------\nGit   Git.Git  2.0.0", "", "Available")]
    [InlineData("Name  Id       Version  Available\n----------------------------------\nGit   Git.Git  2.0.0", "", "readable package rows")]
    [InlineData("Name  Id       Version  Available\n----------------------------------\nGit   Git.Git  2.0.0    2.1.0\nTool  App.App  1.0.0", "", "no available version")]
    public async Task UpdateLoaderReportsUnreadableOutput(string output, string error, string diagnostic)
    {
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(0, output, error));
        var loader = new WingetUpdateLoader(runner, new WingetTableParser(), new WingetErrorClassifier());

        var outcome = await loader.LoadUpdatesAsync("winget", CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal(WingetErrorKind.InvalidOutput, outcome.Error?.Kind);
        Assert.Contains(diagnostic, outcome.Error?.Message);
        Assert.Equal(string.IsNullOrEmpty(output) ? error : output, outcome.RawOutput);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("Unreadable output", false)]
    [InlineData("Name   Argument\n----------------", false)]
    [InlineData("There are no sources configured.", true)]
    public async Task SourceListRequiresRowsOrAnExplicitEmptyMessage(string output, bool expectedSuccess)
    {
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(0, output, string.Empty));
        var service = new WingetSourceService(runner, new WingetTableParser(), new WingetErrorClassifier());
        var result = await service.ListSourcesAsync(CancellationToken.None);

        Assert.Equal(expectedSuccess, result.Succeeded);
        Assert.Empty(result.Rows);
        if (!expectedSuccess) Assert.Equal(WingetErrorKind.InvalidOutput, result.Error?.Kind);
    }

    [Fact]
    public async Task ExplicitColumnDoesNotDecideWhichSourcesAreUserAdded()
    {
        const string output = """
            Name        Argument                                Explicit
            ------------------------------------------------------------
            winget-font https://cdn.winget.microsoft.com/fonts  true
            custom      https://example.test                    false
            """;
        var service = new WingetSourceService(new RecordingWingetCommandRunner(new WingetCommandResult(0, output, string.Empty)),
            new WingetTableParser(), new WingetErrorClassifier());

        var result = await service.ListSourcesAsync(CancellationToken.None);
        var rows = result.Rows
            .Select(source => new SourceRow(source.Name, source.Argument, string.Empty, string.Empty, source.IsEnabled))
            .ToDictionary(row => row.Name);

        Assert.True(rows["custom"].CanRemove);
        Assert.False(rows["winget-font"].CanRemove);
    }

    [Fact]
    public async Task SourceServiceRunsSourceCommandsAndMapsLocalizedRows()
    {
        const string output = """
            Nome        Argomento                                     Contenuti espliciti
            -----------------------------------------------------------------------------
            msstore     https://storeedgefd.dsx.mp.microsoft.com/v9.0 false
            winget      https://cdn.winget.microsoft.com/cache        false
            winget-font https://cdn.winget.microsoft.com/fonts        true
            """;
        var runner = new RecordingWingetCommandRunner(
            new WingetCommandResult(0, output, string.Empty),
            new WingetCommandResult(0, "Done", string.Empty),
            new WingetCommandResult(0, "Done", string.Empty),
            new WingetCommandResult(0, "Done", string.Empty),
            new WingetCommandResult(0, "Done", string.Empty));
        var service = new WingetSourceService(runner, new WingetTableParser(), new WingetErrorClassifier());

        var sources = await service.ListSourcesAsync(CancellationToken.None);
        await service.UpdateSourcesAsync(CancellationToken.None);
        await service.AddSourceAsync("custom", "https://example.test", CancellationToken.None);
        await service.RemoveSourceAsync("custom", CancellationToken.None);
        await service.ResetSourcesAsync(CancellationToken.None);

        var source = sources.Rows.Single(source => source.Name == "winget");
        Assert.Equal("winget", source.Name);
        Assert.Equal("https://cdn.winget.microsoft.com/cache", source.Argument);
        Assert.Equal(["source", "reset", "--force"], runner.LastArguments);
        Assert.Contains(runner.Calls, call => call.SequenceEqual(["source", "update"]));
        Assert.Contains(runner.Calls, call => call.SequenceEqual(["source", "add", "--name", "custom", "--arg", "https://example.test", "--accept-source-agreements"]));
        Assert.Contains(runner.Calls, call => call.SequenceEqual(["source", "remove", "--name", "custom"]));
    }

    [Fact]
    public async Task OperationExecutorRunsSelectionsInOrderAndKeepsFailures()
    {
        var runner = new RecordingWingetCommandRunner(
            new WingetCommandResult(0, "installed", string.Empty),
            new WingetCommandResult(1, string.Empty, "No package found matching input criteria."));
        var executor = new WingetOperationExecutor(
            runner,
            new WingetCommandBuilder(),
            new WingetErrorClassifier());
        var plan = new OperationPlanner().CreatePresetPlan(
            new Preset("Default", [new PackageIdentity("Git.Git"), new PackageIdentity("Missing.App")]),
            PackageAction.Install);

        var summary = await executor.ExecuteAsync(plan, CancellationToken.None, continueAfterFailure: true);

        Assert.False(summary.Succeeded);
        Assert.Equal(2, summary.Results.Count);
        Assert.Equal(WingetErrorKind.NotFound, summary.Results[1].Error?.Kind);
        Assert.Equal("Missing.App", summary.Results[1].Selection.Package.Id);
        Assert.Equal(2, runner.Calls.Count);
    }

    [Fact]
    public async Task OperationExecutorStopsAfterFailureByDefault()
    {
        var runner = new RecordingWingetCommandRunner(
            new WingetCommandResult(1, string.Empty, "failure"),
            new WingetCommandResult(0, "installed", string.Empty));
        var plan = new OperationPlanner().CreatePresetPlan(
            new Preset("Default", [new PackageIdentity("Broken.App"), new PackageIdentity("Next.App")]),
            PackageAction.Install);

        var summary = await new WingetOperationExecutor(
                runner,
                new WingetCommandBuilder(),
                new WingetErrorClassifier())
            .ExecuteAsync(plan, CancellationToken.None);

        Assert.Single(summary.Results);
        Assert.Single(runner.Calls);
        Assert.Equal("Broken.App", summary.Results[0].Selection.Package.Id);
    }

    [Fact]
    public void ProgressParserPreservesActivePhaseAcrossPercentageOnlyLines()
    {
        var parser = new WingetProgressParser();

        var p1 = parser.Parse("Downloading https://example.com/app.exe");
        Assert.Equal(WingetProgressPhase.Downloading, p1?.Phase);
        Assert.Null(p1?.Percentage);

        var p2 = parser.Parse("  50%");
        Assert.Equal(WingetProgressPhase.Downloading, p2?.Phase);
        Assert.Equal(50, p2?.Percentage);

        var p3 = parser.Parse("Starting package install...");
        Assert.Equal(WingetProgressPhase.Installing, p3?.Phase);

        var p4 = parser.Parse("  80%");
        Assert.Equal(WingetProgressPhase.Installing, p4?.Phase);
        Assert.Equal(80, p4?.Percentage);
    }

    [Fact]
    public async Task OperationExecutorAggregatesAndThrottlesMultiPackageProgress()
    {
        var runner = new RecordingWingetCommandRunner(
            new WingetCommandResult(0, string.Empty, string.Empty),
            new WingetCommandResult(0, string.Empty, string.Empty));
        runner.ProgressUpdates.AddRange(
        [
            new WingetProgress(WingetProgressPhase.Downloading, 50, null),
            new WingetProgress(WingetProgressPhase.Downloading, 50, null),
            new WingetProgress(WingetProgressPhase.Installing, 100, null)
        ]);
        var progress = new RecordingProgress<OperationProgress>();
        var plan = new OperationPlanner().CreatePresetPlan(
            new Preset("Two", [new PackageIdentity("One.App"), new PackageIdentity("Two.App")]),
            PackageAction.Install);

        await new WingetOperationExecutor(runner, new WingetCommandBuilder(), new WingetErrorClassifier())
            .ExecuteAsync(plan, CancellationToken.None, progress);

        Assert.Equal([25, 50, 75, 100], progress.Values.Select(value => value.Percentage));
        Assert.Equal([50, 100, 50, 100], progress.Values.Select(value => value.PackagePercentage));
    }

    [Fact]
    public async Task OperationExecutorHonorsCancellationBeforeRunningCommands()
    {
        var runner = new RecordingWingetCommandRunner();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var plan = new OperationPlanner().CreatePresetPlan(
            new Preset("Cancelled", [new PackageIdentity("One.App")]),
            PackageAction.Install);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new WingetOperationExecutor(runner, new WingetCommandBuilder(), new WingetErrorClassifier())
                .ExecuteAsync(plan, cancellation.Token));
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task OperationExecutorRetriesTransientFailuresUpToMaxRetries()
    {
        var runner = new RecordingWingetCommandRunner(
            new WingetCommandResult(1, string.Empty, "Transient error opening source"),
            new WingetCommandResult(0, "Successfully installed", string.Empty));
        var executor = new WingetOperationExecutor(
            runner,
            new WingetCommandBuilder(),
            new WingetErrorClassifier(),
            retryDelay: TimeSpan.Zero);
        var plan = new OperationPlanner().CreatePresetPlan(
            new Preset("Default", [new PackageIdentity("Retry.App")]),
            PackageAction.Install);

        var summary = await executor.ExecuteAsync(plan, CancellationToken.None, maxRetries: 2);

        Assert.True(summary.Succeeded);
        Assert.Single(summary.Results);
        Assert.Equal(2, summary.Results[0].AttemptCount);
        Assert.Equal(2, runner.Calls.Count);
    }

    [Fact]
    public async Task OperationExecutorDoesNotRetryNonRetryableErrors()
    {
        var runner = new RecordingWingetCommandRunner(
            new WingetCommandResult(1, string.Empty, "No package found matching input criteria."),
            new WingetCommandResult(0, "installed", string.Empty));
        var executor = new WingetOperationExecutor(
            runner,
            new WingetCommandBuilder(),
            new WingetErrorClassifier());
        var plan = new OperationPlanner().CreatePresetPlan(
            new Preset("Default", [new PackageIdentity("Missing.App")]),
            PackageAction.Install);

        var summary = await executor.ExecuteAsync(plan, CancellationToken.None, maxRetries: 2);

        Assert.False(summary.Succeeded);
        Assert.Single(summary.Results);
        Assert.Equal(1, summary.Results[0].AttemptCount);
        Assert.Single(runner.Calls);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task WingetSearchReusesPopulatedCacheWithoutAnotherCommand()
    {
        const string output = """
            Name Id      Version
            --------------------
            Git  Git.Git 2.0.0
            """;
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(0, output, string.Empty));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var request = new PackageSearchRequest("git", "winget");
        var service = new WingetPackageSearchService(runner, new WingetTableParser(), new WingetErrorClassifier(), cache);
        var cachedOutcome = await service.SearchAsync(request, CancellationToken.None);
        Assert.Equal(new PackageIdentity("Git.Git", "winget"), Assert.Single(cachedOutcome.Rows).Package);

        var outcome = await service.SearchAsync(request, CancellationToken.None);

        Assert.Same(cachedOutcome, outcome);
        Assert.Single(runner.Calls);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task WingetResolverChecksInstalledStatus()
    {
        const string output = """
            Name Id      Version
            --------------------
            Git  Git.Git 2.54.0
            """;
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(0, output, string.Empty));
        var service = new WingetPackageResolver(runner, new WingetTableParser(), new WingetErrorClassifier());

        var status = await service.CheckInstalledStatusAsync(new PackageIdentity("Git.Git"), CancellationToken.None);

        Assert.True(status.IsInstalled);
        Assert.Equal("2.54.0", status.InstalledVersion);
        Assert.Contains(runner.Calls, call => call.Contains("list"));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task WingetResolverResolvesPackagesThroughCli()
    {
        const string showOutput = """
            Found Git [Git.Git]
            Version: 2.54.0
            Publisher: The Git Project
            """;
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(0, showOutput, string.Empty));
        var service = new WingetPackageResolver(runner, new WingetTableParser(), new WingetErrorClassifier());

        var resolution = await service.ResolveAsync(new PackageIdentity("Git.Git"), CancellationToken.None);

        Assert.True(resolution.IsResolved);
        Assert.Equal("Git.Git", resolution.Package.Id);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task WingetSearchUsesRequestedCliSource()
    {
        const string searchOutput = """
            Name Id      Version Source
            ---------------------------
            Git  Git.Git 2.54.0  winget
            """;
        var runner = new RecordingWingetCommandRunner(new WingetCommandResult(0, searchOutput, string.Empty));
        var service = new WingetPackageSearchService(runner, new WingetTableParser(), new WingetErrorClassifier());

        var outcome = await service.SearchAsync(new PackageSearchRequest("git", "winget"), CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Single(outcome.Rows);
        Assert.Equal("Git.Git", outcome.Rows[0].Package.Id);
        Assert.Contains(runner.Calls, call => call.Contains("--source") && call[^1] == "winget");
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task ComWindowsUpdateServiceInstallSkipsComAndDelegatesToFallbackWhenNoUpdatesRequested()
    {
        var runner = new RecordingExternalProcessRunner(
            new ExternalProcessResult(0, """{"succeeded":true,"rows":[],"error":null}""", string.Empty));
        var fallback = new PowerShellWindowsUpdateService(
            runner,
            new StubSystemCapabilityService(new SystemCapabilities(true, true, true, true, null)));
        var service = new ComWindowsUpdateService(fallback);

        var outcome = await service.InstallAsync([], new WindowsUpdateOptions(), CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Empty(outcome.Rows);
        Assert.Single(runner.Calls);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task ComWindowsUpdateServiceInstallThrowsOnNullUpdates()
    {
        var runner = new RecordingExternalProcessRunner();
        var fallback = new PowerShellWindowsUpdateService(
            runner,
            new StubSystemCapabilityService(new SystemCapabilities(true, true, true, true, null)));
        var service = new ComWindowsUpdateService(fallback);

        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            service.InstallAsync(null!, new WindowsUpdateOptions(), CancellationToken.None));
        Assert.Empty(runner.Calls);
    }

    private sealed class RecordingWingetCommandRunner(params WingetCommandResult[] results) : IWingetCommandRunner
    {
        private readonly Queue<WingetCommandResult> results = new(results);

        public List<IReadOnlyList<string>> Calls { get; } = [];

        public List<CommandCall> CommandCalls { get; } = [];

        public string? LastCommand { get; private set; }

        public IReadOnlyList<string>? LastArguments { get; private set; }

        public List<WingetProgress> ProgressUpdates { get; } = [];

        public Task<WingetCommandResult> RunAsync(
            string command,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken,
            IProgress<WingetProgress>? progress = null,
            TimeSpan? timeout = null)
        {
            LastCommand = command;
            LastArguments = arguments.ToArray();
            Calls.Add(LastArguments);
            CommandCalls.Add(new CommandCall(command, LastArguments));
            foreach (var update in ProgressUpdates)
            {
                progress?.Report(update);
            }

            return Task.FromResult(results.Count == 0
                ? new WingetCommandResult(0, string.Empty, string.Empty)
                : results.Dequeue());
        }
    }

    private sealed class RecordingExternalProcessRunner(params ExternalProcessResult[] results) : IExternalProcessRunner
    {
        private readonly Queue<ExternalProcessResult> results = new(results);

        public List<IReadOnlyList<string>> Calls { get; } = [];

        public List<CommandCall> CommandCalls { get; } = [];

        public IReadOnlyList<string>? LastArguments { get; private set; }

        public Task<ExternalProcessResult> RunAsync(
            string command,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken,
            IProgress<string>? standardOutputLines = null,
            TimeSpan? timeout = null,
            IProgress<string>? standardErrorLines = null)
        {
            LastArguments = arguments.ToArray();
            Calls.Add(LastArguments);
            CommandCalls.Add(new CommandCall(command, LastArguments));
            return Task.FromResult(results.Count == 0
                ? new ExternalProcessResult(0, string.Empty, string.Empty)
                : results.Dequeue());
        }
    }

    private sealed record CommandCall(string Command, IReadOnlyList<string> Arguments);

    private sealed class RecordingProgress<T> : IProgress<T>
    {
        public List<T> Values { get; } = [];

        public void Report(T value) => Values.Add(value);
    }

    private sealed class StubSystemCapabilityService(SystemCapabilities capabilities) : ISystemCapabilityService
    {
        public Task<SystemCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken) =>
            Task.FromResult(capabilities);
    }
}
