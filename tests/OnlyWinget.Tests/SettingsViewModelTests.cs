using OnlyWinget.Features.Settings;
using OnlyWinget.Services;

namespace OnlyWinget.Tests;

public sealed class SettingsViewModelTests
{
    private static readonly AppSettings InUse = new(Language: "it", Theme: "dark", BypassHashValidation: true, WingetRetryCount: 2);

    [Fact]
    public async Task FailedSaveShowsTheSettingsInUse()
    {
        var service = new StubSettingsService(InUse);
        var viewModel = new SettingsViewModel(service) { BypassHashValidation = false, Theme = "light", WingetRetryCount = 0 };
        var reloading = new List<bool>();
        viewModel.PropertyChanged += (_, _) => reloading.Add(viewModel.IsReloading);

        var save = viewModel.SaveAsync(CancellationToken.None);
        service.Fail(0);

        await Assert.ThrowsAsync<IOException>(() => save);
        Assert.True(viewModel.BypassHashValidation);
        Assert.Equal("dark", viewModel.Theme);
        Assert.Equal(2, viewModel.WingetRetryCount);
        // The page must be able to tell this reload from an edit, or it would save again.
        Assert.Equal([true, true, true], reloading);
        Assert.False(viewModel.IsReloading);
    }

    [Fact]
    public async Task EarlierFailureDoesNotUndoALaterSave()
    {
        var service = new StubSettingsService(InUse);
        var viewModel = new SettingsViewModel(service) { Theme = "light" };
        var first = viewModel.SaveAsync(CancellationToken.None);
        viewModel.BypassHashValidation = false;
        var second = viewModel.SaveAsync(CancellationToken.None);

        service.Fail(0);
        await Assert.ThrowsAsync<IOException>(() => first);
        Assert.Equal("light", viewModel.Theme);
        service.Succeed(1);
        await second;

        Assert.Equal(InUse with { Theme = "light", BypassHashValidation = false }, service.Current);
        Assert.Equal("light", viewModel.Theme);
        Assert.False(viewModel.BypassHashValidation);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResetShowsTheSettingsInUse(bool succeeds)
    {
        var service = new StubSettingsService(InUse);
        var viewModel = new SettingsViewModel(service) { Theme = "light" };

        var reset = viewModel.ResetAsync(CancellationToken.None);
        if (succeeds) service.Succeed(0);
        else service.Fail(0);
        var failure = await Record.ExceptionAsync(() => reset);

        Assert.Equal(succeeds, failure is null);
        Assert.Equal(succeeds ? new AppSettings() : InUse, service.Current);
        Assert.Equal(service.Current.Theme, viewModel.Theme);
        Assert.Equal(service.Current.BypassHashValidation, viewModel.BypassHashValidation);
    }

    private sealed class StubSettingsService(AppSettings current) : IAppSettingsService
    {
        private readonly List<(AppSettings Settings, TaskCompletionSource Completion)> saves = [];

        public event EventHandler? Changed;

        public AppSettings Current { get; private set; } = current;

        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken)
        {
            var completion = new TaskCompletionSource();
            saves.Add((settings, completion));
            return completion.Task;
        }

        public Task ResetAsync(CancellationToken cancellationToken) => SaveAsync(new AppSettings(), cancellationToken);

        public void Fail(int index) => saves[index].Completion.SetException(new IOException("The disk is full."));

        public void Succeed(int index)
        {
            Current = saves[index].Settings;
            Changed?.Invoke(this, EventArgs.Empty);
            saves[index].Completion.SetResult();
        }
    }
}
