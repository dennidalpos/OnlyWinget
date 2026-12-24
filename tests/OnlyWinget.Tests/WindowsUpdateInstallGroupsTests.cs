using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using OnlyWinget.Application.System;
using OnlyWinget.Application.WindowsUpdate;
using OnlyWinget.Infrastructure.WindowsUpdate;

namespace OnlyWinget.Tests;

[SupportedOSPlatform("windows")]
public sealed class WindowsUpdateInstallGroupsTests
{
    private const int ClassNotRegistered = unchecked((int)0x80040154);

    public static TheoryData<Exception> LaterFailures => new()
    {
        new COMException("Agent failure.", unchecked((int)0x8024000B)),
        // Must not reach the caller: it would start the PowerShell fallback and install the first group again.
        new COMException("Class not registered.", ClassNotRegistered),
        new WindowsUpdateComCompletionException("Its state is uncertain.", new InvalidOperationException()),
    };

    [Theory]
    [MemberData(nameof(LaterFailures))]
    public async Task ExceptionInALaterGroupKeepsTheRowsAlreadyProcessed(Exception failure)
    {
        var processed = new List<string>();

        var outcome = await RunAsync(["a", "b", "c"], id =>
        {
            processed.Add(id);
            return id == "b" ? throw failure : Installed(id);
        });

        Assert.False(outcome.Succeeded);
        Assert.False(outcome.IsCancelled);
        Assert.Equal("a", Assert.Single(outcome.Rows).Title);
        Assert.Contains("already processed", outcome.Error?.Message);
        Assert.Equal(["a", "b"], processed);
    }

    [Fact]
    public async Task ErrorInALaterGroupKeepsTheRowsAlreadyProcessed()
    {
        var outcome = await RunAsync(["a", "b"], id => id == "a" ? Installed(id) : Failed("Download failed."));

        Assert.Equal("a", Assert.Single(outcome.Rows).Title);
        Assert.StartsWith("Download failed.", outcome.Error?.Message);
    }

    [Fact]
    public async Task FirstGroupFailuresAreLeftToTheCaller()
    {
        var thrown = await Assert.ThrowsAsync<COMException>(() =>
            RunAsync(["a", "b"], _ => throw new COMException("Class not registered.", ClassNotRegistered)));
        Assert.Equal(ClassNotRegistered, thrown.HResult);

        var outcome = await RunAsync(["a", "b"], _ => Failed("Download failed."));
        Assert.Empty(outcome.Rows);
        Assert.Equal("Download failed.", outcome.Error?.Message);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    public async Task CancellationAfterAProcessedGroupKeepsItsRowsAndIsReportedAsCancelled(string cancelledDuring)
    {
        using var cancellation = new CancellationTokenSource();
        var processed = new List<string>();
        var reported = new List<string>();

        // During "a" the group still completes, so the cancellation is noticed before "b" starts.
        var outcome = await RunAsync(["a", "b", "c"], id =>
        {
            processed.Add(id);
            if (id == cancelledDuring) cancellation.Cancel();
            if (id == "b") cancellation.Token.ThrowIfCancellationRequested();
            return Installed(id);
        }, cancellation.Token, reported);

        Assert.True(outcome.IsCancelled);
        Assert.False(outcome.Succeeded);
        Assert.Equal("a", Assert.Single(outcome.Rows).Title);
        Assert.Equal(cancelledDuring == "a" ? ["a"] : ["a", "b"], processed);
        Assert.Equal(["a"], reported);
    }

    [Fact]
    public async Task UncertainStopAfterACancellationKeepsTheRowsButIsNotACancellation()
    {
        using var cancellation = new CancellationTokenSource();

        var outcome = await RunAsync(["a", "b"], id =>
        {
            if (id == "a") return Installed(id);
            cancellation.Cancel();
            throw new WindowsUpdateComCompletionException("Its state is uncertain.", new InvalidOperationException());
        }, cancellation.Token);

        Assert.False(outcome.IsCancelled);
        Assert.Equal("a", Assert.Single(outcome.Rows).Title);
        Assert.Contains("state is uncertain", outcome.Error?.Message);
    }

    [Fact]
    public async Task CancellationWithoutProcessedGroupsReachesTheCaller()
    {
        using var cancellation = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(["a", "b"], _ =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        }, cancellation.Token));
    }

    [Fact]
    public async Task AllGroupsReturnTheirRowsInOrder()
    {
        var outcome = await RunAsync(["a", "b"], Installed);

        Assert.True(outcome.Succeeded);
        Assert.Equal(["a", "b"], outcome.Rows.Select(row => row.Title));
    }

    private static Task<WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>> RunAsync(
        string[] ids, Func<string, WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>> process,
        CancellationToken cancellationToken = default, List<string>? reported = null) =>
        ComWindowsUpdateService.ProcessInstallGroupsAsync(
            [.. ids.Select(id => new ComWindowsUpdateService.InstallGroup(new object(), new object(), [(id, new WindowsUpdateIdentity(id, 1))]))],
            async (group, _) =>
            {
                await Task.Yield();
                return process(group.Items[0].Title);
            },
            "done", null, cancellationToken,
            new InlineProgress<IReadOnlyList<WindowsUpdateInstallResult>>(rows => reported?.AddRange(rows.Select(row => row.Title))));

    private static WindowsUpdateOperationOutcome<WindowsUpdateInstallResult> Installed(string id) =>
        WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>.Success(
            [new WindowsUpdateInstallResult(new WindowsUpdateIdentity(id, 1), id, true, false, "2", "Installed.")], "done");

    private static WindowsUpdateOperationOutcome<WindowsUpdateInstallResult> Failed(string message) =>
        WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>.Failure(new WindowsUpdateError(message), string.Empty);
}
