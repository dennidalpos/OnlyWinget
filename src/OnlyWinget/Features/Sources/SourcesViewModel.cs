using CommunityToolkit.Mvvm.ComponentModel;
using OnlyWinget.Application.App;
using OnlyWinget.Application.Presentation;
using OnlyWinget.Application.Winget;
using OnlyWinget.Presentation;
using OnlyWinget.Services;
using System.Collections.ObjectModel;

namespace OnlyWinget.Features.Sources;

public sealed partial class SourcesViewModel : FeatureViewModel
{
    private CancellationTokenSource? cancellation;
    private readonly IConfirmationService? confirmationService;
    private IReadOnlyList<SourceRow> allSources = [];
    private string searchFilter = string.Empty;

    [ObservableProperty]
    private bool isRefreshing;

    [ObservableProperty]
    private FeatureState pageState = FeatureState.Ready;

    [ObservableProperty]
    private SourceRow? selectedSource;

    partial void OnSelectedSourceChanged(SourceRow? value) => OnPropertyChanged(nameof(Commands));

    public SourcesViewModel(Action<Action> dispatch) : this(dispatch, null, null) { }

    internal SourcesViewModel(
        Action<Action> dispatch,
        OnlyWingetApplication? workflow = null,
        IConfirmationService? confirmationService = null)
        : base(dispatch, workflow)
    {
        this.confirmationService = confirmationService;
        Name = new(ValidateName);
    }

    public ObservableCollection<SourceRow> Sources { get; } = [];
    public ValidatedField Name { get; }
    public ValidatedField Argument { get; } = new(ValidateArgument);
    public IReadOnlyDictionary<UiCommandId, UiCommand> Commands { get; private set; } = new Dictionary<UiCommandId, UiCommand>();
    public bool CanAdd => Name.IsValid && Argument.IsValid && Name.Value.Trim().Length > 0 && Argument.Value.Trim().Length > 0 && IsEnabled(UiCommandId.AddSource);

    public bool IsEnabled(UiCommandId id) => Commands.TryGetValue(id, out var command) && command.IsEnabled;
    public void Cancel()
    {
        try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (cancellation is not null) return;
        var current = new CancellationTokenSource();
        cancellation = current;
        try { await action(current.Token); }
        finally
        {
            if (ReferenceEquals(cancellation, current)) cancellation = null;
            current.Dispose();
        }
    }

    public async Task AddAsync()
    {
        Name.Validate();
        Argument.Validate();
        if (!CanAdd)
        {
            OnPropertyChanged(nameof(CanAdd));
            return;
        }

        var added = false;
        await RunAsync(async token => added = (await Workflow.AddSourceAsync(Name.Value.Trim(), Argument.Value.Trim(), token)).Succeeded);
        if (!added) return;
        Name.Clear();
        Argument.Clear();
    }

    public async Task ExecuteAsync(UiCommandId command)
    {
        switch (command)
        {
            case UiCommandId.RefreshSources: await RunAsync(token => Workflow.RefreshSourcesAsync(token)); break;
            case UiCommandId.UpdateSources: await RunAsync(token => Workflow.UpdateSourcesAsync(token)); break;
            case UiCommandId.AddSource: await AddAsync(); break;
            case UiCommandId.RemoveSource when SelectedSource is not null && await ConfirmAsync("Dialog_RemoveSource_Title", "Dialog_RemoveSource_Message"):
                await RunAsync(token => Workflow.RemoveSourceAsync(SelectedSource.Name, token)); break;
            case UiCommandId.ResetSources when await ConfirmAsync("Dialog_ResetSources_Title", "Dialog_ResetSources_Message"):
                await RunAsync(token => Workflow.ResetSourcesAsync(token)); break;
        }
    }

    public Task SetEnabledAsync(SourceRow source, bool enabled) =>
        RunAsync(token => Workflow.SetSourceEnabledAsync(source.Name, enabled, token));

    public void SetSearchFilter(string search)
    {
        searchFilter = search.Trim();
        ApplyFilters();
    }

    private Task<bool> ConfirmAsync(string title, string message) =>
        confirmationService is not null && App.XamlRoot is { } rootWithService
            ? confirmationService.ConfirmAsync(rootWithService, title, message)
            : (App.XamlRoot is { } root ? App.UiServices.Confirmation.ConfirmAsync(root, title, message) : Task.FromResult(false));

    protected override void Refresh()
    {
        var state = PresentationStateMapper.ToSourceState(Workflow.State);
        IsRefreshing = state.IsLoading;
        Commands = state.Commands.ToDictionary(command => command.Id);
        allSources = state.Sources.Select(source => new SourceRow(
            source.Name,
            source.Argument,
            TextResources.Get(source.Type),
            TextResources.Get($"Source_Status_{source.Status}"),
            source.IsEnabled
        )).ToArray();
        ApplyFilters();
        if (SelectedSource is not null)
            SelectedSource = Sources.FirstOrDefault(source => string.Equals(source.Name, SelectedSource.Name, StringComparison.OrdinalIgnoreCase));
        PageState = !Workflow.State.Capabilities.CanUseWinget
            ? FeatureState.Unavailable(Workflow.State.Capabilities.WingetUnavailableMessage)
            : state.Error is not null
            ? FeatureState.Error(state.Error)
            : state.Sources.Count == 0
                ? FeatureState.Empty(TextResources.Get("Empty_Sources"))
                : FeatureState.Ready;
        Name.Validate();
        Argument.Validate();
        OnPropertyChanged(nameof(Commands));
        OnPropertyChanged(nameof(CanAdd));
    }

    private void ApplyFilters()
    {
        Sources.SynchronizeWith(allSources.Where(source =>
            searchFilter.Length == 0 ||
            source.Name.Contains(searchFilter, StringComparison.CurrentCultureIgnoreCase) ||
            source.Argument.Contains(searchFilter, StringComparison.CurrentCultureIgnoreCase) ||
            source.Type.Contains(searchFilter, StringComparison.CurrentCultureIgnoreCase) ||
            source.Status.Contains(searchFilter, StringComparison.CurrentCultureIgnoreCase)),
            source => source.Name.ToUpperInvariant(),
            (existing, updated) =>
            {
                existing.Argument = updated.Argument;
                existing.Type = updated.Type;
                existing.Status = updated.Status;
                existing.IsEnabled = updated.IsEnabled;
            });
    }

    private static string? ValidateArgument(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return TextResources.Get("Validation_Required");
        }

        return WingetInputValidator.IsValid(value) &&
            Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https"
            ? null
            : TextResources.Get("Validation_SourceArgument");
    }

    private string? ValidateName(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return TextResources.Get("Validation_Required");
        }

        if (!WingetInputValidator.IsValid(value))
        {
            return TextResources.Get("Validation_SourceName");
        }

        return allSources.Any(source => string.Equals(source.Name, value, StringComparison.OrdinalIgnoreCase))
            ? TextResources.Get("Validation_DuplicateSource")
            : null;
    }
}
