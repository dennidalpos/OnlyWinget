using System.Runtime.Versioning;
using System.Text.Json;
using OnlyWinget.Application.WindowsUpdate;
using OnlyWinget.Infrastructure.WindowsUpdate;

namespace OnlyWinget.Tests;

public sealed class WindowsUpdateServiceSearchTests
{
    private static readonly WindowsUpdateSearchTarget Primary = new(null);
    private static readonly WindowsUpdateSearchTarget Broken = new("broken-id", "Broken service");
    private static readonly WindowsUpdateSearchTarget Healthy = new("healthy-id");

    // Time moves only when a fake search advances it, so a healthy search can never time out on a slow machine.
    private readonly ManualTime time = new();

    [Fact]
    public void AdditionalServiceLimitMatchesTheTwoMinutesInTheTexts() =>
        Assert.Equal(TimeSpan.FromMinutes(2), WindowsUpdateServiceSearch.AdditionalServiceLimit);

    [Fact]
    public async Task FailedAdditionalServiceKeepsTheOthersAndLeavesAWarning()
    {
        var (found, warnings, ended) = await SearchAsync((target, _) => target == Broken
            ? Task.FromException<string>(new InvalidOperationException("Service failure."))
            : Task.FromResult(target.ServiceId ?? "primary"));

        Assert.True(ended);
        Assert.Equal(["primary", "healthy-id"], found);
        Assert.Equal(new WindowsUpdateServiceWarning("broken-id", "Broken service", WindowsUpdateServiceWarningReason.Failed, "Service failure."),
            Assert.Single(warnings));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdditionalServiceIgnoringTheAbortIsLeftBehind(bool blocksThread)
    {
        using var release = new ManualResetEventSlim();
        try
        {
            var (found, warnings, ended) = await SearchAsync((target, _) =>
            {
                if (target != Broken) return Task.FromResult(target.ServiceId ?? "primary");
                Hang();
                if (!blocksThread) return new TaskCompletionSource<string>().Task;
                release.Wait(CancellationToken.None);
                return Task.FromResult("late");
            });

            Assert.False(ended);
            Assert.Equal(["primary", "healthy-id"], found);
            Assert.Equal(new WindowsUpdateServiceWarning("broken-id", "Broken service", WindowsUpdateServiceWarningReason.TimedOut),
                Assert.Single(warnings));
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task AdditionalServiceHonouringTheAbortIsATimeoutThatHasEnded()
    {
        var (found, warnings, ended) = await SearchAsync(async (target, token) =>
        {
            if (target == Broken)
            {
                time.Advance(WindowsUpdateServiceSearch.AdditionalServiceLimit - TimeSpan.FromSeconds(1));
                Assert.False(token.IsCancellationRequested);
                time.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(Timeout.Infinite, token);
            }

            return target.ServiceId ?? "primary";
        });

        Assert.True(ended);
        Assert.Equal(["primary", "healthy-id"], found);
        Assert.Equal(WindowsUpdateServiceWarningReason.TimedOut, Assert.Single(warnings).Reason);
    }

    [Fact]
    public async Task UncertainNativeStateIsAWarningButTheSearchIsNotConfirmedAsEnded()
    {
        var (found, warnings, ended) = await SearchAsync((target, _) => target == Broken
            ? Task.FromException<string>(new WindowsUpdateComCompletionException("Uncertain.", new InvalidOperationException()))
            : Task.FromResult(target.ServiceId ?? "primary"));

        Assert.False(ended);
        Assert.Equal(2, found.Count);
        Assert.Equal(WindowsUpdateServiceWarningReason.Failed, Assert.Single(warnings).Reason);
    }

    [Fact]
    public async Task PrimaryFailureFailsTheOperation()
    {
        var searches = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SearchAsync((_, _) =>
        {
            searches++;
            return Task.FromException<string>(new InvalidOperationException("Primary failure."));
        }));

        Assert.Equal("Primary failure.", error.Message);
        Assert.Equal(1, searches);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task UserCancellationDuringAnAdditionalSearchIsNotAWarning(bool abortFails, bool ignoresAbort)
    {
        using var cancellation = new CancellationTokenSource();
        var warnings = new List<WindowsUpdateServiceWarning>();
        var task = WindowsUpdateServiceSearch.RunAsync<string>([Primary, Broken], async (target, token) =>
        {
            if (target == Primary) return "primary";
            await cancellation.CancelAsync();
            if (ignoresAbort)
            {
                Hang();
                await new TaskCompletionSource().Task;
            }

            if (abortFails) throw new WindowsUpdateComCompletionException("Uncertain.", new InvalidOperationException());
            token.ThrowIfCancellationRequested();
            return "never";
        }, (_, _) => true, warnings, cancellation.Token, time);

        // Only a search that is known to have stopped is a confirmed cancellation.
        if (abortFails || ignoresAbort) await AssertUncertainAsync(task);
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("search", true)]
    [InlineData("search", false)]
    [InlineData("accept", true)]
    [InlineData("next service", true)]
    [InlineData("end", true)]
    public async Task CancellationAfterAnUncertainSearchIsNotConfirmed(string noticedBy, bool leftBehind)
    {
        using var cancellation = new CancellationTokenSource();
        var warnings = new List<WindowsUpdateServiceWarning>();
        WindowsUpdateSearchTarget[] targets = noticedBy == "next service"
            ? [Primary, Broken, Healthy, new("last-id")]
            : [Primary, Broken, Healthy];
        var task = WindowsUpdateServiceSearch.RunAsync<string>(targets, async (target, token) =>
        {
            if (target == Broken)
            {
                if (!leftBehind) throw new WindowsUpdateComCompletionException("Uncertain.", new InvalidOperationException());
                Hang();
                await new TaskCompletionSource().Task;
            }

            if (target == Healthy && noticedBy == "search")
            {
                await cancellation.CancelAsync();
                token.ThrowIfCancellationRequested();
            }

            Assert.NotEqual("last-id", target.ServiceId);
            return "found";
        }, (target, _) =>
        {
            if (target == Healthy) cancellation.Cancel();
            if (noticedBy == "accept") cancellation.Token.ThrowIfCancellationRequested();
            return true;
        }, warnings, cancellation.Token, time);

        await AssertUncertainAsync(task);
        Assert.Equal("broken-id", Assert.Single(warnings).ServiceId);
    }

    private static async Task AssertUncertainAsync(Task task)
    {
        var error = await Assert.ThrowsAsync<WindowsUpdateComCompletionException>(() => task);
        Assert.Contains("state is uncertain", error.Message);
    }

    [Fact]
    public void WarningsRoundTripThroughTheWorkerJsonAndDefaultToEmpty()
    {
        var type = WindowsUpdateWorkerJson.Default.WindowsUpdateOperationOutcomeWindowsUpdateInstallResult;
        WindowsUpdateServiceWarning[] warnings =
        [
            new("id-1", "Name", WindowsUpdateServiceWarningReason.Failed, "Detail"),
            new("id-2", null, WindowsUpdateServiceWarningReason.TimedOut)
        ];
        var outcome = WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>.Failure(new("Error"), string.Empty) with { Warnings = warnings };

        var copy = JsonSerializer.Deserialize(JsonSerializer.Serialize(outcome, type), type);

        Assert.Equal(warnings, copy!.Warnings);
        Assert.Empty(JsonSerializer.Deserialize("""{"Succeeded":true,"Rows":[],"RawOutput":"","Error":null}""", type)!.Warnings);
        Assert.Empty(JsonSerializer.Deserialize("""{"Succeeded":true,"Rows":[],"RawOutput":"","Error":null,"Warnings":null}""", type)!.Warnings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SupportedOSPlatform("windows")]
    public async Task InstallReportsUpdatesOfAFailedServiceAsNotFoundTogetherWithTheWarning(bool hangs)
    {
        var (error, groups, warnings) = await FindGroupsAsync([Primary, Broken], [Update("a"), Update("b")], (id, matched) =>
        {
            if (id is null) return Task.FromResult(Group("a"));
            // A failed search must not mark the update as found.
            matched.Add("b|1");
            if (hangs) Hang();
            return hangs
                ? new TaskCompletionSource<ComWindowsUpdateService.InstallGroup>().Task
                : Task.FromException<ComWindowsUpdateService.InstallGroup>(new InvalidOperationException("Service failure."));
        });

        Assert.Contains("not found", error?.Message);
        Assert.Single(groups);
        Assert.Equal("broken-id", Assert.Single(warnings).ServiceId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SupportedOSPlatform("windows")]
    public async Task InstallStartsOnlyWhenEverySearchHasEnded(bool hangs)
    {
        var (error, groups, warnings) = await FindGroupsAsync([Primary, Broken, Healthy], [Update("a"), Update("b")], (id, _) =>
        {
            if (id is null) return Task.FromResult(Group("a"));
            if (id == "healthy-id") return Task.FromResult(Group("b"));
            if (!hangs) return Task.FromException<ComWindowsUpdateService.InstallGroup>(new InvalidOperationException("Service failure."));
            Hang();
            return new TaskCompletionSource<ComWindowsUpdateService.InstallGroup>().Task;
        });

        Assert.Equal(2, groups.Count);
        Assert.Single(warnings);
        if (hangs) Assert.Contains("Installation was not started", error?.Message);
        else Assert.Null(error);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task InstallStopsSearchingWhenEverySelectedUpdateIsFound()
    {
        var searches = 0;
        var (error, _, warnings) = await FindGroupsAsync([Primary, Broken], [Update("a")], (_, _) =>
        {
            searches++;
            return Task.FromResult(Group("a"));
        });

        Assert.Null(error);
        Assert.Empty(warnings);
        Assert.Equal(1, searches);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task HideKeepsTheHealthyResultsAndReturnsTheWarning()
    {
        IDictionary<string, object?> update = new System.Dynamic.ExpandoObject();
        update["IsHidden"] = false;

        var outcome = await ComWindowsUpdateManagementService.ChangeHidden([Update("a"), Update("b")], true, [Primary, Broken],
            (id, _, _) => id is null
                ? Task.FromResult(new ComWindowsUpdateManagementService.VisibilityTargets(new object(), [(update, "a", Update("a"))]))
                : Task.FromException<ComWindowsUpdateManagementService.VisibilityTargets>(new InvalidOperationException("Service failure.")),
            CancellationToken.None);

        Assert.Equal(true, update["IsHidden"]);
        Assert.Equal([true, false], outcome.Rows.Select(row => row.Succeeded));
        Assert.Contains("not found", outcome.Rows[1].Message);
        Assert.Equal("broken-id", Assert.Single(outcome.Warnings).ServiceId);
    }

    private void Hang() => time.Advance(WindowsUpdateServiceSearch.AdditionalServiceLimit + WindowsUpdateServiceSearch.AbortGrace);

    private async Task<(List<string> Found, List<WindowsUpdateServiceWarning> Warnings, bool Ended)> SearchAsync(
        Func<WindowsUpdateSearchTarget, CancellationToken, Task<string>> search)
    {
        var found = new List<string>();
        var warnings = new List<WindowsUpdateServiceWarning>();
        var ended = await WindowsUpdateServiceSearch.RunAsync([Primary, Broken, Healthy], search, (_, result) =>
        {
            found.Add(result);
            return true;
        }, warnings, CancellationToken.None, time);
        return (found, warnings, ended);
    }

    [SupportedOSPlatform("windows")]
    private async Task<(WindowsUpdateError? Error, List<ComWindowsUpdateService.InstallGroup> Groups, List<WindowsUpdateServiceWarning> Warnings)> FindGroupsAsync(
        WindowsUpdateSearchTarget[] targets, WindowsUpdateIdentity[] selected,
        Func<string?, HashSet<string>, Task<ComWindowsUpdateService.InstallGroup>> find)
    {
        var groups = new List<ComWindowsUpdateService.InstallGroup>();
        var warnings = new List<WindowsUpdateServiceWarning>();
        var error = await ComWindowsUpdateService.FindInstallGroupsAsync(targets, selected,
            (id, _, matched, _) => find(id, matched), groups, warnings, CancellationToken.None, time);
        return (error, groups, warnings);
    }

    private static WindowsUpdateIdentity Update(string id) => new(id, 1);

    [SupportedOSPlatform("windows")]
    private static ComWindowsUpdateService.InstallGroup Group(string id) => new(new object(), new object(), [(id, Update(id))]);

    private sealed class ManualTime : TimeProvider
    {
        private readonly Lock gate = new();
        private readonly List<ManualTimer> timers = [];
        private TimeSpan now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (gate)
            {
                var timer = new ManualTimer(this, callback, state, now + dueTime);
                timers.Add(timer);
                return timer;
            }
        }

        public void Advance(TimeSpan by)
        {
            ManualTimer[] due;
            lock (gate)
            {
                now += by;
                due = timers.Where(timer => timer.Due <= now).ToArray();
                timers.RemoveAll(due.Contains);
            }

            foreach (var timer in due) timer.Fire();
        }

        private sealed class ManualTimer(ManualTime owner, TimerCallback callback, object? state, TimeSpan due) : ITimer
        {
            public TimeSpan Due => due;
            public void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() { lock (owner.gate) owner.timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
