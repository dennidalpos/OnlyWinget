using OnlyWinget.Application.Activity;
using OnlyWinget.Application.Storage;
using OnlyWinget.Domain.Packages;
using OnlyWinget.Domain.Presets;

namespace OnlyWinget.Application.App;

public sealed partial class OnlyWingetApplication
{
    public async Task<ApplicationActionResult> LoadWorkspaceAsync(CancellationToken callerCancellationToken)
    {
        return await RunAsync(
                ApplicationBusyState.LoadingWorkspace,
                AppPage.Home,
                callerCancellationToken,
                async cancellationToken =>
                {
                    var preferences = await sourcePreferences.LoadAsync(cancellationToken).ConfigureAwait(false);
                    var loadedWorkspace = NormalizeWorkspace(await workspaceStore.LoadAsync(cancellationToken).ConfigureAwait(false));
                    UpdateState(() =>
                    {
                        workspace = loadedWorkspace;
                        disabledSources.Clear();
                        disabledSources.UnionWith(preferences.DisabledSources);
                        defaultSourcesConfigured = preferences.DefaultSourcesConfigured;
                        RefreshPresetSelection();
                    });
                    AddActivity(ActivityCategory.Presets, ActivitySeverity.Success, UserText("Activity_WorkspaceLoaded", "Workspace loaded"), UserText("Activity_WorkspaceReady", "Workspace state is ready."));
                },
                UserText("Error_WorkspaceLoadFailed", "Unable to load workspace."))
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Saves the workspace for the page that changed it. A failure concerns every preset, not that page: it has no page
    /// of its own.
    /// </summary>
    public async Task<ApplicationActionResult> SaveWorkspaceAsync(
        CancellationToken callerCancellationToken,
        AppPage startedFrom = AppPage.Presets)
    {
        return await RunAsync(
                ApplicationBusyState.SavingWorkspace,
                startedFrom,
                callerCancellationToken,
                async cancellationToken =>
                {
                    try
                    {
                        await workspaceStore.SaveAsync(ReadState(() => workspace), cancellationToken).ConfigureAwait(false);
                    }
                    catch (WorkspaceWriteConflictException exception)
                    {
                        throw new InvalidOperationException(UserText("Error_WorkspaceWriteConflict", exception.Message), exception);
                    }
                    AddActivity(ActivityCategory.Presets, ActivitySeverity.Success, UserText("Activity_WorkspaceSaved", "Workspace saved"), UserText("Activity_WorkspaceStateSaved", "Workspace state was saved."));
                },
                UserText("Error_WorkspaceSaveFailed", "Unable to save workspace."), waitForTurn: true, errorPage: AppPage.Home)
            .ConfigureAwait(false);
    }

    public async Task<ApplicationActionResult> RefreshCapabilitiesAsync(CancellationToken callerCancellationToken)
    {
        return await RunAsync(
                ApplicationBusyState.CheckingCapabilities,
                AppPage.Home,
                callerCancellationToken,
                async cancellationToken =>
                {
                    var current = await capabilityService.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
                    UpdateState(() => capabilities = current);
                    AddActivity(
                        ActivityCategory.System, current.CanUseWinget ? ActivitySeverity.Success : ActivitySeverity.Error,
                        UserText("Activity_CapabilitiesChecked", "System capabilities checked"),
                        current.CanUseWinget ? UserText("Activity_WingetAvailable", "winget is available.") : current.WingetUnavailableMessage);
                },
                UserText("Error_CapabilitiesFailed", "Unable to check system capabilities."))
            .ConfigureAwait(false);
    }

    public ApplicationActionResult AddPreset(string name) =>
        Run(AppPage.Presets, () =>
        {
            var preset = new Preset(name, []);
            if (FindPreset(preset.Name) is not null)
            {
                throw new InvalidOperationException(UserText("Error_PresetNameExists", "A preset with the same name already exists."));
            }

            workspace = NormalizeWorkspace(new WorkspaceState([.. workspace.Presets, preset], preset.Name));
            RefreshPresetSelection();
            AddActivity(ActivityCategory.Presets, ActivitySeverity.Success, UserText("Activity_PresetAdded", "Preset added"), preset.Name);
        }, requiresIdle: true);

    public ApplicationActionResult RenameActivePreset(string name) =>
        Run(AppPage.Presets, () =>
        {
            var active = RequireActivePreset();
            var renamed = new Preset(name, active.Packages);
            if (!string.Equals(active.Name, renamed.Name, StringComparison.OrdinalIgnoreCase) &&
                FindPreset(renamed.Name) is not null)
            {
                throw new InvalidOperationException(UserText("Error_PresetNameExists", "A preset with the same name already exists."));
            }

            ReplacePreset(active.Name, renamed, renamed.Name);
            AddActivity(ActivityCategory.Presets, ActivitySeverity.Success, UserText("Activity_PresetRenamed", "Preset renamed"), $"{active.Name} -> {renamed.Name}");
        }, requiresIdle: true);

    public ApplicationActionResult RemoveActivePreset() =>
        Run(AppPage.Presets, () =>
        {
            var active = RequireActivePreset();
            var remaining = workspace.Presets
                .Where(preset => !PresetNameEquals(preset.Name, active.Name))
                .ToArray();

            workspace = NormalizeWorkspace(new WorkspaceState(remaining, remaining.FirstOrDefault()?.Name));
            RefreshPresetSelection();
            AddActivity(ActivityCategory.Presets, ActivitySeverity.Success, UserText("Activity_PresetRemoved", "Preset removed"), active.Name);
        }, requiresIdle: true);

    public ApplicationActionResult SetActivePreset(string name) =>
        Run(AppPage.Presets, () =>
        {
            var preset = FindPreset(name) ?? throw new InvalidOperationException(UserText("Error_PresetNotFound", "Preset was not found."));
            workspace = new WorkspaceState(workspace.Presets, preset.Name);
            RefreshPresetSelection();
        }, requiresIdle: true);

    public async Task<ApplicationActionResult> AddPackageToActivePresetAsync(
        PackageIdentity package,
        CancellationToken callerCancellationToken) =>
        await RunAsync(ApplicationBusyState.ValidatingPackages, AppPage.Presets, callerCancellationToken, async cancellationToken =>
        {
            ArgumentNullException.ThrowIfNull(package);
            var validated = await ValidatePackageAsync(package, cancellationToken).ConfigureAwait(false);
            var active = RequireActivePreset();
            if (active.Packages.Contains(validated.Package))
            {
                throw new InvalidOperationException(UserText("Error_PackageAlreadyInPreset", "Package is already in the active preset."));
            }

            ReplacePreset(active.Name, new Preset(active.Name, [.. active.Packages, validated.Package]), active.Name);
            AddActivity(ActivityCategory.Presets, ActivitySeverity.Success, UserText("Activity_PackageAdded", "Package added"), validated.Package.Id);
        }, UserText("Error_PackageValidationFailed", "Unable to validate the package.")).ConfigureAwait(false);

    public async Task<ApplicationActionResult> ReplacePackageInActivePresetAsync(
        PackageIdentity current,
        PackageIdentity replacement,
        CancellationToken callerCancellationToken) =>
        await RunAsync(ApplicationBusyState.ValidatingPackages, AppPage.Presets, callerCancellationToken, async cancellationToken =>
        {
            ArgumentNullException.ThrowIfNull(current);
            ArgumentNullException.ThrowIfNull(replacement);
            var validated = await ValidatePackageAsync(replacement, cancellationToken).ConfigureAwait(false);
            var active = RequireActivePreset();
            if (!active.Packages.Contains(current))
            {
                throw new InvalidOperationException(UserText("Error_PackageNotInPreset", "Package was not found in the active preset."));
            }

            if (current != validated.Package && active.Packages.Contains(validated.Package))
            {
                throw new InvalidOperationException(UserText("Error_PackageAlreadyInPreset", "Package is already in the active preset."));
            }

            var packages = active.Packages
                .Select(package => package == current ? validated.Package : package)
                .ToArray();
            UpdateState(() =>
            {
                var wasIncluded = presetInstallSelection.IsSelected(current);
                ReplacePreset(active.Name, new Preset(active.Name, packages), active.Name);
                presetInstallSelection.SetSelected(validated.Package, wasIncluded);
            });
            AddActivity(ActivityCategory.Presets, ActivitySeverity.Success, UserText("Activity_PackageUpdated", "Package updated"), validated.Package.Id);
        }, UserText("Error_PackageValidationFailed", "Unable to validate the package.")).ConfigureAwait(false);

    public ApplicationActionResult RemoveSelectedPackagesFromActivePreset() =>
        Run(AppPage.Presets, () =>
        {
            var active = RequireActivePreset();
            var selected = presetInstallSelection.Selected.ToArray();
            if (selected.Length == 0)
            {
                throw new InvalidOperationException(UserText("Error_SelectPackagesToRemove", "Select at least one package to remove."));
            }

            var packages = active.Packages
                .Where(package => !selected.Contains(package))
                .ToArray();
            ReplacePreset(active.Name, new Preset(active.Name, packages), active.Name);
            AddActivity(ActivityCategory.Presets, ActivitySeverity.Success, UserText("Activity_PackagesRemoved", "Packages removed"), selected.Length.ToString(global::System.Globalization.CultureInfo.InvariantCulture));
        }, requiresIdle: true);

    public ApplicationActionResult TogglePresetPackageInclusion(PackageIdentity package) => ToggleSelection(AppPage.Presets, presetInstallSelection, package);

    public ApplicationActionResult ToggleAllPresetPackages() => Run(AppPage.Presets, presetInstallSelection.ToggleAll);

    public ApplicationActionResult SelectPresetPackage(PackageIdentity package) =>
        Run(AppPage.Presets, () =>
        {
            presetInstallSelection.ClearSelection();
            presetInstallSelection.SetSelected(package, true);
        });

    public ApplicationActionResult SetPresetPackagesInclusion(IEnumerable<PackageIdentity> packages, bool isSelected) =>
        Run(AppPage.Presets, () => { foreach (var p in packages) presetInstallSelection.SetSelected(p, isSelected); });

    public async Task<ApplicationActionResult> AddPackagesToActivePresetAsync(
        IEnumerable<PackageIdentity> packages,
        CancellationToken callerCancellationToken) =>
        await RunAsync(ApplicationBusyState.ValidatingPackages, AppPage.Presets, callerCancellationToken, async cancellationToken =>
        {
            ArgumentNullException.ThrowIfNull(packages);
            var active = RequireActivePreset();
            var updatedPackages = active.Packages.ToList();
            var addedCount = 0;
            var errors = new List<string>();

            foreach (var package in packages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var validated = await ValidatePackageAsync(package, cancellationToken).ConfigureAwait(false);
                    if (updatedPackages.Contains(validated.Package))
                    {
                        continue;
                    }
                    updatedPackages.Add(validated.Package);
                    addedCount++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    errors.Add($"{package.Id}: {ex.Message}");
                }
            }

            if (errors.Count > 0)
            {
                throw new InvalidOperationException(UserText("Error_PasteRejected", "No packages were added because validation failed:") + $"{Environment.NewLine}{string.Join(Environment.NewLine, errors)}");
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (addedCount > 0)
            {
                ReplacePreset(active.Name, new Preset(active.Name, updatedPackages), active.Name);
                AddActivity(ActivityCategory.Presets, ActivitySeverity.Success, UserText("Activity_PackagesPasted", "Packages pasted"), FormatUserText("Activity_PackagesAddedCount", "{0} package(s) added.", addedCount));
            }
        }, UserText("Error_PasteValidationFailed", "Unable to validate pasted packages.")).ConfigureAwait(false);

    public string ExportActivePreset()
    {
        var active = RequireActivePreset();
        return presetDocuments.Export(active);
    }

    public async Task<ApplicationActionResult> ImportPresetAsync(string json, CancellationToken callerCancellationToken) =>
        await RunAsync(ApplicationBusyState.ValidatingPackages, AppPage.Presets, callerCancellationToken, async cancellationToken =>
        {
            var preset = presetDocuments.Import(json);
            if (FindPreset(preset.Name) is not null)
            {
                throw new InvalidOperationException(UserText("Error_PresetNameExists", "A preset with the same name already exists."));
            }

            var validatedPackages = new List<PackageIdentity>();
            foreach (var package in preset.Packages)
            {
                var validated = await ValidatePackageAsync(package, cancellationToken).ConfigureAwait(false);
                validatedPackages.Add(validated.Package);
            }

            var validatedPreset = new Preset(preset.Name, validatedPackages);
            UpdateState(() =>
            {
                workspace = NormalizeWorkspace(new WorkspaceState([.. workspace.Presets, validatedPreset], validatedPreset.Name));
                RefreshPresetSelection();
            });
            AddActivity(ActivityCategory.Presets, ActivitySeverity.Success, UserText("Activity_PresetImported", "Preset imported"), validatedPreset.Name);
        }, UserText("Error_PresetImportFailed", "Unable to import and validate the preset.")).ConfigureAwait(false);

    private Preset? ActivePreset => ReadState(() =>
        workspace.ActivePresetName is null
            ? workspace.Presets.FirstOrDefault()
            : FindPreset(workspace.ActivePresetName) ?? workspace.Presets.FirstOrDefault());

    private Preset RequireActivePreset() =>
        ActivePreset ?? throw new InvalidOperationException(UserText("Error_PresetRequired", "Create or select a preset first."));

    private Preset EnsureActivePreset()
    {
        lock (stateLock)
        {
            if (ActivePreset is { } active)
            {
                return active;
            }

            var preset = new Preset("Default", []);
            workspace = NormalizeWorkspace(new WorkspaceState([preset], preset.Name));
            RefreshPresetSelection();
            AddActivity(ActivityCategory.Presets, ActivitySeverity.Information, UserText("Activity_PresetCreated", "Preset created"), preset.Name);
            return preset;
        }
    }

    private Preset? FindPreset(string name) => ReadState(() =>
        workspace.Presets.FirstOrDefault(preset => PresetNameEquals(preset.Name, name)));

    private void ReplacePreset(string oldName, Preset replacement, string activeName)
        => UpdateState(() =>
    {
        var presets = workspace.Presets
            .Select(preset => PresetNameEquals(preset.Name, oldName) ? replacement : preset)
            .ToArray();
        workspace = NormalizeWorkspace(new WorkspaceState(presets, activeName));
        // Editing the active preset must not select again the packages the user left out.
        presetInstallSelection.UpdateAvailable(ActivePreset?.Packages ?? []);
    });

    private void RefreshPresetSelection()
        => UpdateState(() =>
    {
        var packages = ActivePreset?.Packages ?? [];
        presetInstallSelection.ReplaceAvailable(packages, selectAvailable: true);
    });

    private static WorkspaceState NormalizeWorkspace(WorkspaceState state)
    {
        var presets = state.Presets
            .GroupBy(preset => preset.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var preset = group.First();
                return new Preset(
                    preset.Name,
                    preset.Packages
                        .OrderBy(package => package.Id, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(package => package.Source, StringComparer.OrdinalIgnoreCase)
                        .ToArray());
            })
            .OrderBy(preset => preset.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var activeName = state.ActivePresetName is not null &&
            presets.Any(preset => PresetNameEquals(preset.Name, state.ActivePresetName))
                ? presets.First(preset => PresetNameEquals(preset.Name, state.ActivePresetName)).Name
                : presets.FirstOrDefault()?.Name;

        return new WorkspaceState(presets, activeName);
    }
}
