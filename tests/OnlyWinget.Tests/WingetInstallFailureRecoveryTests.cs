using OnlyWinget.Application.Winget;
using OnlyWinget.Domain.Operations;
using OnlyWinget.Domain.Packages;
using OnlyWinget.Infrastructure.Winget;

namespace OnlyWinget.Tests;

public sealed class WingetInstallFailureRecoveryTests
{
    private const int InvalidArguments = unchecked((int)0x8A150002);

    [Fact]
    public async Task RejectedHashBypassIsDroppedForTheRestOfThePlan()
    {
        var runner = new ScriptedRunner(new WingetCommandResult(InvalidArguments, "needs admin", ""), new WingetCommandResult(0, "ok", ""));
        var executor = new WingetOperationExecutor(runner, new WingetCommandBuilder(), new WingetErrorClassifier(), TimeSpan.Zero);
        var plan = new OperationPlan("test",
        [
            new PackageSelection(new PackageIdentity("Pkg.A", "winget"), PackageAction.Install),
            new PackageSelection(new PackageIdentity("Pkg.B", "winget"), PackageAction.Install)
        ]);

        var summary = await executor.ExecuteAsync(plan, CancellationToken.None, bypassHashValidation: true);

        Assert.True(summary.Succeeded);
        Assert.Equal(3, runner.Calls.Count);
        Assert.Contains("--ignore-security-hash", runner.Calls[0]);
        Assert.DoesNotContain("--ignore-security-hash", runner.Calls[1]);
        Assert.DoesNotContain("--ignore-security-hash", runner.Calls[2]);
    }

    [Theory]
    [InlineData(0x8A15007Du, WingetErrorKind.AdminContextProhibited)]
    [InlineData(0x8A150006u, WingetErrorKind.InstallerFailed)]
    public void NativeInstallFailuresHaveGuidance(uint code, WingetErrorKind kind)
    {
        var error = new WingetErrorClassifier().Classify(new WingetCommandResult(unchecked((int)code), "", ""));

        Assert.Equal(kind, error!.Kind);
        Assert.NotNull(WingetErrorGuidance.For(kind, PackageAction.Install));
    }

    [Fact]
    public async Task EntriesSharingOneVersionCountAsInstalled()
    {
        var runner = new ScriptedRunner(new WingetCommandResult(0,
            "Name  Id     Version\n--------------------\nSDK   Pkg.A  4.6.2\nPack  Pkg.A  4.6.2", ""));
        var resolver = new WingetPackageResolver(runner, new(), new());

        var status = await resolver.CheckInstalledStatusAsync(new("Pkg.A"), CancellationToken.None);

        Assert.True(status.IsInstalled);
        Assert.Equal("4.6.2", status.InstalledVersion);
    }

    [Fact]
    public async Task NoticesBeforeAnEmptyResultAreNotAnInvalidTable()
    {
        var runner = new ScriptedRunner(new WingetCommandResult(0,
            "The source requires that you view the following agreements.\nNo installed package found matching input criteria.", ""));
        var loader = new WingetUpdateLoader(runner, new WingetTableParser(), new WingetErrorClassifier());

        var outcome = await loader.LoadUpdatesAsync("msstore", CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Error?.Message);
        Assert.Empty(outcome.Rows);
    }

    private sealed class ScriptedRunner(params WingetCommandResult[] results) : IWingetCommandRunner
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<WingetCommandResult> RunAsync(string command, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken, IProgress<WingetProgress>? progress = null, TimeSpan? timeout = null)
        {
            Calls.Add(arguments.ToArray());
            return Task.FromResult(results[Math.Min(Calls.Count - 1, results.Length - 1)]);
        }
    }
}
