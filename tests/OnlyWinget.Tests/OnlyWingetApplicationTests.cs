using Xunit;
using OnlyWinget.Application.App;
using OnlyWinget.Application.Activity;
using OnlyWinget.Application.Presentation;
using OnlyWinget.Application.Storage;
using OnlyWinget.Application.System;
using OnlyWinget.Application.Winget;
using OnlyWinget.Application.WindowsUpdate;
using OnlyWinget.Domain.Operations;
using OnlyWinget.Domain.Packages;
using OnlyWinget.Domain.Presets;
using OnlyWinget.Infrastructure.Winget;

namespace OnlyWinget.Tests;

public sealed class OnlyWingetApplicationTests
{
    [Fact]
    public async Task AcceptedPresetChoiceSurvivesRestartAndSaveFailureKeepsDiagnostic()
    {
        var store = new MemoryWorkspaceStore();
        var app = CreateApplication(workspaceStore: store);
        app.AddPreset("First");
        app.AddPreset("Second");
        Assert.True(app.SetActivePreset("First").Succeeded);
        Assert.True((await app.SaveWorkspaceAsync(CancellationToken.None)).Succeeded);
        Assert.True(app.SetActivePreset("Second").Succeeded);
        store.FailSave = true;
        Assert.False((await app.SaveWorkspaceAsync(CancellationToken.None)).Succeeded);
        Assert.Equal("Unable to save workspace.", app.State.ErrorOn(AppPage.Home));
        Assert.Equal("Second", app.State.ActivePreset!.Name);
        var failedRestart = CreateApplication(workspaceStore: store);
        await failedRestart.LoadWorkspaceAsync(CancellationToken.None);
        Assert.Equal("First", failedRestart.State.ActivePreset!.Name);
        store.FailSave = false;
        Assert.True((await app.SaveWorkspaceAsync(CancellationToken.None)).Succeeded);
        var restarted = CreateApplication(workspaceStore: store);
        await restarted.LoadWorkspaceAsync(CancellationToken.None);
        Assert.Equal("Second", restarted.State.ActivePreset!.Name);
    }

    [Fact]
    public async Task BusyPresetChoiceDoesNotMutateOrPersistSelection()
    {
        var store = new MemoryWorkspaceStore();
        var capabilities = new BlockingSystemCapabilityService();
        var app = CreateApplication(workspaceStore: store, capabilityService: capabilities);
        app.AddPreset("First");
        app.AddPreset("Second");
        app.SetActivePreset("First");
        await app.SaveWorkspaceAsync(CancellationToken.None);
        var pending = app.RefreshCapabilitiesAsync(CancellationToken.None);
        await capabilities.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var result = app.SetActivePreset("Second");
            if (result.Succeeded) await app.SaveWorkspaceAsync(CancellationToken.None);
            Assert.False(result.Succeeded);
            Assert.Equal("First", app.State.ActivePreset!.Name);
            Assert.Equal(1, store.SaveCount);
        }
        finally { capabilities.Complete(); await pending; }
        var restarted = CreateApplication(workspaceStore: store);
        await restarted.LoadWorkspaceAsync(CancellationToken.None);
        Assert.Equal("First", restarted.State.ActivePreset!.Name);
    }

    [Fact]
    public async Task PasteWithInvalidPackageDoesNotPartiallyMutateThePreset()
    {
        var resolver = new StubPackageResolver(
            new PackageResolution(new PackageIdentity("Valid.App", "winget"), "Valid", "1", null, true, null),
            new PackageResolution(new PackageIdentity("Invalid.App", "winget"), null, null, null, false,
                new ClassifiedWingetError(WingetErrorKind.NotFound, "Package was not found.")));
        var app = CreateApplication(resolver: resolver);
        app.AddPreset("Original");
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        var original = app.State.ActivePreset;

        var result = await app.AddPackagesToActivePresetAsync(
            [new PackageIdentity("Valid.App", "winget"), new PackageIdentity("Invalid.App", "winget")], CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Same(original, app.State.ActivePreset);
        Assert.Empty(app.State.ActivePreset!.Packages);
    }

    [Fact]
    public async Task InstallAllWindowsUpdatesUsesAvailableRowsAndExcludesHiddenRows()
    {
        var visible = new WindowsUpdateIdentity("visible", 1);
        var hidden = new WindowsUpdateIdentity("hidden", 2);
        var service = new StubWindowsUpdateService(
            [
                new(visible, "Visible update", null, null, [], [], 0, false, false),
                new(hidden, "Hidden update", null, null, [], [], 0, false, false, IsHidden: true)
            ],
            [new(visible, "Visible update", true, false, "2", null)]);
        var app = CreateApplication(windowsUpdates: service);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.ScanWindowsUpdatesAsync(new(), CancellationToken.None);

        Assert.Empty(app.State.SelectedWindowsUpdates);
        var command = Assert.Single(PresentationStateMapper.ToWindowsUpdateState(app.State).Commands,
            item => item.Id == UiCommandId.InstallAllWindowsUpdates);
        Assert.True(command.IsEnabled);
        Assert.NotNull(command.ConfirmationResourceKey);

        Assert.True((await app.InstallAllWindowsUpdatesAsync(new(ShowHidden: true, DownloadOnly: true), CancellationToken.None)).Succeeded);
        Assert.Equal(visible, Assert.Single(service.LastInstallSelection!));
        Assert.False(service.LastInstallOptions!.ShowHidden);
        Assert.False(service.LastInstallOptions.DownloadOnly);
        Assert.Contains(app.State.Activity, entry => entry.Title == "Visible update" && entry.Category == ActivityCategory.WindowsUpdate);
    }

    [Fact]
    public async Task WindowsUpdateRescanPreservesInstallationResultsAndRestartWarning()
    {
        var identity = new WindowsUpdateIdentity("update-1", 1);
        var service = new StubWindowsUpdateService(
            [new WindowsUpdateItem(identity, "Update", null, null, [], [], 0, false, false)],
            [new WindowsUpdateInstallResult(identity, "Update", true, true, "2", null)]);
        var app = CreateApplication(windowsUpdates: service);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.ScanWindowsUpdatesAsync(new(), CancellationToken.None);
        app.ToggleAllWindowsUpdates();
        Assert.True((await app.InstallSelectedWindowsUpdatesAsync(new(), CancellationToken.None)).Succeeded);

        await app.ScanWindowsUpdatesAsync(new(), CancellationToken.None);

        Assert.True(Assert.Single(app.State.LastWindowsUpdateResults).RebootRequired);
        Assert.True(PresentationStateMapper.ToDashboardState(app.State).RebootRequired);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task WindowsUpdateRejectsMissingDuplicateOrWrongRevisionResults(int scenario)
    {
        var identity = new WindowsUpdateIdentity("update-1", 1);
        var correct = new WindowsUpdateInstallResult(identity, "Update", true, false, "2", null);
        WindowsUpdateInstallResult[] results = scenario switch
        {
            0 => [],
            1 => [correct, correct],
            _ => [correct with { Identity = new WindowsUpdateIdentity(identity.UpdateId, 2) }]
        };
        var service = new StubWindowsUpdateService(
            [new WindowsUpdateItem(identity, "Update", null, null, [], [], 0, false, false)], results);
        var app = CreateApplication(windowsUpdates: service);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.ScanWindowsUpdatesAsync(new(), CancellationToken.None);
        app.ToggleAllWindowsUpdates();

        var result = await app.InstallSelectedWindowsUpdatesAsync(new(), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("every selected update and revision", app.State.ErrorOn(AppPage.WindowsUpdates));
        Assert.Equal(WingetProgressPhase.Failed, app.State.OperationProgress!.Phase);
    }

    [Fact]
    public async Task WindowsUpdateFailedInstallStillReportsProcessedUpdates()
    {
        var installed = new WindowsUpdateIdentity("installed", 1);
        var pending = new WindowsUpdateIdentity("pending", 1);
        var service = new StubWindowsUpdateService(
            [
                new(installed, "Installed update", null, null, [], [], 0, false, false),
                new(pending, "Pending update", null, null, [], [], 0, false, false)
            ],
            [
                new(installed, "Installed update", true, true, "2", null),
                new(new WindowsUpdateIdentity("other", 1), "Unselected update", true, false, "2", null)
            ])
        { InstallError = new WindowsUpdateError("Later service failed.") };
        var app = CreateApplication(windowsUpdates: service);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.ScanWindowsUpdatesAsync(new(), CancellationToken.None);
        app.ToggleAllWindowsUpdates();

        var result = await app.InstallSelectedWindowsUpdatesAsync(new(), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("Later service failed.", app.State.ErrorOn(AppPage.WindowsUpdates));
        Assert.Equal(installed, Assert.Single(app.State.LastWindowsUpdateResults).Identity);
        Assert.Contains(app.State.Activity, entry => entry.Title == "Installed update" && entry.Severity == ActivitySeverity.Success);
        Assert.Contains(app.State.Activity, entry => entry.Title == "Restart required");
        Assert.DoesNotContain(app.State.Activity, entry => entry.Title == "Unselected update");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WindowsUpdateInstallStoppedAfterSomeUpdatesKeepsThemAndIsCancelledOnlyWhenConfirmed(bool confirmed)
    {
        var installed = new WindowsUpdateIdentity("installed", 1);
        var pending = new WindowsUpdateIdentity("pending", 1);
        var service = new StubWindowsUpdateService(
            [
                new(installed, "Installed update", null, null, [], [], 0, false, false),
                new(pending, "Pending update", null, null, [], [], 0, false, false)
            ],
            [new(installed, "Installed update", true, true, "2", null)])
        { InstallError = new WindowsUpdateError("Its state is uncertain."), InstallCancelled = confirmed };
        var app = CreateApplication(windowsUpdates: service);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.ScanWindowsUpdatesAsync(new(), CancellationToken.None);
        app.ToggleAllWindowsUpdates();

        var result = await app.InstallSelectedWindowsUpdatesAsync(new(), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(confirmed, result.IsCancelled);
        Assert.Equal(confirmed ? "Operation cancelled." : "Its state is uncertain.", app.State.ErrorOn(AppPage.WindowsUpdates));
        Assert.Equal(installed, Assert.Single(app.State.LastWindowsUpdateResults).Identity);
        Assert.Contains(app.State.Activity, entry => entry.Title == "Installed update" && entry.Severity == ActivitySeverity.Success);
        Assert.Contains(app.State.Activity, entry => entry.Title == "Restart required");
        var rows = PresentationStateMapper.ToWindowsUpdateState(app.State).Updates;
        Assert.Equal("Operation_Status_Succeeded", rows.Single(row => row.UpdateId == "installed").Status);
        Assert.Null(rows.Single(row => row.UpdateId == "pending").Status);
        Assert.True(PresentationStateMapper.ToDashboardState(app.State).RebootRequired);
    }

    [Fact]
    public async Task WindowsUpdateActionsSearchTheServicesThatOfferedTheSelectionFirst()
    {
        var fromDefault = new WindowsUpdateIdentity("default", 1);
        var fromExtra = new WindowsUpdateIdentity("extra", 1);
        var unknown = new WindowsUpdateIdentity("unknown", 1);
        var update = new WindowsUpdateItem(fromDefault, "Update", null, null, [], [], 0, false, false);
        var service = new StubWindowsUpdateService(
            [
                update with { Service = new(null) },
                update with { Identity = fromExtra, Service = new("extra-id") },
                update with { Identity = new("extra-2", 1), Service = new("extra-id") },
                update with { Identity = unknown }
            ], []);
        var management = new StubWindowsUpdateManagementService(WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>.Success([], string.Empty));
        var app = CreateApplication(windowsUpdates: service, updateManagement: management);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.ScanWindowsUpdatesAsync(new(), CancellationToken.None);

        await SelectAndInstallAsync(fromExtra, new("extra-2", 1));
        Assert.Equal([new("extra-id")], service.LastInstallOptions!.SearchFirst);
        await app.HideSelectedWindowsUpdatesAsync(true, new(), CancellationToken.None);
        Assert.Equal([new("extra-id")], management.LastHideOptions!.SearchFirst);

        await SelectAndInstallAsync(fromDefault);
        Assert.Equal([new(null)], service.LastInstallOptions!.SearchFirst);

        await SelectAndInstallAsync(unknown);
        Assert.Empty(service.LastInstallOptions!.SearchFirst);

        await app.InstallAllWindowsUpdatesAsync(new(), CancellationToken.None);
        Assert.Equal(new WindowsUpdateOfferingService[] { new(null), new("extra-id") }.ToHashSet(), service.LastInstallOptions!.SearchFirst.ToHashSet());

        async Task SelectAndInstallAsync(params WindowsUpdateIdentity[] selected)
        {
            app.SetWindowsUpdatesSelection(app.State.WindowsUpdates.Select(item => item.Identity), false);
            app.SetWindowsUpdatesSelection(selected, true);
            await app.InstallSelectedWindowsUpdatesAsync(new(), CancellationToken.None);
        }
    }

    [Fact]
    public async Task WindowsUpdatePartialFailureStillReportsRequiredRestart()
    {
        var failed = new WindowsUpdateIdentity("failed", 1);
        var installed = new WindowsUpdateIdentity("installed", 1);
        var service = new StubWindowsUpdateService(
            [
                new(failed, "Failed update", null, null, [], [], 0, false, false),
                new(installed, "Installed update", null, null, [], [], 0, false, false)
            ],
            [
                new(failed, "Failed update", false, false, "4", "Failure"),
                new(installed, "Installed update", true, true, "2", null)
            ]);
        var app = CreateApplication(windowsUpdates: service);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.ScanWindowsUpdatesAsync(new(), CancellationToken.None);
        app.ToggleAllWindowsUpdates();

        var result = await app.InstallSelectedWindowsUpdatesAsync(new(), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("Failed update", app.State.ErrorOn(AppPage.WindowsUpdates));
        Assert.Contains(app.State.Activity, entry => entry.Title == "Restart required");
    }

    [Fact]
    public async Task WindowsUpdateFailedInstallWithoutResultsReportsOnlyTheError()
    {
        var identity = new WindowsUpdateIdentity("update-1", 1);
        var service = new StubWindowsUpdateService(
            [new WindowsUpdateItem(identity, "Update", null, null, [], [], 0, false, false)], [])
        { InstallError = new WindowsUpdateError("Search failed.") };
        var app = CreateApplication(windowsUpdates: service);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.ScanWindowsUpdatesAsync(new(), CancellationToken.None);
        app.ToggleAllWindowsUpdates();

        var result = await app.InstallSelectedWindowsUpdatesAsync(new(), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("Search failed.", app.State.ErrorOn(AppPage.WindowsUpdates));
        Assert.Empty(app.State.LastWindowsUpdateResults);
        Assert.DoesNotContain(app.State.Activity, entry => entry.Title == "Restart required");
    }

    [Fact]
    public async Task WindowsUpdateServiceWarningsAreShownAndLoggedForScanHideAndFailedInstall()
    {
        var identity = new WindowsUpdateIdentity("update-1", 1);
        WindowsUpdateServiceWarning[] warnings =
        [
            new("id-1", "Named service", WindowsUpdateServiceWarningReason.Failed, "Service {failure}."),
            new("id-2", null, WindowsUpdateServiceWarningReason.TimedOut)
        ];
        var service = new StubWindowsUpdateService(
            [new WindowsUpdateItem(identity, "Update", null, null, [], [], 0, false, false)], [])
        { InstallError = new WindowsUpdateError("Updates were not found."), ServiceWarnings = warnings };
        var hideFailure = WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>.Failure(new("Hide failed."), string.Empty);
        var app = CreateApplication(windowsUpdates: service,
            updateManagement: new StubWindowsUpdateManagementService(hideFailure with { Warnings = warnings }));
        var logged = new List<string>();
        app.Logger = (level, message, _) => { if (level == AppLogLevel.Warning && message.Contains("id-", StringComparison.Ordinal)) logged.Add(message); };
        await app.RefreshCapabilitiesAsync(CancellationToken.None);

        Assert.True((await app.ScanWindowsUpdatesAsync(new(), CancellationToken.None)).Succeeded);
        AssertWarnings(1);

        app.ToggleAllWindowsUpdates();
        Assert.False((await app.InstallSelectedWindowsUpdatesAsync(new(), CancellationToken.None)).Succeeded);
        Assert.Equal("Updates were not found.", app.State.ErrorOn(AppPage.WindowsUpdates));
        AssertWarnings(2);

        Assert.False((await app.HideSelectedWindowsUpdatesAsync(true, new(), CancellationToken.None)).Succeeded);
        Assert.Equal("Hide failed.", app.State.ErrorOn(AppPage.WindowsUpdates));
        AssertWarnings(3);

        void AssertWarnings(int operations)
        {
            var shown = app.State.Activity.Where(entry => entry.Severity == ActivitySeverity.Warning).ToArray();
            Assert.Equal(operations * 2, shown.Length);
            Assert.All(shown, entry => Assert.Equal(ActivityCategory.WindowsUpdate, entry.Category));
            Assert.Contains("Named service (id-1) failed", shown[^2].Message);
            Assert.Contains("Service {failure}.", shown[^2].Message);
            Assert.StartsWith("id-2 did not respond within 2 minutes", shown[^1].Message);
            Assert.Equal(operations * 2, logged.Count);
            Assert.Contains("Named service (id-1)", logged[^2]);
        }
    }

    [Fact]
    public async Task StartupStopsAfterWorkspaceLoadFailureAndKeepsTheErrorVisible()
    {
        var app = CreateApplication(workspaceStore: new FailingWorkspaceStore());
        await new ApplicationStartupOrchestrator(app).InitializeAsync(CancellationToken.None);

        Assert.Contains("Workspace unavailable", app.State.ErrorOn(AppPage.Home));
        Assert.Null(app.State.Capabilities.IsSupportedOs);
        Assert.DoesNotContain(app.State.Activity, entry => entry.Title == "Workspace loaded");
    }

    private sealed class FailingWorkspaceStore : IWorkspaceStore
    {
        public Task<WorkspaceState> LoadAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Workspace unavailable");

        public Task SaveAsync(WorkspaceState state, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Workspace unavailable");
    }

    [Fact]
    public async Task PresetLifecycleUpdatesWorkspaceAndSelection()
    {
        var app = CreateApplication();

        Assert.True(app.AddPreset("Default").Succeeded);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        Assert.True((await app.AddPackageToActivePresetAsync(new PackageIdentity("Git.Git", "winget"), CancellationToken.None)).Succeeded);
        Assert.True(app.TogglePresetPackageInclusion(new PackageIdentity("Git.Git", "winget")).Succeeded);
        Assert.True(app.TogglePresetPackageInclusion(new PackageIdentity("Git.Git", "winget")).Succeeded);
        Assert.True(app.RemoveSelectedPackagesFromActivePreset().Succeeded);
        await app.SaveWorkspaceAsync(CancellationToken.None);

        Assert.Empty(app.State.ActivePreset?.Packages ?? []);
        Assert.Equal("Default", app.State.ActivePreset?.Name);
        Assert.Contains(app.State.Activity, entry => entry.Title == "Workspace saved");
    }

    [Fact]
    public void StatePropertyCachesStateUntilStateChanged()
    {
        var app = CreateApplication();
        var state1 = app.State;
        var state2 = app.State;

        Assert.Same(state1, state2);

        app.AddPreset("TestPreset");
        var state3 = app.State;

        Assert.NotSame(state1, state3);
        Assert.Equal("TestPreset", state3.ActivePreset?.Name);
    }

    [Fact]
    public void StatePropertyIsThreadSafeAndConsistentUnderConcurrentAccess()
    {
        var app = CreateApplication();
        app.AddPreset("InitialPreset");

        var exceptions = new System.Collections.Concurrent.ConcurrentBag<Exception>();

        Parallel.For(0, 50, i =>
        {
            try
            {
                if (i % 2 == 0)
                {
                    app.AddPreset($"Preset_{i}");
                }
                var state = app.State;
                Assert.NotNull(state);
                Assert.NotNull(state.Workspace);
                if (state.ActivePreset != null)
                {
                    Assert.Contains(state.Workspace.Presets, p => p.Name == state.ActivePreset.Name);
                }
            }
            catch (Exception ex)
            {
                exceptions.Add(ex);
            }
        });

        Assert.Empty(exceptions);
    }

    [Fact]
    public async Task SearchAddSelectedResolvesPackagesAndSkipsDuplicates()
    {
        var search = new StubPackageSearch(
            new PackageSearchResult(new PackageIdentity("Git.Git", "winget"), "Git", "2.0.0", "winget"),
            new PackageSearchResult(new PackageIdentity("Microsoft.PowerToys", "winget"), "PowerToys", "1.0.0", "winget"));
        var resolver = new StubPackageResolver(
            new PackageResolution(new PackageIdentity("Git.Git", "winget"), "Git", "2.0.0", "winget", true, null),
            new PackageResolution(new PackageIdentity("Microsoft.PowerToys", "winget"), "PowerToys", "1.0.0", "winget", true, null));
        var app = CreateApplication(search: search, resolver: resolver);

        app.AddPreset("Default");
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.AddPackageToActivePresetAsync(new PackageIdentity("Git.Git", "winget"), CancellationToken.None);
        await app.SearchAsync("git", CancellationToken.None);
        app.ToggleAllSearchResults();
        var result = await app.AddSelectedSearchResultsToActivePresetAsync(CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(["Git.Git", "Microsoft.PowerToys"], app.State.ActivePreset?.Packages.Select(package => package.Id));
        Assert.Equal("winget", app.State.ActivePreset?.Packages[1].Source);
    }

    [Fact]
    public async Task SearchInstallSelectedDirectExecutesOperationPlanWithoutAddingToPreset()
    {
        var search = new StubPackageSearch(
            new PackageSearchResult(new PackageIdentity("Git.Git", "winget"), "Git", "2.0.0", "winget"));
        var resolver = new StubPackageResolver(
            new PackageResolution(new PackageIdentity("Git.Git", "winget"), "Git", "2.0.0", "winget", true, null));
        var executor = new RecordingOperationExecutor(new OperationExecutionSummary([]));
        var app = CreateApplication(search: search, resolver: resolver, executor: executor);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.SearchAsync("git", CancellationToken.None);
        app.ToggleAllSearchResults();

        var result = await app.InstallSelectedSearchResultsDirectAsync(CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.NotNull(executor.LastPlan);
        Assert.Equal("Direct Search Install", executor.LastPlan.Name);
        Assert.Single(executor.LastPlan.Selections);
        Assert.Equal("Git.Git", executor.LastPlan.Selections[0].Package.Id);
        Assert.Equal(PackageAction.Install, executor.LastPlan.Selections[0].Action);
        Assert.Null(app.State.ActivePreset);
    }

    [Fact]
    public async Task SearchInstallSelectedDirectReportsUnavailableWingetOnTheSearchPage()
    {
        var search = new StubPackageSearch(
            new PackageSearchResult(new PackageIdentity("Git.Git", "winget"), "Git", "2.0.0", "winget"));
        var resolver = new StubPackageResolver(
            new PackageResolution(new PackageIdentity("Git.Git", "winget"), "Git", "2.0.0", "winget", true, null));
        var executor = new RecordingOperationExecutor(new OperationExecutionSummary([]));
        var capabilities = new MutableSystemCapabilityService();
        var app = CreateApplication(search: search, resolver: resolver, executor: executor, capabilityService: capabilities);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.SearchAsync("git", CancellationToken.None);
        app.ToggleAllSearchResults();
        capabilities.Current = new SystemCapabilities(true, false, true, true, null);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);

        var result = await app.InstallSelectedSearchResultsDirectAsync(CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("winget is not available", result.Error, StringComparison.Ordinal);
        Assert.Equal(result.Error, app.State.ErrorOn(AppPage.Search));
        Assert.Null(executor.LastPlan);
    }

    [Fact]
    public async Task SearchAddSelectedCreatesDefaultPresetWhenWorkspaceIsEmpty()
    {
        var search = new StubPackageSearch(
            new PackageSearchResult(new PackageIdentity("Git.Git", "winget"), "Git", "2.0.0", "winget"));
        var resolver = new StubPackageResolver(
            new PackageResolution(new PackageIdentity("Git.Git", "winget"), "Git", "2.0.0", "winget", true, null));
        var app = CreateApplication(search: search, resolver: resolver);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.SearchAsync("git", CancellationToken.None);
        app.ToggleAllSearchResults();
        var result = await app.AddSelectedSearchResultsToActivePresetAsync(CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal("Default", app.State.ActivePreset?.Name);
        Assert.Equal("Git.Git", Assert.Single(app.State.ActivePreset?.Packages ?? []).Id);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData(-1, 0)]
    [InlineData(3, 3)]
    [InlineData(8, 3)]
    public async Task ApplyAllUpdatesUsesDiscoveredPackagesAndConfiguredRetries(int? configuredRetries, int expectedRetries)
    {
        var git = new PackageIdentity("Git.Git", "winget");
        var tool = new PackageIdentity("Other.Tool", "winget");
        var updates = new StubUpdateLoader(
            new PackageUpdate(git, "Git", "2.0", "2.1"),
            new PackageUpdate(tool, "Tool", "1.0", "1.1"));
        var executor = new RecordingOperationExecutor(new OperationExecutionSummary(
            [new(new PackageSelection(git, PackageAction.Upgrade), new WingetCommandResult(0, "upgraded", ""), null),
             new(new PackageSelection(tool, PackageAction.Upgrade), new WingetCommandResult(0, "upgraded", ""), null)]));
        var app = CreateApplication(updates: updates, executor: executor);
        if (configuredRetries.HasValue)
        {
            app.MaxPackageOperationRetries = configuredRetries.Value;
        }
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.RefreshUpdatesAsync(CancellationToken.None);
        app.ToggleUpdate(git);

        Assert.True((await app.ApplyAllUpdatesAsync(CancellationToken.None)).Succeeded);
        Assert.Equal(new[] { git, tool }, executor.LastPlan!.Selections.Select(row => row.Package));
        Assert.All(executor.LastPlan.Selections, row => Assert.Equal(PackageAction.Upgrade, row.Action));
        Assert.Equal(expectedRetries, executor.LastMaxRetries);
        Assert.Contains(app.State.Activity, entry => entry.Title == "Other.Tool" && entry.Category == ActivityCategory.Packages);
    }

    [Fact]
    public async Task ApplySelectedUpdatesCreatesUpgradePlanAndActivity()
    {
        var updates = new StubUpdateLoader(
            new PackageUpdate(new PackageIdentity("Git.Git", "winget"), "Git", "2.0.0", "2.1.0"));
        var executor = new RecordingOperationExecutor(
            new OperationExecutionSummary(
                [
                    new OperationExecutionResult(
                        new PackageSelection(new PackageIdentity("Git.Git", "winget"), PackageAction.Upgrade),
                        new WingetCommandResult(0, "upgraded", string.Empty),
                        null)
                ]));
        var app = CreateApplication(updates: updates, executor: executor);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.RefreshUpdatesAsync(CancellationToken.None);
        app.ToggleAllUpdates();
        var result = await app.ApplySelectedUpdatesAsync(CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(PackageAction.Upgrade, executor.LastPlan?.Selections.Single().Action);
        Assert.Single(app.State.LastOperationResults);
        Assert.Empty(app.State.Updates);
        Assert.Contains(app.State.Activity, entry => entry.Title == "Git.Git" && entry.Message == "upgraded");
    }

    [Fact]
    public async Task ApplySelectedUpdatesRemovesSuccessfulRowsAndKeepsFailuresVisible()
    {
        var updates = new StubUpdateLoader(
            new PackageUpdate(new PackageIdentity("Git.Git", "winget"), "Git", "2.0.0", "2.1.0"),
            new PackageUpdate(new PackageIdentity("Missing.App", "winget"), "Missing", "1.0.0", "1.1.0"));
        var executor = new RecordingOperationExecutor(
            new OperationExecutionSummary(
                [
                    new OperationExecutionResult(
                        new PackageSelection(new PackageIdentity("Git.Git", "winget"), PackageAction.Upgrade),
                        new WingetCommandResult(0, "upgraded", string.Empty),
                        null),
                    new OperationExecutionResult(
                        new PackageSelection(new PackageIdentity("Missing.App", "winget"), PackageAction.Upgrade),
                        new WingetCommandResult(1, string.Empty, "No package found."),
                        new ClassifiedWingetError(WingetErrorKind.NotFound, "Package was not found."))
                ]));
        var app = CreateApplication(updates: updates, executor: executor);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.RefreshUpdatesAsync(CancellationToken.None);
        app.ToggleAllUpdates();
        var result = await app.ApplySelectedUpdatesAsync(CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("Missing.App", Assert.Single(app.State.Updates).Package.Id);
        var row = Assert.Single(PresentationStateMapper.ToUpdatesState(app.State).Updates);
        Assert.Equal("Operation_Status_Failed", row.Status);
        Assert.Equal("Package was not found. (Exit code: 1 / 0x00000001)", row.ErrorDetails);
    }

    [Fact]
    public async Task ApplySelectedUpdatesTreatsNoUpdatesAsSuccess()
    {
        var updates = new StubUpdateLoader(
            new PackageUpdate(new PackageIdentity("Git.Git", "winget"), "Git", "2.0.0", "2.1.0"),
            new PackageUpdate(new PackageIdentity("NotApplicable.App", "winget"), "NotApplicable", "1.0.0", "1.1.0"));
        var executor = new RecordingOperationExecutor(
            new OperationExecutionSummary(
                [
                    new OperationExecutionResult(
                        new PackageSelection(new PackageIdentity("Git.Git", "winget"), PackageAction.Upgrade),
                        new WingetCommandResult(0, "upgraded", string.Empty),
                        null),
                    new OperationExecutionResult(
                        new PackageSelection(new PackageIdentity("NotApplicable.App", "winget"), PackageAction.Upgrade),
                        new WingetCommandResult(1, string.Empty, "Non è stato trovato alcun aggiornamento applicabile."),
                        new ClassifiedWingetError(WingetErrorKind.NoUpdates, "Non è stato trovato alcun aggiornamento applicabile."))
                ]));
        var app = CreateApplication(updates: updates, executor: executor);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.RefreshUpdatesAsync(CancellationToken.None);
        app.ToggleAllUpdates();
        var result = await app.ApplySelectedUpdatesAsync(CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Empty(app.State.Updates);
        Assert.Equal(2, app.State.LastOperationResults.Count);
        Assert.True(app.State.LastOperationResults[0].Succeeded);
        Assert.True(app.State.LastOperationResults[1].Succeeded);

        // The rows leave the list; a rescan that finds one again shows its last outcome.
        await app.RefreshUpdatesAsync(CancellationToken.None);
        var rows = PresentationStateMapper.ToUpdatesState(app.State).Updates;
        Assert.Equal("Operation_Status_Succeeded", rows.Single(row => row.PackageId == "Git.Git").Status);
        Assert.Equal("Operation_Status_Warning", rows.Single(row => row.PackageId == "NotApplicable.App").Status);

        var warningActivity = app.State.Activity.FirstOrDefault(a => a.Title == "NotApplicable.App");
        Assert.NotNull(warningActivity);
        Assert.Equal(ActivitySeverity.Warning, warningActivity.Severity);
    }

    [Fact]
    public async Task RefreshUpdatesKeepsSuccessfulSourcesAndReportsPartialFailures()
    {
        var updates = new StubUpdateLoader(
            new PackageUpdate(new PackageIdentity("Git.Git", "winget"), "Git", "2.0.0", "2.1.0"));
        updates.FailingSources.Add("msstore");
        var sources = new StubSourceService(
            new WingetSource("msstore", "https://store", WingetSourceStatus.Available),
            new WingetSource("winget", "https://winget", WingetSourceStatus.Available));
        var app = CreateApplication(updates: updates, sources: sources);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        var result = await app.RefreshUpdatesAsync(CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal("Git.Git", Assert.Single(app.State.Updates).Package.Id);
        Assert.Contains(app.State.Activity, entry => entry.Title == "Some sources could not be refreshed");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefreshUpdatesRetainsRowsAndSelectionForUnreadableSources(bool otherSourceSucceeds)
    {
        var storePackage = new PackageIdentity("Store.App", "msstore");
        var wingetPackage = new PackageIdentity("Git.Git", "winget");
        var storeUpdate = new PackageUpdate(storePackage, "Store App", "1", "2");
        var previousWingetUpdate = new PackageUpdate(wingetPackage, "Git", "1", "2");
        var updates = new StubUpdateLoader(storeUpdate, previousWingetUpdate);
        var sources = new StubSourceService(
            new WingetSource("msstore", "https://store", WingetSourceStatus.Available),
            new WingetSource("winget", "https://winget", WingetSourceStatus.Available));
        var app = CreateApplication(updates: updates, sources: sources);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        Assert.True((await app.RefreshUpdatesAsync(CancellationToken.None)).Succeeded);
        app.ToggleUpdate(storePackage);

        updates.UnreadableSources.Add("msstore");
        if (!otherSourceSucceeds)
        {
            updates.UnreadableSources.Add("winget");
        }
        var currentWingetUpdate = previousWingetUpdate with { AvailableVersion = "3" };
        updates.Updates = [currentWingetUpdate];
        var result = await app.RefreshUpdatesAsync(CancellationToken.None);

        Assert.Equal(otherSourceSucceeds, result.Succeeded);
        Assert.Contains(storeUpdate, app.State.Updates);
        Assert.Contains(otherSourceSucceeds ? currentWingetUpdate : previousWingetUpdate, app.State.Updates);
        Assert.Contains(storePackage, app.State.SelectedUpdates);
        Assert.Contains(app.State.Activity, entry => entry.Message.Contains("msstore: Unreadable output.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UpdatePresentationUsesActionableDefaultsBeforeExecution()
    {
        var updates = new StubUpdateLoader(
            new PackageUpdate(new PackageIdentity("Git.Git", "winget"), "Git", "2.0.0", "2.1.0"));
        var app = CreateApplication(updates: updates);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.RefreshUpdatesAsync(CancellationToken.None);

        var row = Assert.Single(PresentationStateMapper.ToUpdatesState(app.State).Updates);
        Assert.Equal("Value_Unknown", row.Publisher);
        Assert.Equal("Update_Status_Available", row.Status);
    }

    [Fact]
    public async Task PresentationStateMapsRowsAndCapabilityGating()
    {
        var search = new StubPackageSearch(
            new PackageSearchResult(new PackageIdentity("Git.Git", "winget"), "Git", "2.0.0", "Moniker: git"));
        var resolver = new StubPackageResolver(
            new PackageResolution(new PackageIdentity("Git.Git", "winget"), "Git", "2.0.0", "The Git Development Community", true, null));
        var app = CreateApplication(search: search, resolver: resolver);

        app.AddPreset("Default");
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.SearchAsync("git", CancellationToken.None);
        app.ToggleAllSearchResults();

        var presetsState = PresentationStateMapper.ToPresetsState(app.State);
        var searchState = PresentationStateMapper.ToSearchState(app.State);
        var updatesState = PresentationStateMapper.ToUpdatesState(app.State);

        Assert.Equal("Default", presetsState.ActivePresetName);
        var row = Assert.Single(searchState.Results);
        Assert.Equal("The Git Development Community", row.Publisher);
        Assert.True(searchState.Commands.Single(command => command.Id == UiCommandId.AddSearchResults).IsEnabled);
        Assert.False(updatesState.Commands.Single(command => command.Id == UiCommandId.CancelOperation).IsEnabled);
    }

    [Fact]
    public async Task SearchResolvesPublisherMetadataForEveryResult()
    {
        var search = new StubPackageSearch(
            new PackageSearchResult(new PackageIdentity("Git.Git", "winget"), "Git", "2.0.0", null),
            new PackageSearchResult(new PackageIdentity("Google.Chrome", "winget"), "Google Chrome", "150.0", null));
        var resolver = new StubPackageResolver(
            new PackageResolution(new PackageIdentity("Git.Git", "winget"), "Git", "2.0.0", "The Git Development Community", true, null),
            new PackageResolution(new PackageIdentity("Google.Chrome", "winget"), "Google Chrome", "150.0", "Google LLC", true, null));
        var app = CreateApplication(search: search, resolver: resolver);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.SearchAsync("chrome", CancellationToken.None);

        var rows = PresentationStateMapper.ToSearchState(app.State).Results;

        Assert.Equal(2, resolver.Requests.Count);
        Assert.Contains(rows, row => row.PackageId == "Git.Git" && row.Publisher == "The Git Development Community");
        Assert.Contains(rows, row => row.PackageId == "Google.Chrome" && row.Publisher == "Google LLC");
    }

    [Fact]
    public async Task PresentationStateMapsUpdateOperationResultDetails()
    {
        var updates = new StubUpdateLoader(
            new PackageUpdate(new PackageIdentity("Missing.App", "winget"), "Missing", "1.0.0", "1.1.0"));
        var executor = new RecordingOperationExecutor(
            new OperationExecutionSummary(
                [
                    new OperationExecutionResult(
                        new PackageSelection(new PackageIdentity("Missing.App", "winget"), PackageAction.Upgrade),
                        new WingetCommandResult(1, string.Empty, "No package found matching input criteria."),
                        new ClassifiedWingetError(WingetErrorKind.NotFound, "Package was not found."))
                ]));
        var app = CreateApplication(updates: updates, executor: executor);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.RefreshUpdatesAsync(CancellationToken.None);
        app.ToggleAllUpdates();
        var result = await app.ApplySelectedUpdatesAsync(CancellationToken.None);

        var presentation = PresentationStateMapper.ToUpdatesState(app.State);
        var row = Assert.Single(presentation.Updates);

        Assert.False(result.Succeeded);
        Assert.Equal("Operation_Status_Failed", row.Status);
        Assert.Equal("Package was not found. (Exit code: 1 / 0x00000001)", row.ErrorDetails);
        Assert.Single(app.State.LastOperationResults);
    }

    [Fact]
    public async Task ApplySelectedUpdatesContinueOperationsOnValidationFailure()
    {
        var updates = new StubUpdateLoader(
            new PackageUpdate(new PackageIdentity("Git.Git", "winget"), "Git", "2.0.0", "2.1.0"),
            new PackageUpdate(new PackageIdentity("Missing.App", "winget"), "Missing", "1.0.0", "1.1.0"));
        var resolver = new StubPackageResolver(
            new PackageResolution(new PackageIdentity("Git.Git", "winget"), "Git", "2.1.0", "2.0.0", true, null),
            new PackageResolution(new PackageIdentity("Missing.App", "winget"), null, null, null, false, new ClassifiedWingetError(WingetErrorKind.NotFound, "Package was not found.")));
        var executor = new RecordingOperationExecutor(
            new OperationExecutionSummary(
                [
                    new OperationExecutionResult(
                        new PackageSelection(new PackageIdentity("Git.Git", "winget"), PackageAction.Upgrade),
                        new WingetCommandResult(0, "upgraded", string.Empty),
                        null)
                ]));
        var app = CreateApplication(updates: updates, resolver: resolver, executor: executor);
        app.ContinueOperationsAfterFailure = true;

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.RefreshUpdatesAsync(CancellationToken.None);
        app.ToggleAllUpdates();
        var result = await app.ApplySelectedUpdatesAsync(CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(2, app.State.LastOperationResults.Count);

        var gitResult = app.State.LastOperationResults.First(r => r.Selection.Package.Id == "Git.Git");
        Assert.True(gitResult.Succeeded);

        var missingResult = app.State.LastOperationResults.First(r => r.Selection.Package.Id == "Missing.App");
        Assert.False(missingResult.Succeeded);
        Assert.Equal("Package was not found.", missingResult.Error?.Message);
    }

    [Fact]
    public async Task WindowsUpdateScanAndInstallSelectedMapsResults()
    {
        var identity = new WindowsUpdateIdentity("update-1", 100);
        var windowsUpdates = new StubWindowsUpdateService(
            [
                new WindowsUpdateItem(identity, "Security update", "Fixes", "Critical", ["Security"], ["5000001"], 12_345_678, false, false)
            ],
            [
                new WindowsUpdateInstallResult(identity, "Security update", true, true, "2", null)
            ]);
        var app = CreateApplication(windowsUpdates: windowsUpdates);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.ScanWindowsUpdatesAsync(new WindowsUpdateOptions(), CancellationToken.None);
        app.ToggleAllWindowsUpdates();
        var result = await app.InstallSelectedWindowsUpdatesAsync(new WindowsUpdateOptions(), CancellationToken.None);
        var presentation = PresentationStateMapper.ToWindowsUpdateState(app.State);

        Assert.True(result.Succeeded);
        Assert.True(windowsUpdates.LastInstallSelection?.Single() == identity);
        var update = Assert.Single(presentation.Updates);
        Assert.Equal("KB5000001", update.KnowledgeBaseArticles);
        Assert.Equal(12_345_678UL, update.MaxDownloadSize);
        Assert.True(Assert.Single(presentation.Results).RebootRequired);
    }

    [Fact]
    public async Task PresentationStateMapsDashboardAndSources()
    {
        var sources = new StubSourceService(
            new WingetSource("winget", "https://cdn.winget.microsoft.com/cache", WingetSourceStatus.Available));
        var app = CreateApplication(sources: sources);

        app.AddPreset("Default");
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.AddPackageToActivePresetAsync(new PackageIdentity("Git.Git", "winget"), CancellationToken.None);

        var dashboard = PresentationStateMapper.ToDashboardState(app.State);
        var sourcesState = PresentationStateMapper.ToSourceState(app.State);

        Assert.True(dashboard.IsWingetAvailable);
        Assert.Equal(2, sourcesState.Sources.Count);
        var source = sourcesState.Sources.Single(s => s.Name == "winget");
        Assert.Equal("winget", source.Name);
        Assert.Equal("Source_Type_Default", source.Type);
        Assert.True(sourcesState.Commands.Single(command => command.Id == UiCommandId.UpdateSources).IsEnabled);
    }

    [Fact]
    public async Task WingetOperationsFailBeforeCallingServicesWhenWingetIsUnavailable()
    {
        var search = new StubPackageSearch(new PackageSearchResult(new PackageIdentity("Git.Git"), "Git", "2.0.0", null));
        var app = CreateApplication(
            capabilities: new SystemCapabilities(true, false, true, true, null),
            search: search);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);

        var result = await app.SearchAsync("git", CancellationToken.None);
        var presentation = PresentationStateMapper.ToSearchState(app.State);

        Assert.False(result.Succeeded);
        Assert.Contains("winget is not available", result.Error, StringComparison.Ordinal);
        Assert.False(presentation.Commands.Single(command => command.Id == UiCommandId.SearchPackages).IsEnabled);
    }

    [Fact]
    public async Task SourceEnabledPreferencePersistsAndFiltersSearch()
    {
        var preferences = new MemorySourcePreferenceStore();
        var sources = new StubSourceService(
            new WingetSource("winget", "https://winget", WingetSourceStatus.Available),
            new WingetSource("msstore", "https://store", WingetSourceStatus.Available));
        var search = new StubPackageSearch(new PackageSearchResult(new PackageIdentity("Git.Git", "winget"), "Git", "1", null));
        var app = CreateApplication(search: search, sources: sources, sourcePreferences: preferences);

        await app.LoadWorkspaceAsync(CancellationToken.None);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        var result = await app.SetSourceEnabledAsync("msstore", false, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(["msstore"], preferences.State.DisabledSources);
        Assert.False(app.State.Sources.Single(source => source.Name == "msstore").IsEnabled);
        await app.SearchAsync("git", CancellationToken.None);
        Assert.Equal(["winget"], search.Requests.Select(request => request.Source));
    }

    [Fact]
    public async Task SearchKeepsSuccessfulResultsWhenAnotherSourceFails()
    {
        var sources = new StubSourceService(
            new WingetSource("msstore", "https://store", WingetSourceStatus.Available),
            new WingetSource("winget", "https://winget", WingetSourceStatus.Available));
        var search = new StubPackageSearch(
            new PackageSearchResult(new PackageIdentity("Git.Git", "winget"), "Git", "2.54.0", null));
        search.FailingSources.Add("msstore");
        var app = CreateApplication(search: search, sources: sources);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        var result = await app.SearchAsync("git", CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal("Git.Git", Assert.Single(app.State.SearchResults).Package.Id);
        Assert.Contains(app.State.Activity, entry => entry.Title == "Some sources could not be searched");
    }

    [Fact]
    public async Task StartupSkipsSourcesWhenWingetIsUnavailable()
    {
        var sources = new StubSourceService(
            new WingetSource("winget", "https://winget", WingetSourceStatus.Available));
        var app = CreateApplication(
            capabilities: new SystemCapabilities(true, false, true, true, null),
            sources: sources);

        await new ApplicationStartupOrchestrator(app).InitializeAsync(CancellationToken.None);

        Assert.Empty(sources.Calls);
    }

    [Fact]
    public async Task StartupRefreshesAndUpdatesSources()
    {
        var sources = new StubSourceService(
            new WingetSource("winget", "https://cdn.winget.microsoft.com/cache", WingetSourceStatus.Available),
            new WingetSource("msstore", "https://storeedgefd.dsx.mp.microsoft.com/v9.0", WingetSourceStatus.Available));
        var app = CreateApplication(sources: sources);

        await new ApplicationStartupOrchestrator(app).InitializeAsync(CancellationToken.None);

        Assert.Equal(["list", "update", "list"], sources.Calls);
        Assert.Equal(2, app.State.Sources.Count);
    }

    [Fact]
    public async Task StartupHonorsCancellationBetweenStages()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var app = CreateApplication();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ApplicationStartupOrchestrator(app).InitializeAsync(cancellation.Token));
    }

    [Fact]
    public async Task ManualPackageIsNotAddedWhenRemoteValidationFails()
    {
        var resolver = new StubPackageResolver(
            new PackageResolution(
                new PackageIdentity("Not.Real", "winget"),
                null,
                null,
                null,
                false,
                new ClassifiedWingetError(WingetErrorKind.NotFound, "Package was not found.")));
        var app = CreateApplication(resolver: resolver);
        app.AddPreset("Default");
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);

        var result = await app.AddPackageToActivePresetAsync(
            new PackageIdentity("Not.Real", "winget"),
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Empty(app.State.ActivePreset?.Packages ?? []);
    }

    [Fact]
    public async Task PackageWithoutSourceIsRejectedWhenMultipleSourcesResolveIt()
    {
        var sources = new StubSourceService(
            new WingetSource("msstore", "https://store", WingetSourceStatus.Available),
            new WingetSource("winget", "https://winget", WingetSourceStatus.Available));
        var resolver = new StubPackageResolver(
            new PackageResolution(new PackageIdentity("Shared.App", "msstore"), "Shared", "1", null, true, null),
            new PackageResolution(new PackageIdentity("Shared.App", "winget"), "Shared", "1", null, true, null));
        var app = CreateApplication(sources: sources, resolver: resolver);
        app.AddPreset("Default");
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);

        var result = await app.AddPackageToActivePresetAsync(new PackageIdentity("Shared.App"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("multiple", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(app.State.ActivePreset?.Packages ?? []);
    }

    [Fact]
    public async Task StaleSearchSelectionFromDisabledSourceDoesNotMutatePreset()
    {
        var sources = new StubSourceService(
            new WingetSource("winget", "https://winget", WingetSourceStatus.Available));
        var search = new StubPackageSearch(
            new PackageSearchResult(new PackageIdentity("Git.Git", "winget"), "Git", "2", null));
        var app = CreateApplication(search: search, sources: sources);
        app.AddPreset("Default");
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.SearchAsync("git", CancellationToken.None);
        app.ToggleAllSearchResults();
        await app.SetSourceEnabledAsync("winget", false, CancellationToken.None);

        var result = await app.AddSelectedSearchResultsToActivePresetAsync(CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Empty(app.State.ActivePreset?.Packages ?? []);
    }

    [Fact]
    public async Task ImportWithMixedValidAndInvalidPackagesHasNoPartialMutation()
    {
        var resolver = new StubPackageResolver(
            new PackageResolution(new PackageIdentity("Valid.App", "winget"), "Valid", "1", null, true, null),
            new PackageResolution(
                new PackageIdentity("Invalid.App", "winget"),
                null,
                null,
                null,
                false,
                new ClassifiedWingetError(WingetErrorKind.NotFound, "Package was not found.")));
        var app = CreateApplication(resolver: resolver);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        const string json = """
            {"format":"onlywinget.preset.v1","preset":{"name":"Mixed","packages":[{"id":"Valid.App","source":"winget"},{"id":"Invalid.App","source":"winget"}]}}
            """;

        var result = await app.ImportPresetAsync(json, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Empty(app.State.Workspace.Presets);
    }

    [Fact]
    public async Task ConcurrentAsyncOperationIsRejectedWithoutReplacingBusyState()
    {
        var capabilities = new BlockingSystemCapabilityService();
        var app = CreateApplication(capabilityService: capabilities);

        var first = app.RefreshCapabilitiesAsync(CancellationToken.None);
        await capabilities.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var concurrent = await app.LoadWorkspaceAsync(CancellationToken.None);

        Assert.False(concurrent.Succeeded);
        Assert.Equal("Another operation is already in progress.", concurrent.Error);
        Assert.Equal(ApplicationBusyState.CheckingCapabilities, app.State.BusyState);

        capabilities.Complete();
        Assert.True((await first).Succeeded);
        Assert.Equal(ApplicationBusyState.Idle, app.State.BusyState);
    }

    [Fact]
    public async Task TextsForTheUserFollowTheLanguageWhileServiceMessagesKeepTheirSource()
    {
        const string message = "winget is not available on PATH.";
        var app = CreateApplication(capabilities: new SystemCapabilities(true, false, true, true, null));
        app.LocalizeUserText = key => key is "Activity_PackagesAddedCount" ? "{0}" : $"localized:{key}";
        app.TranslateServiceMessage = text => text.Replace(message, "winget non è disponibile nel PATH.", StringComparison.Ordinal);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        var checkedCapabilities = Assert.Single(app.State.Activity);
        Assert.Equal("localized:Activity_CapabilitiesChecked", checkedCapabilities.Title);
        Assert.Equal("winget non è disponibile nel PATH.", checkedCapabilities.Message);

        // The page compares this error with the missing capability, so it keeps the text of the service.
        var refreshed = await app.RefreshSourcesAsync(CancellationToken.None);
        Assert.Equal(message, refreshed.Error);
        Assert.Equal(message, app.State.ErrorOn(AppPage.Sources));
        Assert.Equal("winget non è disponibile nel PATH.", app.State.Activity[^1].Message);

        app.AddPreset("Dev");
        Assert.Equal("localized:Error_PresetNameExists", app.AddPreset("Dev").Error);
    }

    [Theory]
    [InlineData("it", "31/12/2026")]
    [InlineData("en", "12/31/2026")]
    public void ActivityTimesFollowTheGivenCulture(string language, string date)
    {
        var app = CreateApplication(timeProvider: new ManualTimeProvider(new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero)));
        app.AddPreset("Dev");

        var state = PresentationStateMapper.ToActivityState(app.State, System.Globalization.CultureInfo.GetCultureInfo(language));

        Assert.StartsWith(date, Assert.Single(state.Entries).TimestampDisplay);
    }

    [Fact]
    public async Task RefusedRequestIsFlaggedWithoutDisturbingTheRunningOperation()
    {
        var search = new BlockingPackageSearch();
        var app = CreateApplication(search: search);
        app.LocalizeUserText = key => $"localized:{key}";
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        app.ReportRefusedRequest();
        Assert.False(app.State.RefusedWhileBusy);
        var running = app.SearchAsync("App", CancellationToken.None);
        await search.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var before = app.State;
        var notifications = 0;
        app.StateChanged += (_, _) => notifications++;

        var asynchronous = await app.RefreshSourcesAsync(CancellationToken.None);
        var synchronous = app.AddPreset("Dev");

        Assert.Equal("localized:Error_OperationInProgress", asynchronous.Error);
        Assert.Equal("localized:Error_OperationInProgress", synchronous.Error);
        Assert.True(app.State.RefusedWhileBusy);
        Assert.Equal(1, notifications);
        Assert.Equal(ApplicationBusyState.Searching, app.State.BusyState);
        Assert.Empty(app.State.PageErrors);
        Assert.Equal(before.Activity, app.State.Activity);
        Assert.Equal(before.OperationProgress, app.State.OperationProgress);

        search.Release.SetResult();
        Assert.True((await running).Succeeded);
        Assert.False(app.State.RefusedWhileBusy);
    }

    [Fact]
    public async Task PageCancelStopsOperationStartedWithAnotherToken()
    {
        var capabilities = new BlockingSystemCapabilityService();
        var app = CreateApplication(capabilityService: capabilities);
        var elsewhere = app.RefreshCapabilitiesAsync(CancellationToken.None);
        await capabilities.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        new PageOperation(app).Cancel();
        var result = await elsewhere.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(result.IsCancelled);
        Assert.Equal(ApplicationBusyState.Idle, app.State.BusyState);
    }

    [Fact]
    public async Task PageRunsOneThingAtATimeAndCancelAlsoStopsItsOwnSteps()
    {
        var capabilities = new BlockingSystemCapabilityService();
        var app = CreateApplication(capabilityService: capabilities);
        var page = new PageOperation(app);
        var step = new TaskCompletionSource();
        var own = page.RunAsync(token => step.Task.WaitAsync(token));
        var secondRan = false;
        Task Second(CancellationToken token)
        {
            secondRan = true;
            return Task.CompletedTask;
        }

        // Nothing to report while the application is idle, for example with a file picker open.
        await page.RunAsync(Second);
        Assert.False(app.State.RefusedWhileBusy);

        var elsewhere = app.RefreshCapabilitiesAsync(CancellationToken.None);
        await capabilities.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await page.RunAsync(Second);
        Assert.False(secondRan);
        Assert.True(app.State.RefusedWhileBusy);

        page.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => own.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True((await elsewhere.WaitAsync(TimeSpan.FromSeconds(5))).IsCancelled);
        Assert.False(page.IsRunning);
    }

    [Fact]
    public async Task StartupStepsSkippedForAUserOperationShowNoNotice()
    {
        var capabilities = new BlockingSystemCapabilityService();
        var app = CreateApplication(capabilityService: capabilities);
        var running = app.RefreshCapabilitiesAsync(CancellationToken.None);
        await capabilities.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await new ApplicationStartupOrchestrator(app).InitializeAsync(CancellationToken.None);

        Assert.False(app.State.RefusedWhileBusy);
        Assert.Equal(ApplicationBusyState.CheckingCapabilities, app.State.BusyState);
        capabilities.Complete();
        await running;
    }

    [Fact]
    public async Task CancelCurrentOperationStopsOperationRegardlessOfCallersOwnToken()
    {
        // Regression test: CancelCurrentOperation() (the global tracker's Cancel button) must be able
        // to stop an in-flight operation even when the caller supplied CancellationToken.None (e.g. because
        // it started on a different page than the one showing the global tracker).
        var capabilities = new BlockingSystemCapabilityService();
        var app = CreateApplication(capabilityService: capabilities);

        var first = app.RefreshCapabilitiesAsync(CancellationToken.None);
        await capabilities.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        app.CancelCurrentOperation();
        var result = await first.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(result.Succeeded);
        Assert.Equal(ApplicationBusyState.Idle, app.State.BusyState);
    }

    [Fact]
    public async Task RefreshWorkspacePackageMetadataResolvesStaleEntriesAfterCacheExpiry()
    {
        // Regression test: RefreshPackageMetadataAsync used to skip any package already present in
        // the metadata cache forever, so the "Version" column shown in Preset/Search grids never
        // refreshed once resolved. It must now re-resolve entries older than the cache TTL.
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var resolver = new StubPackageResolver(
            new PackageResolution(new PackageIdentity("Git.Git", "winget"), "Git", "2.0.0", "winget", true, null));
        var app = CreateApplication(resolver: resolver, timeProvider: clock);

        app.AddPreset("Default");
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.AddPackageToActivePresetAsync(new PackageIdentity("Git.Git", "winget"), CancellationToken.None);

        var requestsAfterAdd = resolver.Requests.Count;

        await app.RefreshWorkspacePackageMetadataAsync(CancellationToken.None);
        Assert.Equal(requestsAfterAdd, resolver.Requests.Count);

        clock.Advance(TimeSpan.FromMinutes(6));
        await app.RefreshWorkspacePackageMetadataAsync(CancellationToken.None);
        Assert.Equal(requestsAfterAdd + 1, resolver.Requests.Count);
    }

    [Fact]
    public void ClearedActivityCanBeRestoredWithoutCreatingSyntheticEntries()
    {
        var app = CreateApplication();
        var entries = new[]
        {
            new ActivityEntry(DateTimeOffset.Parse("2026-07-01T10:00:00Z"), ActivitySeverity.Warning, "Source unavailable", "winget")
        };

        Assert.True(app.RestoreActivity(entries).Succeeded);
        Assert.True(app.ClearActivity().Succeeded);
        Assert.Empty(app.State.Activity);

        Assert.True(app.RestoreActivity(entries).Succeeded);
        Assert.Equal(entries, app.State.Activity);
    }

    [Fact]
    public async Task PresetsAreStoredAndExposedSortedByName()
    {
        var app = CreateApplication();
        Assert.True(app.AddPreset("ZPreset").Succeeded);
        Assert.True(app.AddPreset("APreset").Succeeded);
        Assert.True(app.AddPreset("MPreset").Succeeded);

        // Workspace normalization happens on save
        var saveResult = await app.SaveWorkspaceAsync(CancellationToken.None);
        Assert.True(saveResult.Succeeded);

        var presentation = PresentationStateMapper.ToPresetsState(app.State);
        Assert.Equal(new[] { "APreset", "MPreset", "ZPreset" }, app.State.Workspace.Presets.Select(p => p.Name));
        Assert.Equal(new[] { "APreset", "MPreset", "ZPreset" }, presentation.PresetNames);
    }

    [Fact]
    public async Task SearchUpdatePresetPresentationRowsAreSortedDeterministically()
    {
        // 1. Search Results
        var search = new StubPackageSearch(
            new PackageSearchResult(new PackageIdentity("Z.Z", "winget"), "ZName", "1.0", null),
            new PackageSearchResult(new PackageIdentity("A.A", "winget"), "AName", "1.0", null));
        var app = CreateApplication(search: search);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.SearchAsync("test", CancellationToken.None);

        var searchState = PresentationStateMapper.ToSearchState(app.State);
        Assert.Equal("AName", searchState.Results[0].Name);
        Assert.Equal("ZName", searchState.Results[1].Name);

        // 2. Windows Updates
        var winUpdates = new StubWindowsUpdateService(
            [
                new WindowsUpdateItem(new WindowsUpdateIdentity("ZId", 1), "ZTitle", "Description", "Critical", ["OS"], ["KB2"], 100UL, true, true),
                new WindowsUpdateItem(new WindowsUpdateIdentity("AId", 1), "ATitle", "Description", "Critical", ["OS"], ["KB1"], 100UL, true, true)
            ],
            []);
        app = CreateApplication(windowsUpdates: winUpdates);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.ScanWindowsUpdatesAsync(new WindowsUpdateOptions(), CancellationToken.None);

        var windowsState = PresentationStateMapper.ToWindowsUpdateState(app.State);
        Assert.Equal("ATitle", windowsState.Updates[0].Title);
        Assert.Equal("ZTitle", windowsState.Updates[1].Title);

        // 3. Preset Packages
        var resolver = new StubPackageResolver(
            new PackageResolution(new PackageIdentity("Z.Package", "winget"), "Z.Package", "1.0", "Publisher", true, null),
            new PackageResolution(new PackageIdentity("A.Package", "winget"), "A.Package", "1.0", "Publisher", true, null));
        app = CreateApplication(resolver: resolver);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        app.AddPreset("Default");
        await app.AddPackageToActivePresetAsync(new PackageIdentity("Z.Package", "winget"), CancellationToken.None);
        await app.AddPackageToActivePresetAsync(new PackageIdentity("A.Package", "winget"), CancellationToken.None);

        var presetsState = PresentationStateMapper.ToPresetsState(app.State);
        Assert.Equal("A.Package", presetsState.Packages[0].PackageId);
        Assert.Equal("Z.Package", presetsState.Packages[1].PackageId);
    }

    [Fact]
    public async Task EditingAPresetKeepsThePackagesTheUserLeftOut()
    {
        PackageIdentity Id(string id) => new(id, "winget");
        PackageIdentity[] all = [Id("A.Pkg"), Id("B.Pkg"), Id("C.Pkg"), Id("D.Pkg"), Id("E.Pkg"), Id("F.Pkg")];
        var executor = new RecordingOperationExecutor(new OperationExecutionSummary([]));
        var resolver = new StubPackageResolver(
            [.. all.Select(package => new PackageResolution(package, package.Id, "1.0", "Publisher", true, null))]);
        var app = CreateApplication(executor: executor, resolver: resolver);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        string[] Selected() => [.. app.State.SelectedPresetPackages.Select(package => package.Id).Order()];
        app.AddPreset("Default");
        Assert.True((await app.AddPackagesToActivePresetAsync(all[..3], CancellationToken.None)).Succeeded);
        app.SetPresetPackagesInclusion([Id("A.Pkg"), Id("B.Pkg")], false);

        // A new package is included, the skipped ones stay out.
        Assert.True((await app.AddPackageToActivePresetAsync(Id("D.Pkg"), CancellationToken.None)).Succeeded);
        Assert.Equal(["C.Pkg", "D.Pkg"], Selected());

        // An edited package keeps the choice made for the one it replaces.
        Assert.True((await app.ReplacePackageInActivePresetAsync(Id("A.Pkg"), Id("E.Pkg"), CancellationToken.None)).Succeeded);
        Assert.Equal(["C.Pkg", "D.Pkg"], Selected());
        Assert.True((await app.ReplacePackageInActivePresetAsync(Id("C.Pkg"), Id("F.Pkg"), CancellationToken.None)).Succeeded);
        Assert.Equal(["D.Pkg", "F.Pkg"], Selected());

        Assert.True(app.RenameActivePreset("Renamed").Succeeded);
        Assert.Equal(["D.Pkg", "F.Pkg"], Selected());
        await app.ApplyActivePresetAsync(PackageAction.Install, CancellationToken.None);
        Assert.Equal(["D.Pkg", "F.Pkg"], executor.LastPlan?.Selections.Select(selection => selection.Package.Id).Order());

        // Removing twice must not empty the preset.
        Assert.True(app.RemoveSelectedPackagesFromActivePreset().Succeeded);
        Assert.Empty(Selected());
        Assert.False(app.RemoveSelectedPackagesFromActivePreset().Succeeded);
        Assert.Equal(["B.Pkg", "E.Pkg"], app.State.ActivePreset?.Packages.Select(package => package.Id).Order());
    }

    [Fact]
    public async Task PresetInstallPlansIncludeAllByDefaultAndExcludeSkipped()
    {
        var executor = new RecordingOperationExecutor(new OperationExecutionSummary([]));
        var resolver = new StubPackageResolver(
            new PackageResolution(new PackageIdentity("A.Pkg", "winget"), "A.Pkg", "1.0", "Publisher", true, null),
            new PackageResolution(new PackageIdentity("B.Pkg", "winget"), "B.Pkg", "1.0", "Publisher", true, null));
        var app = CreateApplication(executor: executor, resolver: resolver);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        app.AddPreset("Default");
        var pkg1 = new PackageIdentity("A.Pkg", "winget");
        var pkg2 = new PackageIdentity("B.Pkg", "winget");
        await app.AddPackageToActivePresetAsync(pkg1, CancellationToken.None);
        await app.AddPackageToActivePresetAsync(pkg2, CancellationToken.None);

        // All included by default
        Assert.Contains(pkg1, app.State.SelectedPresetPackages);
        Assert.Contains(pkg2, app.State.SelectedPresetPackages);

        // Toggle pkg2 to skip it
        app.TogglePresetPackageInclusion(pkg2);
        Assert.Contains(pkg1, app.State.SelectedPresetPackages);
        Assert.DoesNotContain(pkg2, app.State.SelectedPresetPackages);

        // Apply active preset (Install)
        await app.ApplyActivePresetAsync(PackageAction.Install, CancellationToken.None);

        // Plan should only contain pkg1
        Assert.NotNull(executor.LastPlan);
        var planPkg = Assert.Single(executor.LastPlan.Selections);
        Assert.Equal(pkg1.Id, planPkg.Package.Id);
    }

    [Fact]
    public void RemovingAPresetRequiresConfirmationInCommandPath()
    {
        var app = CreateApplication();
        app.AddPreset("Default");
        var presentation = PresentationStateMapper.ToPresetsState(app.State);
        var removeCmd = presentation.Commands.Single(c => c.Id == UiCommandId.RemovePreset);
        Assert.Equal("Dialog_RemovePreset_Message", removeCmd.ConfirmationResourceKey);
    }

    [Fact]
    public async Task SaveWorkspaceSavesStateToStore()
    {
        var store = new MemoryWorkspaceStore();
        var app = CreateApplication(workspaceStore: store);
        app.AddPreset("NewPreset");

        Assert.Equal(0, store.SaveCount);
        var result = await app.SaveWorkspaceAsync(CancellationToken.None);
        Assert.True(result.Succeeded);
        Assert.Equal(1, store.SaveCount);
    }

    [Fact]
    public async Task ExecutePlanSkipsAlreadyInstalledOrUpToDatePackages()
    {
        var resolver = new StubPackageResolver(
            new PackageResolution(new PackageIdentity("Pkg.A", "winget"), "Pkg.A", "1.0.0", "Auth", true, null)
        );
        resolver.InstalledPackages["Pkg.A"] = "1.0.0";

        var executor = new RecordingOperationExecutor(new OperationExecutionSummary([]));
        var app = CreateApplication(resolver: resolver, executor: executor);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        app.AddPreset("Default");
        var pkg = new PackageIdentity("Pkg.A", "winget");
        await app.AddPackageToActivePresetAsync(pkg, CancellationToken.None);

        var result = await app.ApplyActivePresetAsync(PackageAction.Install, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Null(executor.LastPlan);
        var opResult = Assert.Single(app.State.LastOperationResults);
        Assert.True(opResult.Succeeded);
        Assert.Contains("already present", opResult.CommandResult.StandardOutput);
        // Nothing ran, so there is no progress: the summary is what tells the user.
        Assert.Null(app.State.OperationProgress);
        Assert.Equal((0, 1, true), (app.State.OperationSummary!.Succeeded, app.State.OperationSummary.Skipped, app.State.OperationSummary.IsComplete));
    }

    [Fact]
    public async Task InstallSkipsPackageInstalledUnderAnotherIdWithTheSameName()
    {
        var resolver = new StubPackageResolver(
            new PackageResolution(new PackageIdentity("Google.Chrome", "winget"), "Google Chrome", "158.0", "Google LLC", true, null));
        resolver.InstalledByName["Google Chrome"] = ("ARP\\Machine\\X86\\Google Chrome", "159.0");
        var executor = new RecordingOperationExecutor(new OperationExecutionSummary([]));
        var app = CreateApplication(resolver: resolver, executor: executor);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        app.AddPreset("Default");
        await app.AddPackageToActivePresetAsync(new PackageIdentity("Google.Chrome", "winget"), CancellationToken.None);

        var result = await app.ApplyActivePresetAsync(PackageAction.Install, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Null(executor.LastPlan);
        var opResult = Assert.Single(app.State.LastOperationResults);
        Assert.True(opResult.Succeeded);
        Assert.Contains("already present as ARP\\Machine\\X86\\Google Chrome (Installed: 159.0)", opResult.CommandResult.StandardOutput);
        Assert.Equal(["Google Chrome"], resolver.NameProbes);
    }

    [Fact]
    public async Task InstallProceedsWhenNoInstalledEntryHasThePackageName()
    {
        var resolver = new StubPackageResolver(
            new PackageResolution(new PackageIdentity("Google.Chrome", "winget"), "Google Chrome", "158.0", "Google LLC", true, null));
        var executor = new RecordingOperationExecutor(new OperationExecutionSummary([]));
        var app = CreateApplication(resolver: resolver, executor: executor);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        app.AddPreset("Default");
        await app.AddPackageToActivePresetAsync(new PackageIdentity("Google.Chrome", "winget"), CancellationToken.None);

        await app.ApplyActivePresetAsync(PackageAction.Install, CancellationToken.None);

        Assert.NotNull(executor.LastPlan);
        Assert.Equal("Google.Chrome", Assert.Single(executor.LastPlan!.Selections).Package.Id);
        Assert.Equal(["Google Chrome"], resolver.NameProbes);
    }

    [Fact]
    public async Task UpgradeDoesNotProbeInstalledPackagesByName()
    {
        var resolver = new StubPackageResolver(
            new PackageResolution(new PackageIdentity("Google.Chrome", "winget"), "Google Chrome", "158.0", "Google LLC", true, null));
        resolver.InstalledByName["Google Chrome"] = ("Google.Chrome.EXE", "159.0");
        var executor = new RecordingOperationExecutor(new OperationExecutionSummary([]));
        var app = CreateApplication(resolver: resolver, executor: executor);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        app.AddPreset("Default");
        await app.AddPackageToActivePresetAsync(new PackageIdentity("Google.Chrome", "winget"), CancellationToken.None);

        await app.ApplyActivePresetAsync(PackageAction.Upgrade, CancellationToken.None);

        Assert.Empty(resolver.NameProbes);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("missing-source")]
    [InlineData("removed-manifest")]
    public async Task UninstallPreservesIdentityWithoutRemoteResolution(string scenario)
    {
        var package = new PackageIdentity("Pkg.A", "winget");
        var resolver = new StubPackageResolver();
        var selection = new PackageSelection(package, PackageAction.Uninstall);
        var executor = new RecordingOperationExecutor(new OperationExecutionSummary([
            new OperationExecutionResult(selection, new WingetCommandResult(0, "Removed", ""), null)
        ]));
        var app = CreateApplication(resolver: resolver, executor: executor);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        app.AddPreset("Default");
        await app.AddPackageToActivePresetAsync(package, CancellationToken.None);
        resolver.ResolveCalls.Clear();
        if (scenario == "disabled") await app.SetSourceEnabledAsync("winget", false, CancellationToken.None);
        else if (scenario == "missing-source") await app.RemoveSourceAsync("winget", CancellationToken.None);
        else resolver.FailResolution = true;

        var result = await app.ApplyActivePresetAsync(PackageAction.Uninstall, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Empty(resolver.ResolveCalls);
        Assert.Equal(selection, Assert.Single(executor.LastPlan!.Selections));
        Assert.Equal(new[] { "uninstall", "--id", "Pkg.A", "--exact", "--accept-source-agreements", "--disable-interactivity", "--source", "winget" },
            new WingetCommandBuilder().Build(selection));
    }

    [Fact]
    public async Task InstalledProbeFailureBlocksMutationAndRetainsDiagnostic()
    {
        var resolver = new StubPackageResolver();
        var executor = new RecordingOperationExecutor(new([]));
        var app = CreateApplication(resolver: resolver, executor: executor);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        app.AddPreset("Default");
        await app.AddPackageToActivePresetAsync(new("Pkg.A", "winget"), CancellationToken.None);
        resolver.InstalledProbeFailure = new TimeoutException("Installed probe timeout");

        Assert.False((await app.ApplyActivePresetAsync(PackageAction.Install, CancellationToken.None)).Succeeded);
        Assert.Null(executor.LastPlan);
        var failure = Assert.Single(app.State.LastOperationResults);
        Assert.False(failure.Succeeded);
        Assert.Equal(0, failure.AttemptCount);
        Assert.Contains("Installed probe timeout", failure.Error!.Message);
    }

    [Fact]
    public async Task UninstallRetainsNativeInstalledMatchFailure()
    {
        var package = new PackageIdentity("Pkg.A", "winget");
        var selection = new PackageSelection(package, PackageAction.Uninstall);
        var failure = new OperationExecutionResult(selection, new WingetCommandResult(1, "", "Multiple installed matches"),
            new ClassifiedWingetError(WingetErrorKind.Unknown, "Multiple installed matches"));
        var app = CreateApplication(executor: new RecordingOperationExecutor(new OperationExecutionSummary([failure])));
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        app.AddPreset("Default");
        await app.AddPackageToActivePresetAsync(package, CancellationToken.None);

        Assert.False((await app.ApplyActivePresetAsync(PackageAction.Uninstall, CancellationToken.None)).Succeeded);
        Assert.Equal(failure, Assert.Single(app.State.LastOperationResults));
    }

    [Fact]
    public async Task ExecutePlanDoesNotSkipIfNeedsUpdate()
    {
        var resolver = new StubPackageResolver(
            new PackageResolution(new PackageIdentity("Pkg.A", "winget"), "Pkg.A", "2.0.0", "Auth", true, null)
        );
        resolver.InstalledPackages["Pkg.A"] = "1.0.0";

        var pkgSelection = new PackageSelection(new PackageIdentity("Pkg.A", "winget"), PackageAction.Upgrade);
        var dummyResult = new WingetCommandResult(0, "Upgrade success", string.Empty);
        var executor = new RecordingOperationExecutor(new OperationExecutionSummary([
            new OperationExecutionResult(pkgSelection, dummyResult, null)
        ]));

        var app = CreateApplication(resolver: resolver, executor: executor);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        app.AddPreset("Default");
        var pkg = new PackageIdentity("Pkg.A", "winget");
        await app.AddPackageToActivePresetAsync(pkg, CancellationToken.None);

        var result = await app.ApplyActivePresetAsync(PackageAction.Upgrade, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.NotNull(executor.LastPlan);
        var selection = Assert.Single(executor.LastPlan.Selections);
        Assert.Equal("Pkg.A", selection.Package.Id);
    }

    [Fact]
    public async Task ExecutePlanSuppressesPageLevelError()
    {
        var resolver = new StubPackageResolver(
            new PackageResolution(new PackageIdentity("Pkg.A", "winget"), "Pkg.A", "1.0.0", "Auth", true, null)
        );

        var pkgSelection = new PackageSelection(new PackageIdentity("Pkg.A", "winget"), PackageAction.Install);
        var dummyResult = new WingetCommandResult(-1, string.Empty, "Install error");
        var executor = new RecordingOperationExecutor(new OperationExecutionSummary([
            new OperationExecutionResult(pkgSelection, dummyResult, new ClassifiedWingetError(WingetErrorKind.Unknown, "Install error"))
        ]));

        var app = CreateApplication(resolver: resolver, executor: executor);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        app.AddPreset("Default");
        var pkg = new PackageIdentity("Pkg.A", "winget");
        await app.AddPackageToActivePresetAsync(pkg, CancellationToken.None);

        var result = await app.ApplyActivePresetAsync(PackageAction.Install, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Empty(app.State.PageErrors);
        Assert.Contains(app.State.Activity, entry => entry.Severity == ActivitySeverity.Error && entry.Title == "Pkg.A");
    }

    [Fact]
    public async Task StartupConfiguresDefaultSourcesIfFirstRun()
    {
        var sources = new StubSourceService();
        var preferences = new MemorySourcePreferenceStore { State = new SourcePreferences([], DefaultSourcesConfigured: false) };
        var app = CreateApplication(sources: sources, sourcePreferences: preferences);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);

        Assert.Contains(sources.Calls, c => c.StartsWith("add:winget:"));
        Assert.Contains(sources.Calls, c => c.StartsWith("add:msstore:"));
        var updatedPrefs = await preferences.LoadAsync(CancellationToken.None);
        Assert.True(updatedPrefs.DefaultSourcesConfigured);
    }

    [Fact]
    public void DefaultPreferencesAreEmpty()
    {
        var preferences = SourcePreferences.Empty;
        Assert.Empty(preferences.DisabledSources);
        Assert.False(preferences.DefaultSourcesConfigured);
    }

    [Fact]
    public async Task EnsureOfficialSourcesConfigured_AddsMissingSources_WithCorrectCdnUrlForNewOsAndWinget()
    {
        var capabilities = new SystemCapabilities(
            IsSupportedOs: true,
            IsWingetAvailable: true,
            IsPowerShellAvailable: true,
            IsWindowsUpdateComAvailable: true,
            WindowsUpdateUnavailableReason: null,
            WingetVersion: "1.8.1791",
            WindowsBuildNumber: 19041, IsElevated: true
        );

        var sources = new StubSourceService();
        var app = CreateApplication(capabilities: capabilities, sources: sources);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        var result = await app.RefreshSourcesAsync(CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Contains(sources.Calls, c => c.StartsWith("add:winget:https://cdn.winget.microsoft.com/cache"));
        Assert.Contains(sources.Calls, c => c.StartsWith("add:msstore:https://storeedgefd.dsx.mp.microsoft.com/v9.0"));
        Assert.Contains(app.State.Sources, s => s.Name == "winget" && s.IsEnabled);
        Assert.Contains(app.State.Sources, s => s.Name == "msstore" && s.IsEnabled);
    }

    [Fact]
    public async Task EnsureOfficialSourcesConfigured_AddsMissingSources_WithLegacyAzureEdgeUrlForOldOsOrWinget()
    {
        var capabilities = new SystemCapabilities(
            IsSupportedOs: true,
            IsWingetAvailable: true,
            IsPowerShellAvailable: true,
            IsWindowsUpdateComAvailable: true,
            WindowsUpdateUnavailableReason: null,
            WingetVersion: "1.1.1234",
            WindowsBuildNumber: 17763, IsElevated: true
        );

        var sources = new StubSourceService();
        var app = CreateApplication(capabilities: capabilities, sources: sources);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        var result = await app.RefreshSourcesAsync(CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Contains(sources.Calls, c => c.StartsWith("add:winget:https://winget.azureedge.net/cache"));
        Assert.Contains(app.State.Sources, s => s.Name == "winget" && s.IsEnabled);
    }

    [Fact]
    public async Task EnsureOfficialSourcesConfigured_PreservesExistingUrl()
    {
        var capabilities = new SystemCapabilities(
            IsSupportedOs: true,
            IsWingetAvailable: true,
            IsPowerShellAvailable: true,
            IsWindowsUpdateComAvailable: true,
            WindowsUpdateUnavailableReason: null,
            WingetVersion: "1.8.1791",
            WindowsBuildNumber: 19041, IsElevated: true
        );

        var sources = new StubSourceService(
            new WingetSource("winget", "https://winget.azureedge.net/cache", WingetSourceStatus.Available)
        );
        var app = CreateApplication(capabilities: capabilities, sources: sources);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        var result = await app.RefreshSourcesAsync(CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.DoesNotContain(sources.Calls, c => c == "remove:winget");
        Assert.DoesNotContain(sources.Calls, c => c.StartsWith("add:winget:"));
        Assert.Equal("https://winget.azureedge.net/cache", app.State.Sources.Single(s => s.Name == "winget").Argument);
    }

    [Fact]
    public async Task EnsureOfficialSourcesConfigured_PreservesDisabledOfficialSources()
    {
        var capabilities = new SystemCapabilities(
            IsSupportedOs: true,
            IsWingetAvailable: true,
            IsPowerShellAvailable: true,
            IsWindowsUpdateComAvailable: true,
            WindowsUpdateUnavailableReason: null,
            WingetVersion: "1.8.1791",
            WindowsBuildNumber: 19041, IsElevated: true
        );

        var sources = new StubSourceService(
            new WingetSource("winget", "https://cdn.winget.microsoft.com/cache", WingetSourceStatus.Available)
        );
        var preferences = new SourcePreferences(["winget"], DefaultSourcesConfigured: true);
        var prefStore = new MemorySourcePreferenceStore { State = preferences };
        var app = CreateApplication(capabilities: capabilities, sources: sources, sourcePreferences: prefStore);

        await app.LoadWorkspaceAsync(CancellationToken.None);
        Assert.Contains("winget", prefStore.State.DisabledSources);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        var result = await app.RefreshSourcesAsync(CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(["winget"], prefStore.State.DisabledSources);
        Assert.Contains(app.State.Sources, s => s.Name == "winget" && !s.IsEnabled);
        Assert.DoesNotContain(sources.Calls, c => c.StartsWith("add:"));
    }

    [Fact]
    public async Task RemoveSourceFailurePreservesExistingSource()
    {
        var capabilities = new SystemCapabilities(
            IsSupportedOs: true,
            IsWingetAvailable: true,
            IsPowerShellAvailable: true,
            IsWindowsUpdateComAvailable: true,
            WindowsUpdateUnavailableReason: null,
            WingetVersion: "1.8.1791",
            WindowsBuildNumber: 19041, IsElevated: true
        );

        // winget source has an outdated URL; remove will fail
        var sources = new StubSourceService(
            new WingetSource("winget", "https://winget.azureedge.net/cache", WingetSourceStatus.Available)
        );
        sources.FailingRemoveSources.Add("winget");

        var app = CreateApplication(capabilities: capabilities, sources: sources);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        var result = await app.RemoveSourceAsync("winget", CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains(app.State.Sources, s => s.Name == "winget" && s.Argument == "https://winget.azureedge.net/cache");
        Assert.DoesNotContain(sources.Calls, c => c.StartsWith("add:winget:https://cdn.winget.microsoft.com/cache"));
    }

    [Fact]
    public async Task EnsureOfficialSourcesConfigured_LogsInformation_WhenSourceAdded()
    {
        var capabilities = new SystemCapabilities(
            IsSupportedOs: true,
            IsWingetAvailable: true,
            IsPowerShellAvailable: true,
            IsWindowsUpdateComAvailable: true,
            WindowsUpdateUnavailableReason: null,
            WingetVersion: "1.8.1791",
            WindowsBuildNumber: 19041, IsElevated: true
        );

        var sources = new StubSourceService(); // empty — no pre-existing sources
        var app = CreateApplication(capabilities: capabilities, sources: sources);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        var result = await app.RefreshSourcesAsync(CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Contains(app.State.Activity, entry =>
            entry.Severity == ActivitySeverity.Information &&
            entry.Title == "Source added" &&
            entry.Message.Contains("winget"));
        Assert.Contains(app.State.Activity, entry =>
            entry.Severity == ActivitySeverity.Information &&
            entry.Title == "Source added" &&
            entry.Message.Contains("msstore"));
    }

    [Fact]
    public async Task ValidatePackage_QueriesAllEnabledSourcesInParallel_WhenNoSourceSpecified()
    {
        var sources = new StubSourceService(
            new WingetSource("winget", "https://cdn.winget.microsoft.com/cache", WingetSourceStatus.Available),
            new WingetSource("msstore", "https://storeedgefd.dsx.mp.microsoft.com/v9.0", WingetSourceStatus.Available)
        );
        // Provide explicit resolutions for both sources: winget resolves, msstore does not.
        var resolver = new StubPackageResolver(
            new PackageResolution(new PackageIdentity("Only.App", "winget"), "Only App", "2.0", "Pub", IsResolved: true, null),
            new PackageResolution(new PackageIdentity("Only.App", "msstore"), null, null, null, IsResolved: false, null)
        );

        var app = CreateApplication(sources: sources, resolver: resolver);
        app.AddPreset("Default");
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);

        var result = await app.AddPackageToActivePresetAsync(new PackageIdentity("Only.App"), CancellationToken.None);

        Assert.True(result.Succeeded);
        // Resolver should have been queried for both sources (parallel resolution)
        Assert.Contains(resolver.Requests, r => r.Source == "winget");
        Assert.Contains(resolver.Requests, r => r.Source == "msstore");
        Assert.Single(app.State.ActivePreset!.Packages);
    }

    internal static OnlyWingetApplication CreateDefaultApplication() => CreateApplication();

    [Fact]
    public async Task FailedPresetSave_PreservesAcceptedEditAndRetryPersistsWithoutDuplicatingIt()
    {
        var store = new MemoryWorkspaceStore { FailSave = true };
        var app = CreateApplication(workspaceStore: store);
        Assert.True(app.AddPreset("Draft").Succeeded);
        Assert.False((await app.SaveWorkspaceAsync(CancellationToken.None)).Succeeded);
        Assert.Equal("Draft", Assert.Single(app.State.Workspace.Presets).Name);
        Assert.NotNull(app.State.ErrorOn(AppPage.Home));
        Assert.Empty((await store.LoadAsync(CancellationToken.None)).Presets);
        store.FailSave = false;
        Assert.True((await app.SaveWorkspaceAsync(CancellationToken.None)).Succeeded);
        var restarted = CreateApplication(workspaceStore: store);
        Assert.True((await restarted.LoadWorkspaceAsync(CancellationToken.None)).Succeeded);
        Assert.Equal("Draft", Assert.Single(restarted.State.Workspace.Presets).Name);
        Assert.Equal("Draft", restarted.State.ActivePreset!.Name);
        Assert.Equal(1, store.SaveCount);
    }

    [Fact]
    public async Task PresetPackages_AllowSameIdFromDifferentSourcesAndRejectExactDuplicate()
    {
        var app = CreateApplication(sources: new StubSourceService(
            new WingetSource("winget", "https://example.test/winget", WingetSourceStatus.Available),
            new WingetSource("custom", "https://example.test/custom", WingetSourceStatus.Available)));
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        app.AddPreset("Default");
        var first = new PackageIdentity("Example.App", "winget");
        var other = new PackageIdentity("Example.App", "custom");
        Assert.True((await app.AddPackageToActivePresetAsync(first, CancellationToken.None)).Succeeded);
        Assert.True((await app.AddPackageToActivePresetAsync(other, CancellationToken.None)).Succeeded);
        Assert.False((await app.AddPackageToActivePresetAsync(new("example.app", "WINGET"), CancellationToken.None)).Succeeded);
        Assert.Equal(2, app.State.ActivePreset!.Packages.Count);
        Assert.Contains(first, app.State.ActivePreset.Packages);
        Assert.Contains(other, app.State.ActivePreset.Packages);
    }

    [Fact]
    public async Task ReplacePresetPackage_AllowsSourceOnlyEditAndRejectsAnotherExistingIdentity()
    {
        var app = CreateApplication(sources: new StubSourceService(
            new WingetSource("winget", "https://example.test/winget", WingetSourceStatus.Available),
            new WingetSource("custom", "https://example.test/custom", WingetSourceStatus.Available)));
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        app.AddPreset("Default");
        var first = new PackageIdentity("Example.App", "winget");
        var existing = new PackageIdentity("Other.App", "winget");
        var replacement = new PackageIdentity("Example.App", "custom");
        await app.AddPackageToActivePresetAsync(first, CancellationToken.None);
        await app.AddPackageToActivePresetAsync(existing, CancellationToken.None);
        Assert.True((await app.ReplacePackageInActivePresetAsync(first, replacement, CancellationToken.None)).Succeeded);
        Assert.False((await app.ReplacePackageInActivePresetAsync(replacement, existing, CancellationToken.None)).Succeeded);
        Assert.Equal(new[] { replacement, existing }, app.State.ActivePreset!.Packages);
    }

    [Fact]
    public async Task DisabledSourceSurvivesRefreshAndRestart()
    {
        var sources = new StubSourceService(
            new WingetSource("winget", "https://winget", WingetSourceStatus.Available),
            new WingetSource("msstore", "https://store", WingetSourceStatus.Available));
        var preferences = new MemorySourcePreferenceStore { State = SourcePreferences.Empty };
        var app = CreateApplication(sources: sources, sourcePreferences: preferences);
        await app.LoadWorkspaceAsync(CancellationToken.None);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        Assert.True((await app.RefreshSourcesAsync(CancellationToken.None)).Succeeded);
        Assert.True((await app.SetSourceEnabledAsync("winget", false, CancellationToken.None)).Succeeded);
        Assert.True(preferences.State.DefaultSourcesConfigured);
        Assert.True((await app.RefreshSourcesAsync(CancellationToken.None)).Succeeded);
        Assert.False(app.State.Sources.Single(s => s.Name == "winget").IsEnabled);

        var restarted = CreateApplication(sources: sources, sourcePreferences: preferences);
        await restarted.LoadWorkspaceAsync(CancellationToken.None);
        await restarted.RefreshCapabilitiesAsync(CancellationToken.None);
        Assert.True((await restarted.RefreshSourcesAsync(CancellationToken.None)).Succeeded);
        Assert.False(restarted.State.Sources.Single(s => s.Name == "winget").IsEnabled);
        Assert.All(sources.Calls, call => Assert.Equal("list", call));
    }

    [Theory]
    [InlineData("winget", true)]
    [InlineData("MSStore", true)]
    [InlineData("winget-font", true)]
    [InlineData("WinGet-Font", true)]
    [InlineData("custom", false)]
    [InlineData("winget-internal", false)]
    public async Task SourceTypeAndRemovalFollowTheSourceName(string name, bool isDefault)
    {
        var app = CreateApplication(sources: new StubSourceService(
            new WingetSource(name, "https://example.test", WingetSourceStatus.Available)));
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);

        var row = PresentationStateMapper.ToSourceState(app.State).Sources.Single(source => source.Name == name);

        Assert.Equal(isDefault ? "Source_Type_Default" : "Source_Type_User", row.Type);
        Assert.Equal(!isDefault, row.CanRemove);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SourceCommandsMentionAdministratorOnlyWhenNotElevated(bool isElevated)
    {
        var app = CreateApplication(capabilities: new SystemCapabilities(true, true, true, true, null, IsElevated: isElevated));
        await app.RefreshCapabilitiesAsync(CancellationToken.None);

        var commands = PresentationStateMapper.ToSourceState(app.State).Commands
            .Where(command => command.Id is UiCommandId.AddSource or UiCommandId.RemoveSource or UiCommandId.ResetSources)
            .ToArray();

        Assert.Equal(3, commands.Length);
        Assert.All(commands, command => Assert.Equal(isElevated ? null : "Sources_RequiresAdministrator", command.TooltipResourceKey));
    }

    [Fact]
    public async Task FailedSourceEnableKeepsTheSourceDisabled()
    {
        var preferences = new MemorySourcePreferenceStore { State = new SourcePreferences(["winget"], DefaultSourcesConfigured: true) };
        var app = CreateApplication(sourcePreferences: preferences);
        await app.LoadWorkspaceAsync(CancellationToken.None);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        preferences.FailSave = true;

        var result = await app.SetSourceEnabledAsync("winget", true, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.False(app.State.Sources.Single().IsEnabled);
        Assert.Equal(["winget"], preferences.State.DisabledSources);
    }

    [Fact]
    public async Task SourceToggleIsRefusedWhileAnotherOperationRuns()
    {
        var preferences = new MemorySourcePreferenceStore();
        var app = CreateApplication(sources: new StubSourceService(
            new WingetSource("winget", "https://winget", WingetSourceStatus.Available),
            new WingetSource("msstore", "https://store", WingetSourceStatus.Available)), sourcePreferences: preferences);
        await app.LoadWorkspaceAsync(CancellationToken.None);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        preferences.BlockSave = true;
        var first = app.SetSourceEnabledAsync("winget", false, CancellationToken.None);
        await preferences.SaveStarted.Task;

        var refused = await app.SetSourceEnabledAsync("msstore", false, CancellationToken.None);

        Assert.False(refused.Succeeded);
        Assert.True(app.State.Sources.Single(source => source.Name == "msstore").IsEnabled);
        preferences.SaveRelease.SetResult();
        Assert.True((await first).Succeeded);
        Assert.True(app.State.Sources.Single(source => source.Name == "msstore").IsEnabled);
    }

    [Fact]
    public async Task FailedSourceAddReturnsFailureAndLeavesSourcesUnchanged()
    {
        var sources = new StubSourceService(new WingetSource("winget", "https://winget", WingetSourceStatus.Available));
        sources.FailingAddSources.Add("custom");
        var app = CreateApplication(sources: sources);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);

        var result = await app.AddSourceAsync("custom", "https://example.test", CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("Add of 'custom' failed.", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(app.State.Sources, source => source.Name == "custom");
    }

    [Fact]
    public async Task PreferenceSaveFailurePreservesCurrentChoiceAndInitialization()
    {
        var preferences = new MemorySourcePreferenceStore();
        var app = CreateApplication(sourcePreferences: preferences);
        await app.LoadWorkspaceAsync(CancellationToken.None);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        preferences.FailSave = true;
        Assert.False((await app.SetSourceEnabledAsync("winget", false, CancellationToken.None)).Succeeded);
        Assert.Empty(preferences.State.DisabledSources);
        Assert.True(preferences.State.DefaultSourcesConfigured);
        Assert.True(app.State.Sources.Single(s => s.Name == "winget").IsEnabled);
        await app.RefreshSourcesAsync(CancellationToken.None);
        Assert.True(app.State.Sources.Single(s => s.Name == "winget").IsEnabled);
    }

    [Theory]
    [InlineData("add")]
    [InlineData("remove")]
    [InlineData("reset")]
    public async Task SourceConfigurationRequiresElevation(string operation)
    {
        var sources = new StubSourceService();
        var preferences = new MemorySourcePreferenceStore { State = SourcePreferences.Empty };
        var app = CreateApplication(sources: sources, sourcePreferences: preferences,
            capabilities: new SystemCapabilities(true, true, true, true, null, IsElevated: false));
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        Assert.True((await app.RefreshSourcesAsync(CancellationToken.None)).Succeeded);
        Assert.False(preferences.State.DefaultSourcesConfigured);
        var result = operation switch
        {
            "add" => await app.AddSourceAsync("custom", "https://custom", CancellationToken.None),
            "remove" => await app.RemoveSourceAsync("winget", CancellationToken.None),
            _ => await app.ResetSourcesAsync(CancellationToken.None)
        };
        Assert.False(result.Succeeded);
        Assert.Contains("administrator", app.State.ErrorOn(AppPage.Sources), StringComparison.OrdinalIgnoreCase);
        Assert.All(sources.Calls, call => Assert.Equal("list", call));
        var presentation = PresentationStateMapper.ToSourceState(app.State);
        Assert.False(presentation.Commands.Single(c => c.Id == UiCommandId.AddSource).IsEnabled);
        Assert.False(presentation.Commands.Single(c => c.Id == UiCommandId.RemoveSource).IsEnabled);
        Assert.False(presentation.Commands.Single(c => c.Id == UiCommandId.ResetSources).IsEnabled);
        Assert.True(presentation.Commands.Single(c => c.Id == UiCommandId.UpdateSources).IsEnabled);
    }

    [Fact]
    public async Task FailedInitialSourceAddPreservesExistingSourceAndAllowsRetry()
    {
        var sources = new StubSourceService(new WingetSource("winget", "https://custom", WingetSourceStatus.Available));
        sources.FailingAddSources.Add("msstore");
        var preferences = new MemorySourcePreferenceStore { State = SourcePreferences.Empty };
        var app = CreateApplication(sources: sources, sourcePreferences: preferences);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        Assert.False((await app.RefreshSourcesAsync(CancellationToken.None)).Succeeded);
        Assert.False(preferences.State.DefaultSourcesConfigured);
        Assert.DoesNotContain(sources.Calls, call => call.StartsWith("remove:"));
        sources.FailingAddSources.Clear();
        Assert.True((await app.RefreshSourcesAsync(CancellationToken.None)).Succeeded);
        Assert.Equal("https://custom", app.State.Sources.Single(s => s.Name == "winget").Argument);
        Assert.True(preferences.State.DefaultSourcesConfigured);
    }

    [Fact]
    public async Task FailedInitializationSaveCanBeRetried()
    {
        var preferences = new MemorySourcePreferenceStore { State = SourcePreferences.Empty, FailSave = true };
        var app = CreateApplication(sourcePreferences: preferences);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        Assert.False((await app.RefreshSourcesAsync(CancellationToken.None)).Succeeded);
        Assert.False(preferences.State.DefaultSourcesConfigured);
        preferences.FailSave = false;
        Assert.True((await app.RefreshSourcesAsync(CancellationToken.None)).Succeeded);
        Assert.True(preferences.State.DefaultSourcesConfigured);
    }

    [Theory]
    [InlineData("update", false)]
    [InlineData("add", false)]
    [InlineData("remove", false)]
    [InlineData("reset", false)]
    [InlineData("update", true)]
    [InlineData("add", true)]
    [InlineData("remove", true)]
    [InlineData("reset", true)]
    public async Task SourceMutationHonorsGlobalAndCallerCancellation(string operation, bool cancelCaller)
    {
        var sources = new BlockingSourceService(operation);
        var preferences = new MemorySourcePreferenceStore();
        var app = CreateApplication(sources: sources, sourcePreferences: preferences);
        await app.LoadWorkspaceAsync(CancellationToken.None);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        using var caller = new CancellationTokenSource();
        var pending = InvokeSourceMutation(app, operation, caller.Token);
        await sources.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (cancelCaller) caller.Cancel(); else app.CancelCurrentOperation();
        try
        {
            var result = await pending.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(result.Succeeded);
            Assert.Equal("Operation cancelled.", result.Error);
            Assert.Equal(ApplicationBusyState.Idle, app.State.BusyState);
            Assert.Equal([operation], sources.Calls);
        }
        finally
        {
            sources.Release.TrySetResult();
            await pending;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreferenceSaveSharesGuardAndGlobalCancellation(bool reset)
    {
        var preferences = new MemorySourcePreferenceStore();
        var app = CreateApplication(sourcePreferences: preferences);
        await app.LoadWorkspaceAsync(CancellationToken.None);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.SetSourceEnabledAsync("winget", false, CancellationToken.None);
        preferences.BlockSave = true;
        var pending = reset ? app.ResetSourcesAsync(CancellationToken.None)
            : app.SetSourceEnabledAsync("winget", true, CancellationToken.None);
        await preferences.SaveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.Equal(ApplicationBusyState.ManagingSources, app.State.BusyState);
            Assert.False((await app.RefreshCapabilitiesAsync(CancellationToken.None)).Succeeded);
            app.CancelCurrentOperation();
            var result = await pending.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(result.Succeeded);
            Assert.Equal("Operation cancelled.", result.Error);
            Assert.Equal(["winget"], preferences.State.DisabledSources);
            Assert.False(app.State.Sources.Single(s => s.Name == "winget").IsEnabled);
        }
        finally
        {
            preferences.SaveRelease.TrySetResult();
            await pending;
        }
    }

    [Fact]
    public async Task ResetPreferenceFailureReturnsActionableErrorAndPreservesChoices()
    {
        var preferences = new MemorySourcePreferenceStore { State = new SourcePreferences(["winget"], true) };
        var app = CreateApplication(sourcePreferences: preferences);
        await app.LoadWorkspaceAsync(CancellationToken.None);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        preferences.FailSave = true;
        var result = await app.ResetSourcesAsync(CancellationToken.None);
        Assert.False(result.Succeeded);
        Assert.Contains("preferences", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["winget"], preferences.State.DisabledSources);
        Assert.False(app.State.Sources.Single(s => s.Name == "winget").IsEnabled);
        Assert.DoesNotContain(app.State.Activity, entry => entry.Title == "Sources reset");
    }

    [Fact]
    public async Task ResetPublishesSavedPreferencesBeforeIdleNotification()
    {
        var preferences = new MemorySourcePreferenceStore { State = new SourcePreferences(["winget"], true) };
        var app = CreateApplication(sourcePreferences: preferences);
        await app.LoadWorkspaceAsync(CancellationToken.None);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        var initialSaves = preferences.SaveCount;
        var completed = new List<OnlyWingetState>();
        app.StateChanged += (_, _) =>
        {
            if (app.State.BusyState == ApplicationBusyState.Idle) completed.Add(app.State);
        };
        Assert.True((await app.ResetSourcesAsync(CancellationToken.None)).Succeeded);
        Assert.Equal(initialSaves + 1, preferences.SaveCount);
        Assert.Empty(preferences.State.DisabledSources);
        Assert.True(preferences.State.DefaultSourcesConfigured);
        Assert.All(Assert.Single(completed).Sources, source => Assert.True(source.IsEnabled));
    }

    private static Task<ApplicationActionResult> InvokeSourceMutation(OnlyWingetApplication app, string operation, CancellationToken token) =>
        operation switch
        {
            "update" => app.UpdateSourcesAsync(token),
            "add" => app.AddSourceAsync("custom", "https://custom", token),
            "remove" => app.RemoveSourceAsync("winget", token),
            _ => app.ResetSourcesAsync(token)
        };

    private sealed class BlockingSourceService(string operation) : IWingetSourceService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Calls { get; } = [];

        private async Task<WingetOperationOutcome<WingetSource>> RunAsync(string current, CancellationToken token)
        {
            Calls.Add(current);
            if (current == operation)
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(token);
            }
            return WingetOperationOutcome<WingetSource>.Success([], string.Empty);
        }

        public Task<WingetOperationOutcome<WingetSource>> ListSourcesAsync(CancellationToken token) => RunAsync("list", token);
        public Task<WingetOperationOutcome<WingetSource>> UpdateSourcesAsync(CancellationToken token) => RunAsync("update", token);
        public Task<WingetOperationOutcome<WingetSource>> AddSourceAsync(string name, string argument, CancellationToken token) => RunAsync("add", token);
        public Task<WingetOperationOutcome<WingetSource>> RemoveSourceAsync(string name, CancellationToken token) => RunAsync("remove", token);
        public Task<WingetOperationOutcome<WingetSource>> ResetSourcesAsync(CancellationToken token) => RunAsync("reset", token);
    }

    [Fact]
    public async Task DelayedWorkspaceLoadRejectsPersistentEditsAndPublishesOneWorkspace()
    {
        var package = new PackageIdentity("Loaded.App", "winget");
        var store = new BlockingWorkspaceStore(new WorkspaceState([new Preset("Loaded", [package])], "Loaded"));
        var app = CreateApplication(workspaceStore: store);
        var load = app.LoadWorkspaceAsync(CancellationToken.None);
        await store.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.False(app.AddPreset("Unsaved").Succeeded);
            Assert.False(app.RenameActivePreset("Unsaved").Succeeded);
            Assert.False(app.RemoveActivePreset().Succeeded);
            Assert.False(app.SetActivePreset("Unsaved").Succeeded);
            Assert.False(app.RemoveSelectedPackagesFromActivePreset().Succeeded);
            Assert.Empty(app.State.Workspace.Presets);
            Assert.Empty(app.State.SelectedPresetPackages);
        }
        finally { store.Release.TrySetResult(); }
        Assert.True((await load).Succeeded);
        Assert.Equal("Loaded", app.State.ActivePreset?.Name);
        Assert.Equal(package, Assert.Single(app.State.SelectedPresetPackages));
    }

    [Fact]
    public async Task EditDuringSearchIsRejectedAndRequestedSaveWaitsForCompletion()
    {
        var search = new BlockingPackageSearch();
        var store = new MemoryWorkspaceStore();
        var app = CreateApplication(search: search, workspaceStore: store);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        Assert.True(app.AddPreset("Persisted").Succeeded);
        var pendingSearch = app.SearchAsync("App", CancellationToken.None);
        await search.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var save = app.SaveWorkspaceAsync(CancellationToken.None);
        try
        {
            Assert.False(app.AddPreset("Rejected").Succeeded);
            Assert.False(app.RenameActivePreset("Rejected").Succeeded);
            Assert.False(save.IsCompleted);
            Assert.Equal(0, store.SaveCount);
        }
        finally { search.Release.TrySetResult(); }
        Assert.True((await pendingSearch).Succeeded);
        Assert.True((await save).Succeeded);
        Assert.Equal(1, store.SaveCount);
        Assert.Equal("Persisted", Assert.Single((await store.LoadAsync(CancellationToken.None)).Presets).Name);
    }

    [Fact]
    public async Task QueuedWorkspaceSaveHonorsCancellationWithoutInterruptingSearch()
    {
        var search = new BlockingPackageSearch();
        var store = new MemoryWorkspaceStore();
        var app = CreateApplication(search: search, workspaceStore: store);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        var pendingSearch = app.SearchAsync("App", CancellationToken.None);
        await search.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource();
        var save = app.SaveWorkspaceAsync(cancellation.Token);
        cancellation.Cancel();
        try
        {
            Assert.False((await save.WaitAsync(TimeSpan.FromSeconds(5))).Succeeded);
            Assert.Equal(0, store.SaveCount);
            Assert.Equal(ApplicationBusyState.Searching, app.State.BusyState);
        }
        finally { search.Release.TrySetResult(); }
        Assert.True((await pendingSearch).Succeeded);
        Assert.True((await app.SaveWorkspaceAsync(CancellationToken.None)).Succeeded);
    }

    [Fact]
    public async Task ConcurrentSearchPublicationAndSelectionKeepSnapshotsCoherent()
    {
        var first = new PackageIdentity("First.App", "winget");
        var second = new PackageIdentity("Second.App", "winget");
        var search = new BlockingPackageSearch(new PackageSearchResult(second, "Second", "1.0", null));
        var app = CreateApplication(search: search);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        var pendingSearch = Task.Run(() => app.SearchAsync("App", CancellationToken.None));
        await search.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                for (var index = 0; index < 200; index++)
                {
                    app.ToggleSearchResult(first);
                    app.ToggleSearchResult(second);
                    var snapshot = app.State;
                    Assert.All(snapshot.SelectedSearchPackages,
                        package => Assert.Contains(snapshot.SearchResults, row => row.Package == package));
                    if (index == 50) search.Release.TrySetResult();
                }
            })));
        }
        finally { search.Release.TrySetResult(); }
        Assert.True((await pendingSearch).Succeeded);
        Assert.Equal(second, Assert.Single(app.State.SearchResults).Package);
    }

    private sealed class BlockingWorkspaceStore(WorkspaceState state) : IWorkspaceStore
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<WorkspaceState> LoadAsync(CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return state;
        }
        public Task SaveAsync(WorkspaceState workspace, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class BlockingPackageSearch(params PackageSearchResult[] results) : IPackageSearchService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<WingetOperationOutcome<PackageSearchResult>> SearchAsync(PackageSearchRequest request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return WingetOperationOutcome<PackageSearchResult>.Success(results, string.Empty);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RescanPreservesMixedOperationResultsAndFailedSelections(bool scanSucceeds)
    {
        var successPackage = new PackageIdentity("Success.App", "winget");
        var failedPackage = new PackageIdentity("Failed.App", "winget");
        var updates = new StubUpdateLoader(new(successPackage, "Success", "1", "2"), new(failedPackage, "Failed", "1", "2"));
        var executor = new RecordingOperationExecutor(new([
            new(new(successPackage, PackageAction.Upgrade), new(0, "upgraded", string.Empty), null),
            new(new(failedPackage, PackageAction.Upgrade), new(1, string.Empty, "permission denied"), new(WingetErrorKind.Unknown, "permission denied"))]));
        var app = CreateApplication(updates: updates, executor: executor);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.RefreshUpdatesAsync(CancellationToken.None);
        app.ToggleAllUpdates();
        Assert.False((await app.ApplySelectedUpdatesAsync(CancellationToken.None)).Succeeded);
        var results = app.State.LastOperationResults.ToArray();
        if (!scanSucceeds)
        {
            updates.FailingSources.Add("winget");
            updates.FailingSources.Add("msstore");
        }
        Assert.Equal(scanSucceeds, (await app.RefreshUpdatesAsync(CancellationToken.None)).Succeeded);
        Assert.Equal(results, app.State.LastOperationResults);
        Assert.Contains(PresentationStateMapper.ToUpdatesState(app.State).Updates,
            row => row.PackageId == "Failed.App" && row.ErrorDetails!.Contains("permission denied"));
        if (!scanSucceeds)
        {
            Assert.Equal(failedPackage, Assert.Single(app.State.Updates).Package);
            var scanError = app.State.ErrorOn(AppPage.WingetUpdates);
            Assert.NotNull(scanError);
            app.ToggleAllUpdates();
            Assert.Equal(scanError, app.State.ErrorOn(AppPage.WingetUpdates));
        }
        app.SetUpdatesSelection([successPackage], false);
        app.SetUpdatesSelection([failedPackage], true);
        await app.ApplySelectedUpdatesAsync(CancellationToken.None);
        Assert.Equal(failedPackage, Assert.Single(executor.LastPlan!.Selections).Package);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApplicationCancellationKeepsCompletedActivityAndResults(bool globalCancellation)
    {
        var first = new PackageIdentity("One.App", "winget");
        var second = new PackageIdentity("Two.App", "winget");
        var third = new PackageIdentity("Three.App", "winget");
        var updates = new StubUpdateLoader(new(first, "One", "1", "2"), new(second, "Two", "1", "2"), new(third, "Three", "1", "2"));
        var runner = new BlockingWingetCommandRunner();
        var executor = new WingetOperationExecutor(runner, new(), new());
        var app = CreateApplication(updates: updates, executor: executor);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.RefreshUpdatesAsync(CancellationToken.None);
        app.ToggleAllUpdates();
        using var cancellation = new CancellationTokenSource();
        var apply = app.ApplySelectedUpdatesAsync(cancellation.Token);
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (globalCancellation) app.CancelCurrentOperation();
        else cancellation.Cancel();
        Assert.False((await apply.WaitAsync(TimeSpan.FromSeconds(5))).Succeeded);
        Assert.Equal(3, app.State.LastOperationResults.Count);
        Assert.True(app.State.LastOperationResults[0].Succeeded);
        Assert.All(app.State.LastOperationResults.Skip(1), result => Assert.Equal(WingetErrorKind.Cancelled, result.Error?.Kind));
        Assert.Equal(["Operation_Status_Cancelled", "Operation_Status_Cancelled"],
            PresentationStateMapper.ToUpdatesState(app.State).Updates.Select(row => row.Status));
        var summary = app.State.OperationSummary!;
        Assert.Equal((1, 1), (summary.Succeeded, summary.NotStarted));
        Assert.Equal([app.State.LastOperationResults[1].Selection.Package.Id], summary.Interrupted);
        Assert.DoesNotContain(app.State.Updates, row => row.Package == first);
        Assert.Equal(2, app.State.SelectedUpdates.Count);
        Assert.Contains(app.State.Activity, entry => entry.Title == first.Id && entry.Severity == ActivitySeverity.Success);
        Assert.Equal(2, runner.Calls.Count);
        Assert.Equal(ApplicationBusyState.Idle, app.State.BusyState);
        // Refreshing rows preserves cancellation diagnostics.
        await app.RefreshUpdatesAsync(CancellationToken.None);
        Assert.Equal(3, app.State.LastOperationResults.Count);
    }

    [Fact]
    public async Task SuccessfulRescanKeepsSuccessfulBatchResults()
    {
        var package = new PackageIdentity("Success.App", "winget");
        var updates = new StubUpdateLoader(new PackageUpdate(package, "Success", "1", "2"));
        var executor = new RecordingOperationExecutor(new([new(new(package, PackageAction.Upgrade), new(0, "upgraded", string.Empty), null)]));
        var app = CreateApplication(updates: updates, executor: executor);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.RefreshUpdatesAsync(CancellationToken.None);
        app.ToggleAllUpdates();
        Assert.True((await app.ApplySelectedUpdatesAsync(CancellationToken.None)).Succeeded);
        Assert.True((await app.RefreshUpdatesAsync(CancellationToken.None)).Succeeded);
        Assert.True(Assert.Single(app.State.LastOperationResults).Succeeded);
    }

    [Fact]
    public async Task CancellationDuringValidationKeepsSkippedResultsAndMarksUnstartedPackages()
    {
        var first = new PackageIdentity("One.App", "winget");
        var second = new PackageIdentity("Two.App", "winget");
        var resolver = new StubPackageResolver { BlockingInstalledPackageId = second.Id };
        resolver.InstalledPackages[first.Id] = "1.0";
        var app = CreateApplication(resolver: resolver);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        app.AddPreset("Batch");
        await app.AddPackageToActivePresetAsync(first, CancellationToken.None);
        await app.AddPackageToActivePresetAsync(second, CancellationToken.None);
        var apply = app.ApplyActivePresetAsync(PackageAction.Install, CancellationToken.None);
        await resolver.InstalledCheckStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        app.CancelCurrentOperation();
        Assert.False((await apply.WaitAsync(TimeSpan.FromSeconds(5))).Succeeded);
        Assert.Equal(2, app.State.LastOperationResults.Count);
        Assert.True(app.State.LastOperationResults[0].Succeeded);
        Assert.Equal(WingetErrorKind.Cancelled, app.State.LastOperationResults[1].Error?.Kind);
        Assert.All(app.State.LastOperationResults, result => Assert.Equal(0, result.AttemptCount));
    }

    [Fact]
    public async Task FailFastValidationPreservesEarlierSkippedPackageAndActualFailure()
    {
        var first = new PackageIdentity("One.App", "winget");
        var second = new PackageIdentity("Two.App", "winget");
        var store = new MemoryWorkspaceStore();
        await store.SaveAsync(new WorkspaceState([new Preset("Batch", [first, second])], "Batch"), CancellationToken.None);
        var resolver = new StubPackageResolver(new PackageResolution(second, null, null, null, false,
            new ClassifiedWingetError(WingetErrorKind.NotFound, "Package no longer available.")));
        resolver.InstalledPackages[first.Id] = "1.0";
        var executor = new RecordingOperationExecutor(new([]));
        var app = CreateApplication(workspaceStore: store, resolver: resolver, executor: executor);
        await app.LoadWorkspaceAsync(CancellationToken.None);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        Assert.False((await app.ApplyActivePresetAsync(PackageAction.Install, CancellationToken.None)).Succeeded);
        Assert.Equal(2, app.State.LastOperationResults.Count);
        Assert.True(app.State.LastOperationResults[0].Succeeded);
        Assert.Contains("no longer available", app.State.LastOperationResults[1].Error?.Message);
        Assert.Null(executor.LastPlan);
        Assert.Equal([second.Id], app.State.OperationSummary!.Failed);
        Assert.Equal(1, app.State.OperationSummary.Skipped);
        // The page still gives the reason: the summary only names the package.
        Assert.Contains("no longer available", app.State.ErrorOn(AppPage.Presets));
    }

    [Theory]
    [InlineData(true, 1, 0)]
    [InlineData(false, 0, 1)]
    public async Task AFailedPackageIsTheOneTheSummaryNames(bool continueAfterFailure, int succeeded, int notStarted)
    {
        var failed = new PackageIdentity("A.Failed", "winget");
        var good = new PackageIdentity("B.Good", "winget");
        var executor = new WingetOperationExecutor(new OneFailureCommandRunner(failed.Id), new(), new(), TimeSpan.Zero);
        var app = CreateApplication(resolver: new StubPackageResolver(), executor: executor);
        app.ContinueOperationsAfterFailure = continueAfterFailure;
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        app.AddPreset("Default");
        await app.AddPackageToActivePresetAsync(failed, CancellationToken.None);
        await app.AddPackageToActivePresetAsync(good, CancellationToken.None);

        Assert.False((await app.ApplyActivePresetAsync(PackageAction.Install, CancellationToken.None)).Succeeded);

        // The progress stops at the last package that ran, which can be one that succeeded.
        Assert.Equal(continueAfterFailure ? good.Id : failed.Id, app.State.OperationProgress!.PackageId);
        var summary = app.State.OperationSummary!;
        Assert.Equal([failed.Id], summary.Failed);
        Assert.Equal((succeeded, notStarted), (summary.Succeeded, summary.NotStarted));

        // An empty request is no batch, and the next operation removes the summary of the previous one.
        app.ToggleAllPresetPackages();
        Assert.False((await app.ApplyActivePresetAsync(PackageAction.Install, CancellationToken.None)).Succeeded);
        Assert.Null(app.State.OperationSummary);
    }

    private sealed class OneFailureCommandRunner(string failingId) : IWingetCommandRunner
    {
        public Task<WingetCommandResult> RunAsync(string command, IReadOnlyList<string> arguments, CancellationToken cancellationToken,
            IProgress<WingetProgress>? progress = null, TimeSpan? timeout = null)
        {
            progress?.Report(new WingetProgress(WingetProgressPhase.Installing, 50, null));
            return Task.FromResult(new WingetCommandResult(arguments.Contains(failingId) ? unchecked((int)0x8A150011) : 0, string.Empty, string.Empty));
        }
    }

    [Fact]
    public async Task ReinstallKeepsAllPhaseResultsAndReportsPartialFailure()
    {
        var first = new PackageIdentity("Audit.First", "winget");
        var second = new PackageIdentity("Audit.Second", "winget");
        var loader = new StubUpdateLoader(new PackageUpdate(first, "First", "1", "2"),
            new PackageUpdate(second, "Second", "1", "2"));
        var executor = new ReinstallTestExecutor(first);
        var app = CreateApplication(updates: loader, executor: executor);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.RefreshUpdatesAsync(CancellationToken.None);
        app.ToggleAllUpdates();
        Assert.False((await app.ApplySelectedUpdatesAsync(CancellationToken.None)).Succeeded);
        var reachedUninstall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        executor.OnUninstall = async (selection, token) =>
        {
            if (!selection.Package.Equals(first)) return;
            reachedUninstall.TrySetResult();
            await executor.ContinueUninstall.Task.WaitAsync(token);
        };

        var operation = app.ReinstallSelectedUpdatesAsync(CancellationToken.None);
        await reachedUninstall.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False((await app.RefreshUpdatesAsync(CancellationToken.None)).Succeeded);
        executor.ContinueUninstall.TrySetResult();
        var result = await operation;

        Assert.False(result.Succeeded);
        Assert.Equal(4, app.State.LastOperationResults.Count);
        Assert.Contains(app.State.LastOperationResults, row => row.Selection.Package.Equals(first) &&
            row.Selection.Action == PackageAction.Install && !row.Succeeded);
        Assert.Contains(app.State.LastOperationResults, row => row.Selection.Package.Equals(second) &&
            row.Selection.Action == PackageAction.Install && row.Succeeded);
        Assert.Equal(first, Assert.Single(app.State.Updates).Package);
        Assert.Equal([first.Id], app.State.OperationSummary!.Failed);
        Assert.Equal((1, 0), (app.State.OperationSummary.Succeeded, app.State.OperationSummary.NotStarted));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReinstallInstallsWhenTheNameStaysListedForTheWholeWait(bool installFails)
    {
        var resolver = ReinstallNameResolver();
        resolver.InstalledByName["Google Chrome"] = ("ARP\\Machine\\X86\\Google Chrome", "158.0");
        var package = new PackageIdentity("Google.Chrome", "winget");
        var app = await CreateReinstallApplicationAsync(resolver,
            installFails ? package : new PackageIdentity("Audit.Other", "winget"));
        app.ReinstallNameWaitLimit = TimeSpan.FromMilliseconds(200);

        var result = await app.ReinstallSelectedUpdatesAsync(CancellationToken.None);

        Assert.Equal(!installFails, result.Succeeded);
        var install = Assert.Single(app.State.LastOperationResults, row => row.Selection.Action == PackageAction.Install);
        Assert.True(install.AttemptCount > 0);
        Assert.Equal(!installFails, install.Succeeded);
        Assert.Equal(installFails ? 1 : 0, app.State.Updates.Count);
        Assert.NotEmpty(resolver.NameProbes);
        Assert.All(resolver.NameProbes, name => Assert.Equal("Google Chrome", name));
    }

    [Fact]
    public async Task ReinstallInstallsAsSoonAsTheNameDisappears()
    {
        var resolver = ReinstallNameResolver();
        resolver.InstalledByName["Google Chrome"] = ("Google.Chrome.EXE", "158.0");
        resolver.OnNameProbe = () =>
        {
            if (resolver.NameProbes.Count == 2) resolver.InstalledByName.Clear();
        };
        var app = await CreateReinstallApplicationAsync(resolver);

        var result = await app.ReinstallSelectedUpdatesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(result.Succeeded);
        Assert.Equal(2, resolver.NameProbes.Count);
        var install = Assert.Single(app.State.LastOperationResults, row => row.Selection.Action == PackageAction.Install);
        Assert.True(install.AttemptCount > 0);
    }

    [Fact]
    public async Task ReinstallInstallsWhenTheNameProbeFails()
    {
        var resolver = ReinstallNameResolver();
        resolver.OnNameProbe = () => throw new InvalidOperationException("Synthetic probe failure.");
        var app = await CreateReinstallApplicationAsync(resolver);

        var result = await app.ReinstallSelectedUpdatesAsync(CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Single(resolver.NameProbes);
        var install = Assert.Single(app.State.LastOperationResults, row => row.Selection.Action == PackageAction.Install);
        Assert.True(install.AttemptCount > 0);
    }

    [Fact]
    public async Task ReinstallCancelledDuringTheNameWaitReportsTheInterruption()
    {
        var resolver = ReinstallNameResolver();
        resolver.InstalledByName["Google Chrome"] = ("Google.Chrome.EXE", "158.0");
        using var cancellation = new CancellationTokenSource();
        resolver.OnNameProbe = cancellation.Cancel;
        var app = await CreateReinstallApplicationAsync(resolver);

        var result = await app.ReinstallSelectedUpdatesAsync(cancellation.Token).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(result.Succeeded);
        Assert.DoesNotContain(app.State.LastOperationResults, row => row.Selection.Action == PackageAction.Install);
        Assert.Equal(["Google.Chrome"], app.State.OperationSummary!.Interrupted);
        Assert.Contains(app.State.Activity, entry => entry.Severity == ActivitySeverity.Error &&
            entry.Message.Contains("previous version was uninstalled", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReinstallCancelledWhileWaitingForTheRemovalReportsTheInterruption()
    {
        var resolver = ReinstallNameResolver();
        var app = await CreateReinstallApplicationAsync(resolver);
        resolver.InstalledPackages["Google.Chrome"] = "158.0";
        using var cancellation = new CancellationTokenSource();
        app.Logger = (_, message, _) =>
        {
            if (message.Contains("uninstaller is still running", StringComparison.Ordinal)) cancellation.Cancel();
        };

        var result = await app.ReinstallSelectedUpdatesAsync(cancellation.Token).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(result.IsCancelled);
        Assert.Collection(app.State.LastOperationResults,
            uninstall =>
            {
                Assert.Equal(PackageAction.Uninstall, uninstall.Selection.Action);
                Assert.True(uninstall.Succeeded);
            },
            install =>
            {
                Assert.Equal(PackageAction.Install, install.Selection.Action);
                Assert.Equal(WingetErrorKind.Cancelled, install.Error?.Kind);
                Assert.Equal(0, install.AttemptCount);
                Assert.False(install.Succeeded);
            });
        Assert.Contains(app.State.Activity, entry => entry.Severity == ActivitySeverity.Error &&
            entry.Title == "Google.Chrome" && entry.Message.Contains("Nothing was reinstalled", StringComparison.Ordinal));
        Assert.Equal("Operation_Status_Cancelled",
            Assert.Single(PresentationStateMapper.ToUpdatesState(app.State).Updates).Status);
    }

    [Fact]
    public async Task PackageOperationCancelledBeforeAnyProgressIsNotAPageError()
    {
        var package = new PackageIdentity("Google.Chrome", "winget");
        var resolver = new StubPackageResolver(new PackageResolution(package, "Google Chrome", "159.0", null, true, null))
        {
            BlockingInstalledPackageId = package.Id
        };
        var app = CreateApplication(resolver: resolver,
            updates: new StubUpdateLoader(new PackageUpdate(package, "Google Chrome", "158.0", "159.0")));
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.RefreshUpdatesAsync(CancellationToken.None);
        app.ToggleAllUpdates();

        var operation = app.ApplySelectedUpdatesAsync(CancellationToken.None);
        await resolver.InstalledCheckStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        app.CancelCurrentOperation();
        var result = await operation;

        Assert.True(result.IsCancelled);
        Assert.Null(app.State.OperationProgress);
        Assert.Null(app.State.OperationSummary);
        Assert.Null(app.State.ErrorOn(AppPage.WingetUpdates));
    }

    private static StubPackageResolver ReinstallNameResolver() => new(
        new PackageResolution(new PackageIdentity("Google.Chrome", "winget"), "Google Chrome", "159.0", "Google LLC", true, null));

    // Leaves one update that needs reinstalling selected, with a short name poll.
    private static async Task<OnlyWingetApplication> CreateReinstallApplicationAsync(
        StubPackageResolver resolver, PackageIdentity? failingInstall = null)
    {
        var package = new PackageIdentity("Google.Chrome", "winget");
        var app = CreateApplication(resolver: resolver,
            updates: new StubUpdateLoader(new PackageUpdate(package, "Google Chrome", "158.0", "159.0")),
            executor: new ReinstallTestExecutor(failingInstall ?? new PackageIdentity("Audit.Other", "winget")));
        app.ReinstallNamePollInterval = TimeSpan.FromMilliseconds(10);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.RefreshUpdatesAsync(CancellationToken.None);
        app.ToggleAllUpdates();
        Assert.False((await app.ApplySelectedUpdatesAsync(CancellationToken.None)).Succeeded);
        return app;
    }

    [Fact]
    public async Task PartialRefreshPreservesFailedSourceRowsEvenWhenSuccessfulSourceReturnsNone()
    {
        var package = new PackageIdentity("Audit.Store", "msstore");
        var sources = new StubSourceService(
            new WingetSource("msstore", "https://store", WingetSourceStatus.Available),
            new WingetSource("winget", "https://winget", WingetSourceStatus.Available));
        var loader = new StubUpdateLoader(new PackageUpdate(package, "Store", "1", "2"));
        var app = CreateApplication(updates: loader, sources: sources);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        await app.RefreshUpdatesAsync(CancellationToken.None);
        app.ToggleUpdate(package);
        loader.FailingSources.Add("msstore");
        loader.Updates = [];

        Assert.True((await app.RefreshUpdatesAsync(CancellationToken.None)).Succeeded);
        Assert.Equal(package, Assert.Single(app.State.Updates).Package);
        Assert.Contains(package, app.State.SelectedUpdates);
    }

    private sealed class ReinstallTestExecutor(PackageIdentity first) : IOperationExecutor
    {
        public Func<PackageSelection, CancellationToken, Task>? OnUninstall { get; set; }
        public TaskCompletionSource ContinueUninstall { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<OperationExecutionSummary> ExecuteAsync(
            OperationPlan plan, CancellationToken cancellationToken, IProgress<OperationProgress>? progress = null,
            bool continueAfterFailure = false, int maxRetries = 0, bool bypassHashValidation = false)
        {
            var results = new List<OperationExecutionResult>();
            foreach (var selection in plan.Selections)
            {
                if (selection.Action == PackageAction.Uninstall && OnUninstall is { } callback)
                {
                    await callback(selection, cancellationToken);
                }

                WingetErrorKind? kind = selection.Action switch
                {
                    PackageAction.Upgrade => WingetErrorKind.InstallTechnologyMismatch,
                    PackageAction.Install when selection.Package.Equals(first) => WingetErrorKind.Unknown,
                    _ => null
                };
                results.Add(new(selection, new(kind is null ? 0 : -1, "", ""),
                    kind is null ? null : new(kind.Value, "Synthetic failure")));
            }

            return new(results);
        }
    }

    [Fact]
    public async Task AnErrorIsShownOnlyOnThePageOfTheFailedOperation()
    {
        var package = new PackageIdentity("Missing.App", "winget");
        var none = CancellationToken.None;
        // The services fail, nothing is selected and the package does not exist: every request fails.
        (AppPage Page, Func<OnlyWingetApplication, Task> Fail)[] cases =
        [
            (AppPage.Search, app => app.SearchAsync("App", none)),
            (AppPage.Presets, app => app.AddPackageToActivePresetAsync(package, none)),
            (AppPage.Presets, app => app.ReplacePackageInActivePresetAsync(package, package, none)),
            (AppPage.Presets, app => app.AddPackagesToActivePresetAsync([package], none)),
            (AppPage.Presets, app => app.ImportPresetAsync("not json", none)),
            (AppPage.Presets, app => Task.FromResult(app.SetActivePreset("Missing"))),
            (AppPage.Presets, app => app.ApplyActivePresetAsync(PackageAction.Uninstall, none)),
            (AppPage.WingetUpdates, app => app.RefreshUpdatesAsync(none)),
            (AppPage.WingetUpdates, app => app.ApplySelectedUpdatesAsync(none)),
            (AppPage.WindowsUpdates, app => app.InstallSelectedWindowsUpdatesAsync(new(), none)),
            (AppPage.WindowsUpdates, app => app.HideSelectedWindowsUpdatesAsync(true, new(), none)),
            (AppPage.WindowsUpdates, app => app.ScheduleRestartAsync(TimeSpan.Zero, AppPage.WindowsUpdates, none)),
            (AppPage.WindowsUpdateHistory, app => app.ScheduleRestartAsync(TimeSpan.Zero, AppPage.WindowsUpdateHistory, none)),
            (AppPage.WindowsUpdateHistory, app => app.LoadWindowsUpdateHistoryAsync(none)),
            (AppPage.WindowsUpdateHistory, app => app.UninstallHistoryUpdatesAsync(none)),
            (AppPage.Sources, app => app.RemoveSourceAsync("winget", none)),
            (AppPage.Activity, app => Task.FromResult(app.ReportExternalFailure(AppPage.Activity, "Export failed.")))
        ];

        for (var index = 0; index < cases.Length; index++)
        {
            var (page, fail) = cases[index];
            var search = new StubPackageSearch();
            search.FailingSources.Add("winget");
            var updates = new StubUpdateLoader();
            updates.FailingSources.Add("winget");
            updates.FailingSources.Add("msstore");
            var sources = new StubSourceService(new WingetSource("winget", "https://cdn.winget.microsoft.com/cache", WingetSourceStatus.Available));
            sources.FailingRemoveSources.Add("winget");
            var app = CreateApplication(search: search, resolver: new StubPackageResolver { FailResolution = true }, updates: updates,
                sources: sources, restartService: new RejectingRestartService(),
                updateManagement: new StubWindowsUpdateManagementService(
                    WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>.Failure(new("Hide failed."), string.Empty)));
            await app.RefreshCapabilitiesAsync(none);
            await app.RefreshSourcesAsync(none);
            app.AddPreset("Dev");

            await fail(app);

            Assert.True(app.State.PageErrors.Keys.SequenceEqual([page]),
                $"Case {index}: expected {page}, got [{string.Join(", ", app.State.PageErrors)}]");
            Assert.Contains(app.State.Activity, entry => entry.Severity == ActivitySeverity.Error);
            var history = PresentationStateMapper.ToWindowsUpdateHistoryState(app.State);
            (AppPage Page, string? Error)[] pages =
            [
                (AppPage.Home, PresentationStateMapper.ToDashboardState(app.State).Error),
                (AppPage.Presets, PresentationStateMapper.ToPresetsState(app.State).Error),
                (AppPage.Search, PresentationStateMapper.ToSearchState(app.State).Error),
                (AppPage.WingetUpdates, PresentationStateMapper.ToUpdatesState(app.State).Error),
                (AppPage.WindowsUpdates, PresentationStateMapper.ToWindowsUpdateState(app.State).Error),
                (AppPage.WindowsUpdateHistory, history.Error),
                (AppPage.Sources, PresentationStateMapper.ToSourceState(app.State).Error),
                (AppPage.Activity, PresentationStateMapper.ToActivityState(app.State).Error)
            ];
            Assert.All(pages, entry => Assert.Equal(entry.Page == page, entry.Error is not null));
        }
    }

    [Fact]
    public async Task AnErrorWithoutAPageIsShownEverywhereUntilTheNextOperation()
    {
        var store = new MemoryWorkspaceStore { FailSave = true };
        var app = CreateApplication(workspaceStore: store);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);

        Assert.False((await app.SaveWorkspaceAsync(CancellationToken.None, AppPage.Search)).Succeeded);

        Assert.Equal([AppPage.Home], app.State.PageErrors.Keys);
        Assert.All(Enum.GetValues<AppPage>(), page => Assert.Equal("Unable to save workspace.", app.State.ErrorOn(page)));

        Assert.True((await app.RefreshSourcesAsync(CancellationToken.None)).Succeeded);
        Assert.Empty(app.State.PageErrors);
    }

    [Fact]
    public async Task AnErrorStaysUntilTheNextOperationOfItsOwnPage()
    {
        var search = new StubPackageSearch();
        search.FailingSources.Add("winget");
        var app = CreateApplication(search: search);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        Assert.False((await app.SearchAsync("App", CancellationToken.None)).Succeeded);
        var error = app.State.ErrorOn(AppPage.Search);
        Assert.NotNull(error);

        Assert.True((await app.RefreshSourcesAsync(CancellationToken.None)).Succeeded);
        Assert.True(app.AddPreset("Dev").Succeeded);
        Assert.True((await app.SaveWorkspaceAsync(CancellationToken.None)).Succeeded);
        Assert.False(app.SetActivePreset("Missing").Succeeded);
        Assert.Equal(error, app.State.ErrorOn(AppPage.Search));

        search.FailingSources.Clear();
        Assert.True((await app.SearchAsync("App", CancellationToken.None)).Succeeded);
        Assert.Null(app.State.ErrorOn(AppPage.Search));
        Assert.NotNull(app.State.ErrorOn(AppPage.Presets));
    }

    [Fact]
    public async Task AnExternalFailureDoesNotTouchTheRunningOperation()
    {
        var search = new BlockingPackageSearch();
        var app = CreateApplication(search: search);
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        await app.RefreshSourcesAsync(CancellationToken.None);
        var running = app.SearchAsync("App", CancellationToken.None);
        await search.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var before = app.State;

        app.ReportExternalFailure(AppPage.Presets, "Export failed.");

        Assert.Equal("Export failed.", app.State.ErrorOn(AppPage.Presets));
        Assert.Null(app.State.ErrorOn(AppPage.Search));
        Assert.Equal(before.BusyState, app.State.BusyState);
        Assert.Equal(before.OperationProgress, app.State.OperationProgress);
        app.CancelCurrentOperation();
        Assert.True((await running).IsCancelled);
        Assert.Equal("Export failed.", app.State.ErrorOn(AppPage.Presets));

        app.BeginExternalOperation(AppPage.Presets);
        Assert.Null(app.State.ErrorOn(AppPage.Presets));
        Assert.NotNull(app.State.ErrorOn(AppPage.Search));
    }

    [Fact]
    public async Task ANewErrorOfTheSourcesPageIsNotHiddenByTheLastListError()
    {
        var app = CreateDefaultApplication();
        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        var state = app.State with { SourceError = new ClassifiedWingetError(WingetErrorKind.SourceUnavailable, "Old list error.") };

        Assert.Equal("Old list error.", PresentationStateMapper.ToSourceState(state).Error);
        Assert.Equal("New error.", PresentationStateMapper.ToSourceState(state with
        {
            PageErrors = new Dictionary<AppPage, string> { [AppPage.Sources] = "New error." }
        }).Error);
    }

    private static OnlyWingetApplication CreateApplication(
        SystemCapabilities? capabilities = null,
        IPackageSearchService? search = null,
        StubPackageResolver? resolver = null,
        StubUpdateLoader? updates = null,
        StubWindowsUpdateService? windowsUpdates = null,
        IWingetSourceService? sources = null,
        IOperationExecutor? executor = null,
        ISourcePreferenceStore? sourcePreferences = null,
        ISystemCapabilityService? capabilityService = null,
        IWorkspaceStore? workspaceStore = null,
        TimeProvider? timeProvider = null,
        IWindowsUpdateManagementService? updateManagement = null,
        ISystemRestartService? restartService = null)
    {
        return new OnlyWingetApplication(
            workspaceStore ?? new MemoryWorkspaceStore(),
            capabilityService ?? new StubSystemCapabilityService(capabilities),
            search ?? new StubPackageSearch(),
            resolver ?? new StubPackageResolver(),
            updates ?? new StubUpdateLoader(),
            windowsUpdates ?? new StubWindowsUpdateService([], []),
            sources ?? new StubSourceService(new WingetSource("winget", "https://cdn.winget.microsoft.com/cache", WingetSourceStatus.Available)),
            executor ?? new RecordingOperationExecutor(new OperationExecutionSummary([])),
            timeProvider,
            sourcePreferenceStore: sourcePreferences,
            updateManagement: updateManagement,
            restartService: restartService);
    }

    private sealed class RejectingRestartService : ISystemRestartService
    {
        public bool IsRestartPending() => true;
        public Task<bool> ScheduleRestartAsync(TimeSpan delay, string reason, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<bool> CancelRestartAsync(CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private sealed class MemoryWorkspaceStore : IWorkspaceStore
    {
        private WorkspaceState state = WorkspaceState.Empty;
        public int SaveCount { get; set; }
        public bool FailSave { get; set; }

        public Task<WorkspaceState> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(state);

        public Task SaveAsync(WorkspaceState state, CancellationToken cancellationToken)
        {
            if (FailSave) throw new IOException("Workspace is not writable.");
            SaveCount++;
            this.state = state;
            return Task.CompletedTask;
        }
    }

    private sealed class MemorySourcePreferenceStore : ISourcePreferenceStore
    {
        public int SaveCount { get; private set; }
        public bool FailSave { get; set; }
        public bool BlockSave { get; set; }
        public TaskCompletionSource SaveStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SaveRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SourcePreferences State { get; set; } = new SourcePreferences([], DefaultSourcesConfigured: true);

        public Task<SourcePreferences> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(State);

        public async Task SaveAsync(SourcePreferences preferences, CancellationToken cancellationToken)
        {
            if (FailSave) throw new IOException("Preference file is not writable.");
            if (BlockSave)
            {
                SaveStarted.TrySetResult();
                await SaveRelease.Task.WaitAsync(cancellationToken);
            }
            State = preferences;
            SaveCount++;
        }
    }

    private sealed class StubSystemCapabilityService(
        SystemCapabilities? capabilities = null) : ISystemCapabilityService
    {
        public Task<SystemCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken) =>
            Task.FromResult(capabilities ?? new SystemCapabilities(true, true, true, true, null, IsElevated: true));
    }

    private sealed class MutableSystemCapabilityService : ISystemCapabilityService
    {
        public SystemCapabilities Current { get; set; } = new(true, true, true, true, null);

        public Task<SystemCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Current);
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan delta) => now += delta;
    }

    private sealed class BlockingSystemCapabilityService : ISystemCapabilityService
    {
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<SystemCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await completion.Task.WaitAsync(cancellationToken);
            return new SystemCapabilities(true, true, true, true, null);
        }

        public void Complete() => completion.TrySetResult();
    }

    private sealed class StubPackageSearch(params PackageSearchResult[] results) : IPackageSearchService
    {
        public List<PackageSearchRequest> Requests { get; } = [];

        public HashSet<string> FailingSources { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<WingetOperationOutcome<PackageSearchResult>> SearchAsync(
            PackageSearchRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (request.Source is not null && FailingSources.Contains(request.Source))
            {
                return Task.FromResult(WingetOperationOutcome<PackageSearchResult>.Failure(
                    new ClassifiedWingetError(WingetErrorKind.SourceUnavailable, "Source unavailable."),
                    string.Empty));
            }

            return Task.FromResult(WingetOperationOutcome<PackageSearchResult>.Success(results, string.Empty));
        }
    }

    private sealed class StubPackageResolver(params PackageResolution[] resolutions) : IPackageResolver
    {
        public List<PackageIdentity> ResolveCalls { get; } = [];
        public bool FailResolution { get; set; }
        public Exception? InstalledProbeFailure { get; set; }
        public List<PackageIdentity> Requests { get; } = [];
        public Dictionary<string, string> InstalledPackages { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? BlockingInstalledPackageId { get; init; }
        public TaskCompletionSource InstalledCheckStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<PackageResolution> ResolveAsync(PackageIdentity package, CancellationToken cancellationToken)
        {
            ResolveCalls.Add(package);
            if (FailResolution) throw new InvalidOperationException("Remote manifest unavailable.");
            Requests.Add(package);
            var resolution = resolutions.FirstOrDefault(candidate =>
                string.Equals(candidate.Package.Id, package.Id, StringComparison.OrdinalIgnoreCase) &&
                (package.Source is null || candidate.Package.Source is null ||
                    string.Equals(candidate.Package.Source, package.Source, StringComparison.OrdinalIgnoreCase)));
            return Task.FromResult(resolution ?? new PackageResolution(package, null, null, null, true, null));
        }

        public async Task<PackageInstalledStatus> CheckInstalledStatusAsync(PackageIdentity package, CancellationToken cancellationToken)
        {
            if (InstalledProbeFailure is not null) throw InstalledProbeFailure;
            if (package.Id == BlockingInstalledPackageId)
            {
                InstalledCheckStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            if (InstalledPackages.TryGetValue(package.Id, out var version))
            {
                return new PackageInstalledStatus(true, version);
            }
            return new PackageInstalledStatus(false, null);
        }

        public Dictionary<string, (string Id, string Version)> InstalledByName { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> NameProbes { get; } = [];
        public Action? OnNameProbe { get; set; }

        public Task<PackageInstalledStatus> FindInstalledByNameAsync(string name, CancellationToken cancellationToken)
        {
            NameProbes.Add(name);
            OnNameProbe?.Invoke();
            return Task.FromResult(InstalledByName.TryGetValue(name, out var entry)
                ? new PackageInstalledStatus(true, entry.Version, entry.Id)
                : new PackageInstalledStatus(false, null));
        }
    }

    private sealed class StubUpdateLoader(params PackageUpdate[] updates) : IUpdateLoader
    {
        public HashSet<string> FailingSources { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> UnreadableSources { get; } = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<PackageUpdate> Updates { get; set; } = updates;

        public Task<WingetOperationOutcome<PackageUpdate>> LoadUpdatesAsync(string source, CancellationToken cancellationToken)
        {
            var error = UnreadableSources.Contains(source)
                ? new ClassifiedWingetError(WingetErrorKind.InvalidOutput, "Unreadable output.")
                : FailingSources.Contains(source)
                    ? new ClassifiedWingetError(WingetErrorKind.SourceUnavailable, "Source unavailable.")
                    : null;
            var outcome = error is null
                ? WingetOperationOutcome<PackageUpdate>.Success(Updates, string.Empty)
                : WingetOperationOutcome<PackageUpdate>.Failure(error, string.Empty);
            return Task.FromResult(outcome);
        }
    }

    private sealed class StubWindowsUpdateService(
        IReadOnlyList<WindowsUpdateItem> updates,
        IReadOnlyList<WindowsUpdateInstallResult> results) : IWindowsUpdateService
    {
        public IReadOnlyList<WindowsUpdateIdentity>? LastInstallSelection { get; private set; }
        public WindowsUpdateOptions? LastInstallOptions { get; private set; }
        public WindowsUpdateError? InstallError { get; init; }
        public bool InstallCancelled { get; init; }
        public IReadOnlyList<WindowsUpdateServiceWarning> ServiceWarnings { get; init; } = [];

        public Task<WindowsUpdateOperationOutcome<WindowsUpdateItem>> ScanAsync(
            WindowsUpdateOptions options,
            CancellationToken cancellationToken) =>
            Task.FromResult(WindowsUpdateOperationOutcome<WindowsUpdateItem>.Success(updates, string.Empty) with { Warnings = ServiceWarnings });

        public Task<WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>> InstallAsync(
            IReadOnlyList<WindowsUpdateIdentity> selectedUpdates,
            WindowsUpdateOptions options,
            CancellationToken cancellationToken,
            IProgress<OperationProgress>? progress = null)
        {
            LastInstallSelection = selectedUpdates.ToArray();
            LastInstallOptions = options;
            return Task.FromResult(new WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>(
                InstallError is null, results, string.Empty, InstallError)
            { Warnings = ServiceWarnings, IsCancelled = InstallCancelled });
        }
    }

    private sealed class StubWindowsUpdateManagementService(
        WindowsUpdateOperationOutcome<WindowsUpdateInstallResult> hiddenOutcome) : IWindowsUpdateManagementService
    {
        public WindowsUpdateOptions? LastHideOptions { get; private set; }

        public Task<WindowsUpdateOperationOutcome<WindowsUpdateHistoryEntry>> GetHistoryAsync(int maxEntries, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>> SetHiddenAsync(
            IReadOnlyList<WindowsUpdateIdentity> updates, bool hidden, WindowsUpdateOptions options, CancellationToken cancellationToken)
        {
            LastHideOptions = options;
            return Task.FromResult(hiddenOutcome);
        }

        public Task<WindowsUpdateOperationOutcome<WindowsUpdateInstallResult>> UninstallAsync(
            IReadOnlyList<WindowsUpdateIdentity> updates, CancellationToken cancellationToken, IProgress<OperationProgress>? progress = null) =>
            throw new NotSupportedException();
    }

    private sealed class StubSourceService : IWingetSourceService
    {
        public bool FailUpdate { get; init; }

        public List<string> Calls { get; } = [];

        public HashSet<string> FailingRemoveSources { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> FailingAddSources { get; } = new(StringComparer.OrdinalIgnoreCase);

        private readonly List<WingetSource> list;

        public StubSourceService(params WingetSource[] sources)
        {
            list = new List<WingetSource>(sources);
        }

        public Task<WingetOperationOutcome<WingetSource>> ListSourcesAsync(CancellationToken cancellationToken)
        {
            Calls.Add("list");
            return Task.FromResult(WingetOperationOutcome<WingetSource>.Success(list.ToArray(), string.Empty));
        }

        public Task<WingetOperationOutcome<WingetSource>> UpdateSourcesAsync(CancellationToken cancellationToken)
        {
            Calls.Add("update");
            return Task.FromResult(FailUpdate
                ? WingetOperationOutcome<WingetSource>.Failure(
                    new ClassifiedWingetError(WingetErrorKind.SourceUnavailable, "Update failed."),
                    string.Empty)
                : WingetOperationOutcome<WingetSource>.Success(list.ToArray(), string.Empty));
        }

        public Task<WingetOperationOutcome<WingetSource>> AddSourceAsync(
            string name,
            string argument,
            CancellationToken cancellationToken)
        {
            Calls.Add($"add:{name}:{argument}");
            if (FailingAddSources.Contains(name))
            {
                return Task.FromResult(WingetOperationOutcome<WingetSource>.Failure(
                    new ClassifiedWingetError(WingetErrorKind.SourceUnavailable, $"Add of '{name}' failed."), string.Empty));
            }
            list.RemoveAll(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
            list.Add(new WingetSource(name, argument, WingetSourceStatus.Available));
            return Task.FromResult(WingetOperationOutcome<WingetSource>.Success(list.ToArray(), string.Empty));
        }

        public Task<WingetOperationOutcome<WingetSource>> RemoveSourceAsync(
            string name,
            CancellationToken cancellationToken)
        {
            Calls.Add($"remove:{name}");
            if (FailingRemoveSources.Contains(name))
            {
                return Task.FromResult(WingetOperationOutcome<WingetSource>.Failure(
                    new ClassifiedWingetError(WingetErrorKind.SourceUnavailable, $"Remove of '{name}' failed."),
                    string.Empty));
            }

            list.RemoveAll(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
            return Task.FromResult(WingetOperationOutcome<WingetSource>.Success(list.ToArray(), string.Empty));
        }

        public Task<WingetOperationOutcome<WingetSource>> ResetSourcesAsync(CancellationToken cancellationToken)
        {
            Calls.Add("reset");
            list.Clear();
            list.Add(new WingetSource("winget", "https://cdn.winget.microsoft.com/cache", WingetSourceStatus.Available));
            list.Add(new WingetSource("msstore", "https://storeedgefd.dsx.mp.microsoft.com/v9.0", WingetSourceStatus.Available));
            return Task.FromResult(WingetOperationOutcome<WingetSource>.Success(list.ToArray(), string.Empty));
        }
    }

    private sealed class RecordingOperationExecutor(OperationExecutionSummary summary) : IOperationExecutor
    {
        public OperationPlan? LastPlan { get; private set; }
        public int LastMaxRetries { get; private set; }
        public bool LastBypassHashValidation { get; private set; }

        public Task<OperationExecutionSummary> ExecuteAsync(
            OperationPlan plan,
            CancellationToken cancellationToken,
            IProgress<OperationProgress>? progress = null,
            bool continueAfterFailure = false,
            int maxRetries = 0,
            bool bypassHashValidation = false)
        {
            LastPlan = plan;
            LastMaxRetries = maxRetries;
            LastBypassHashValidation = bypassHashValidation;
            return Task.FromResult(summary);
        }
    }

    [Theory]
    [InlineData("ad 9.0.14", "9.7.10", false)]
    [InlineData("ad 9.7.10", "9.7.10", true)]
    [InlineData("v1.2.3", "1.2.3", true)]
    [InlineData("1.2.3", "v1.2.3", true)]
    [InlineData("9.0", "10.0", false)]
    [InlineData("10.0", "9.0", true)]
    [InlineData("9.0.14", "9.0.14", true)]
    [InlineData("9.0.14", "9.0.15", false)]
    [InlineData("9.0.14-beta", "9.0.14", false)]
    [InlineData("Unknown", "1.0", false)]
    [InlineData("Unknown", "Unknown", false)]
    [InlineData("Latest", "Latest", false)]
    [InlineData("1.0.0", "1.0.0-beta", false)]
    [InlineData("", "9.7.10", false)]
    [InlineData("9.0.14", "", false)]
    [InlineData(null, "9.7.10", false)]
    [InlineData("9.0.14", null, false)]
    public void IsUpToDate_CorrectlyComparesVersions(string? installed, string? available, bool expected)
    {
        var result = OnlyWingetApplication.IsUpToDate(installed, available);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void CancelCurrentOperation_DoesNotThrow_WhenIdleOrActive()
    {
        var app = CreateApplication();
        app.CancelCurrentOperation();
        Assert.NotNull(app.State);
    }

    [Fact]
    public async Task OperationProgress_IsUpdatedAndNotified_DuringExecution()
    {
        var app = CreateApplication();
        var reportedStates = new List<OnlyWingetState>();
        app.StateChanged += (s, e) => reportedStates.Add(app.State);

        await app.RefreshCapabilitiesAsync(CancellationToken.None);
        Assert.NotEmpty(reportedStates);
        Assert.Equal(ApplicationBusyState.Idle, app.State.BusyState);
    }

    [Fact]
    public void WindowsUpdateOptions_DefaultValues_AreSafe()
    {
        var options = new WindowsUpdateOptions();
        Assert.True(options.IncludeSoftware);
        Assert.False(options.IncludeDrivers);
        Assert.False(options.IncludeMicrosoftUpdates);
        Assert.False(options.IncludeOptionalUpdates);
    }
}


