using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OnlyWinget.Application.App;
using OnlyWinget.Presentation;
using System.ComponentModel;

namespace OnlyWinget.Features.Settings;

public sealed partial class SettingsPage : Page
{
    private bool isInitializing;
    private FeatureState settingsState = FeatureState.Ready;
    private FeatureState shownState = FeatureState.Ready;

    public SettingsPage()
    {
        isInitializing = true;
        InitializeComponent();
        ViewModel = new(App.UiServices.Settings);
        isInitializing = false;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public SettingsViewModel ViewModel { get; }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        // Loaded can be raised again without Unloaded in between: never subscribe twice.
        App.Workflow.StateChanged -= OnWorkflowStateChanged;
        App.Workflow.StateChanged += OnWorkflowStateChanged;
        PresentState();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args) => App.Workflow.StateChanged -= OnWorkflowStateChanged;

    private void OnWorkflowStateChanged(object? sender, EventArgs args) => _ = DispatcherQueue.TryEnqueue(PresentState);

    // The settings have their own errors; an error that belongs to no page is shown when there is none.
    private void PresentState()
    {
        var state = settingsState == FeatureState.Ready && App.Workflow.State.ErrorOn(AppPage.Settings) is { } error
            ? FeatureState.Error(error)
            : settingsState;
        if (state == shownState) return;
        shownState = state;
        PageState.Present(state);
    }

    private void SetSettingsState(FeatureState state)
    {
        settingsState = state;
        PresentState();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (isInitializing || ViewModel.IsReloading)
        {
            return;
        }

        _ = DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                using var cancellation = new CancellationTokenSource();
                await ViewModel.SaveAsync(cancellation.Token);
                SetSettingsState(FeatureState.Ready);
            }
            catch (Exception exception)
            {
                AppDiagnostics.WriteException("SettingsPage.SaveAsync", exception);
                SetSettingsState(FeatureState.Error(TextResources.Get("Settings_SaveFailed"), exception.Message));
            }
        });
    }

    private async void OnReset(object sender, RoutedEventArgs args)
    {
        if (!await App.UiServices.Confirmation.ConfirmAsync(
                XamlRoot,
                "Settings_Reset",
                "Settings_ResetConfirmation"))
        {
            return;
        }

        isInitializing = true;
        try
        {
            using var cancellation = new CancellationTokenSource();
            await ViewModel.ResetAsync(cancellation.Token);
            SetSettingsState(FeatureState.Ready);
        }
        catch (Exception exception)
        {
            AppDiagnostics.WriteException("SettingsPage.ResetAsync", exception);
            SetSettingsState(FeatureState.Error(TextResources.Get("Settings_ResetFailed"), exception.Message));
        }
        finally
        {
            isInitializing = false;
        }
    }
}
