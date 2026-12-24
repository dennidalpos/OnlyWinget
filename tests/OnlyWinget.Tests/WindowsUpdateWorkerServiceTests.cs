using System.Runtime.Versioning;
using System.Text.Json;
using OnlyWinget.Application.WindowsUpdate;
using OnlyWinget.Infrastructure.System;
using OnlyWinget.Infrastructure.WindowsUpdate;

namespace OnlyWinget.Tests;

/// <summary>Runs the parent side of the worker protocol against a script that stands in for the worker process.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsUpdateWorkerServiceTests
{
    private static readonly WindowsUpdateInstallResult Installed = new(new WindowsUpdateIdentity("first", 1), "Title first", true, true, "2", null);

    public enum Stop { User, Limit }

    [Theory]
    [InlineData(Stop.User)]
    [InlineData(Stop.Limit)]
    public async Task ConfirmedStopKeepsTheRowsAndIsCancelledOnlyForTheUser(Stop stop)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var outcome = await RunAsync(stop, "[void]$abort.WaitOne(20000); [Console]::Out.WriteLine('result:' + $cancelled)");

        Assert.False(outcome.Succeeded);
        Assert.Equal(Installed, Assert.Single(outcome.Rows));
        Assert.Equal(stop == Stop.User, outcome.IsCancelled);
        if (stop == Stop.Limit) Assert.Contains("timed out", outcome.Error?.Message);
    }

    [Theory]
    [InlineData("Start-Sleep 60", "did not finish cancellation")]
    [InlineData("exit 1", "without a usable result")]
    public async Task LostWorkerKeepsTheReportedRowsAndIsUncertain(string afterRows, string expected)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var outcome = await RunAsync(Stop.User, "[void]$abort.WaitOne(20000); " + afterRows);

        Assert.False(outcome.Succeeded);
        Assert.False(outcome.IsCancelled);
        Assert.Equal(Installed, Assert.Single(outcome.Rows));
        Assert.Contains(expected, outcome.Error?.Message);
        Assert.Contains("may still be active", outcome.Error?.Message);
    }

    [Fact]
    public async Task CancellationWithoutRowsIsThrown()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunAsync(Stop.User, "[void]$abort.WaitOne(20000); exit 2", reportRows: false));
    }

    private static async Task<WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>> RunAsync(Stop stop, string script, bool reportRows = true)
    {
        var type = WindowsUpdateWorkerJson.Default.WindowsUpdateOperationOutcomeWindowsUpdateInstallResult;
        var processed = JsonSerializer.Serialize(WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>.Success([Installed], string.Empty), type);
        var cancelled = JsonSerializer.Serialize(WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>.Cancelled([Installed]), type);
        var directory = Directory.CreateTempSubdirectory("OnlyWinget-worker-test-");
        try
        {
            var worker = Path.Combine(directory.FullName, "worker.cmd");
            await File.WriteAllTextAsync(worker, "@powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"%~dp0worker.ps1\" %2\r\n@exit /b %errorlevel%\r\n");
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "worker.ps1"), $"""
                param($EventId)
                $abort = [Threading.EventWaitHandle]::OpenExisting("Local\OnlyWinget-WUA-Worker-$EventId")
                $cancelled = '{cancelled}'
                {(reportRows ? $"[Console]::Out.WriteLine('processed:{processed}')" : string.Empty)}
                $progress = '{"{"}"PackageId":"WindowsUpdate","Phase":0,"Percentage":0,"PackagePercentage":0,"CompletedPackages":0,"TotalPackages":2{"}"}'
                [Console]::Out.WriteLine("progress:$progress")
                {script}
                """);
            using var cancellation = new CancellationTokenSource();
            var service = new WindowsUpdateWorkerService(new ProcessExternalProcessRunner())
            {
                Executable = worker,
                InstallLimit = stop == Stop.Limit ? TimeSpan.FromSeconds(1) : TimeSpan.FromMinutes(1),
                // Only the worker that never stops is waited for in full.
                WorkerGrace = TimeSpan.FromSeconds(script.Contains("Start-Sleep", StringComparison.Ordinal) ? 1 : 15)
            };

            // The progress line follows the rows, so the user cancels only after they were reported.
            return await service.InstallAsync([Installed.Identity, new("second", 1)], new(), cancellation.Token,
                new Application.System.InlineProgress<Application.Winget.OperationProgress>(_ => { if (stop == Stop.User) cancellation.Cancel(); }));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
