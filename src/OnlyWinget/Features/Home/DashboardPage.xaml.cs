using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OnlyWinget.Application.System;
using System.ComponentModel;

namespace OnlyWinget.Features.Home;

public sealed partial class DashboardPage : Page
{
    private readonly DashboardViewModel viewModel;
    private readonly DispatcherQueueTimer metricsTimer;
    private AppWindow? appWindow;

    public DashboardPage()
    {
        InitializeComponent();
        var metricsService = App.Host.Services.GetRequiredService<IPcMetricsService>();
        viewModel = new(Dispatch, metricsService);
        MetricRepeater.ItemsSource = viewModel.Metrics;
        viewModel.PropertyChanged += OnViewModelChanged;
        metricsTimer = DispatcherQueue.CreateTimer();
        metricsTimer.Interval = TimeSpan.FromSeconds(5);
        metricsTimer.Tick += (_, _) => viewModel.RefreshMetrics();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        viewModel.Activate();
        PageState.Present(viewModel.PageState);

        // Loaded can be raised again without Unloaded in between: never subscribe twice.
        if (appWindow is not null) appWindow.Changed -= OnAppWindowChanged;
        appWindow = App.AppWindow;
        if (appWindow is not null) appWindow.Changed += OnAppWindowChanged;
        UpdateMetricsTimer();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        metricsTimer.Stop();
        if (appWindow is not null) appWindow.Changed -= OnAppWindowChanged;
        appWindow = null;
        viewModel.Deactivate();
    }

    // Minimizing and restoring move and resize the native window, so both raise Changed; the presenter then
    // tells the actual state.
    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args) => UpdateMetricsTimer();

    private void UpdateMetricsTimer()
    {
        if (appWindow?.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
        {
            metricsTimer.Stop();
        }
        else if (!metricsTimer.IsRunning)
        {
            viewModel.RefreshMetrics();
            metricsTimer.Start();
        }
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(DashboardViewModel.PageState))
        {
            PageState.Present(viewModel.PageState);
        }
    }

    private void OnOpenPackages(object sender, RoutedEventArgs args) => App.Navigate("packages");
    private void OnOpenUpdates(object sender, RoutedEventArgs args) => App.Navigate("updates");

    public static Microsoft.UI.Xaml.Media.Brush GetThemeBrush(string key)
    {
        return Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue(key, out var brush) && brush is Microsoft.UI.Xaml.Media.Brush b
            ? b
            : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private void Dispatch(Action action)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            action();
        }
        else
        {
            _ = DispatcherQueue.TryEnqueue(() => action());
        }
    }
}
