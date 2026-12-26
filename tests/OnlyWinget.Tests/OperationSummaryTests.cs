using OnlyWinget.Application.Presentation;
using OnlyWinget.Application.Winget;
using OnlyWinget.Domain.Packages;

namespace OnlyWinget.Tests;

public sealed class OperationSummaryTests
{
    [Fact]
    public void MixedOutcomesAreCountedAndOnlyTheFailedPackagesAreNamed()
    {
        var summary = OperationSummary.Create(
            [
                Result("Present.App", attempts: 0),
                Result("Failed.App", WingetErrorKind.HashMismatch),
                Result("NoUpdate.App", WingetErrorKind.NoUpdates),
                Result("Good.App")
            ], planned: 5)!;

        Assert.Equal(1, summary.Succeeded);
        Assert.Equal(2, summary.Skipped);
        Assert.Equal(["Failed.App"], summary.Failed);
        Assert.Empty(summary.Interrupted);
        Assert.Equal(1, summary.NotStarted);
        Assert.False(summary.IsComplete);
    }

    [Fact]
    public void ACancelledBatchSeparatesTheActivePackageFromThoseNeverStarted()
    {
        var summary = OperationSummary.Create(
            [Result("Good.App"), Result("Active.App", WingetErrorKind.Cancelled), Result("Waiting.App", WingetErrorKind.Cancelled, attempts: 0)],
            planned: 3)!;

        Assert.Equal(1, summary.Succeeded);
        Assert.Equal(["Active.App"], summary.Interrupted);
        Assert.Equal(1, summary.NotStarted);
        Assert.Empty(summary.Failed);
    }

    [Fact]
    public void NothingIsSummarizedWhenNoPackageWasHandled()
    {
        Assert.Null(OperationSummary.Create([], planned: 2));
        Assert.Null(OperationSummary.Create([Result("Waiting.App", WingetErrorKind.Cancelled, attempts: 0)], planned: 2));
    }

    [Fact]
    public void AReinstalledPackageCountsOnceAndSucceedsOnlyWithItsInstall()
    {
        var summary = OperationSummary.Create(
            [
                Result("Done.App", action: PackageAction.Uninstall), Result("Done.App"),
                Result("Broken.App", action: PackageAction.Uninstall), Result("Broken.App", WingetErrorKind.Unknown),
                Result("Removed.App", action: PackageAction.Uninstall),
                Result("Stopped.App", action: PackageAction.Uninstall), Result("Stopped.App", WingetErrorKind.Cancelled, attempts: 0)
            ], planned: 5, finalAction: PackageAction.Install)!;

        Assert.Equal(1, summary.Succeeded);
        Assert.Equal(["Broken.App"], summary.Failed);
        Assert.Equal(["Removed.App", "Stopped.App"], summary.Interrupted);
        Assert.Equal(1, summary.NotStarted);
    }

    [Fact]
    public void TheTextLeavesOutEmptyCounts() =>
        Assert.Equal("Operation_Summary_Succeeded", OperationProgressFormatter.FormatSummary(new OperationSummary(2, 0, [], [], 0), key => key));

    private static OperationExecutionResult Result(string id, WingetErrorKind? error = null, int attempts = 1, PackageAction action = PackageAction.Install) =>
        new(new PackageSelection(new PackageIdentity(id, "winget"), action),
            new WingetCommandResult(error is null ? 0 : 1, string.Empty, string.Empty),
            error is { } kind ? new ClassifiedWingetError(kind, kind.ToString()) : null, attempts);
}
