using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OnlyWinget.Application.App;
using OnlyWinget.Application.Presentation;
using OnlyWinget.Application.Winget;
using OnlyWinget.Presentation;

namespace OnlyWinget.Controls;

public sealed partial class OperationTrackerControl : UserControl
{
    private readonly OnlyWingetApplication workflow;
    private DispatcherTimer? autoDismissTimer;
    private OperationProgress? dismissedProgress;
    private OperationSummary? dismissedSummary;

    public OperationTrackerControl() : this(null) { }

    public OperationTrackerControl(OnlyWingetApplication? workflow = null)
    {
        this.workflow = workflow ?? App.Workflow;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        workflow.StateChanged += OnStateChanged;
        UpdateState(workflow.State);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        workflow.StateChanged -= OnStateChanged;
        StopAutoDismissTimer();
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() => UpdateState(workflow.State));
    }

    public void UpdateState(OnlyWingetState state)
    {
        var isBusy = state.BusyState != ApplicationBusyState.Idle;
        var progress = state.OperationProgress;
        var summary = isBusy ? null : state.OperationSummary;
        RefusedRequestText.Visibility = state.RefusedWhileBusy ? Visibility.Visible : Visibility.Collapsed;

        if (!isBusy && progress == null && summary == null)
        {
            if (autoDismissTimer is null || !autoDismissTimer.IsEnabled)
            {
                TrackerRoot.Visibility = Visibility.Collapsed;
            }
            return;
        }

        // An outcome that was closed stays hidden until a new operation has one.
        if (!isBusy && ReferenceEquals(progress, dismissedProgress) && ReferenceEquals(summary, dismissedSummary))
        {
            return;
        }

        // Active operation or busy state -> ensure visible and cancel pending hide timers
        StopAutoDismissTimer();
        TrackerRoot.Visibility = Visibility.Visible;
        DismissButton.Visibility = Visibility.Collapsed;

        if (summary != null)
        {
            StatusDetail.Text = OperationProgressFormatter.FormatSummary(summary, TextResources.Get);
            ToolTipService.SetToolTip(StatusDetail, StatusDetail.Text);
            ShowOutcome(summary.IsComplete, keepOpen: !summary.IsComplete || summary.Skipped > 0);
        }
        else if (progress != null)
        {
            var formattedDetail = OperationProgressFormatter.FormatMessage(progress, TextResources.Get);
            StatusDetail.Text = string.IsNullOrWhiteSpace(formattedDetail)
                ? FormatBusyStateText(state.BusyState)
                : formattedDetail;
            ToolTipService.SetToolTip(StatusDetail, StatusDetail.Text);

            if (progress.Phase is WingetProgressPhase.Completed or WingetProgressPhase.Failed)
            {
                var succeeded = progress.Phase == WingetProgressPhase.Completed;
                ShowOutcome(succeeded, keepOpen: !succeeded);
                return;
            }

            // Normal active operation
            CancelOperationButton.Visibility = Visibility.Visible;
            ShowActiveIcon();

            var total = progress.TotalPackages;
            if (total > 1)
            {
                var current = (progress.CompletedPackages >= total)
                    ? total
                    : Math.Clamp(progress.CompletedPackages + 1, 1, total);
                StatusTitle.Text = $"{TextResources.Get("Tracker_OperationInProgress")} ({current}/{total})";
            }
            else
            {
                StatusTitle.Text = TextResources.Get("Tracker_OperationInProgress");
            }

            if (progress.Percentage > 0)
            {
                OperationProgressBar.IsIndeterminate = false;
                var clampedPct = Math.Clamp(progress.Percentage, 0, 100);
                OperationProgressBar.Value = clampedPct;
                PercentageText.Text = $"{clampedPct}%";
            }
            else
            {
                OperationProgressBar.IsIndeterminate = true;
                PercentageText.Text = string.Empty;
            }
        }
        else
        {
            // Busy state without detailed progress (e.g., searching, loading updates, managing sources)
            CancelOperationButton.Visibility = Visibility.Visible;
            ShowActiveIcon();

            StatusTitle.Text = TextResources.Get("Tracker_OperationInProgress");
            StatusDetail.Text = FormatBusyStateText(state.BusyState);
            OperationProgressBar.IsIndeterminate = true;
            PercentageText.Text = string.Empty;
        }
    }

    private void ShowOutcome(bool succeeded, bool keepOpen)
    {
        CancelOperationButton.Visibility = Visibility.Collapsed;
        StatusIcon.Glyph = succeeded ? "\uE73E" : "\uE783"; // Checkmark or error badge
        StatusIcon.Style = PresentationValues.GetStyle(succeeded ? "SuccessIconStyle" : "CriticalIconStyle");
        StatusTitle.Text = TextResources.Get(succeeded ? "Progress_Completed" : "Progress_Failed");
        OperationProgressBar.IsIndeterminate = false;
        if (succeeded) OperationProgressBar.Value = 100;
        PercentageText.Text = succeeded ? "100%" : string.Empty;

        // What the user has to read stays on screen until acknowledged: a 4 s timer hid the cause before it could be read.
        if (keepOpen) DismissButton.Visibility = Visibility.Visible;
        else StartAutoDismissTimer(2500);
    }

    private void ShowActiveIcon()
    {
        StatusIcon.Glyph = ""; // Sync: static glyph, the horizontal bar carries the progress.
        StatusIcon.Style = PresentationValues.GetStyle("AccentIconStyle");
    }

    private void OnDismissClick(object sender, RoutedEventArgs e) => Dismiss();

    private void Dismiss()
    {
        dismissedProgress = workflow.State.OperationProgress;
        dismissedSummary = workflow.State.OperationSummary;
        TrackerRoot.Visibility = Visibility.Collapsed;
    }

    private static string FormatBusyStateText(ApplicationBusyState busyState) => busyState switch
    {
        ApplicationBusyState.RefreshingUpdates => TextResources.Get("State_RefreshingUpdates"),
        ApplicationBusyState.ScanningWindowsUpdates => TextResources.Get("State_ScanningWindowsUpdates"),
        ApplicationBusyState.InstallingWindowsUpdates => TextResources.Get("State_InstallingWindowsUpdates"),
        ApplicationBusyState.LoadingWindowsUpdateHistory => TextResources.Get("State_LoadingWindowsUpdateHistory"),
        ApplicationBusyState.ManagingWindowsUpdates => TextResources.Get("State_ManagingWindowsUpdates"),
        ApplicationBusyState.ExecutingOperation => TextResources.Get("State_ExecutingOperation"),
        ApplicationBusyState.Searching => TextResources.Get("State_Searching"),
        ApplicationBusyState.ManagingSources => TextResources.Get("State_ManagingSources"),
        ApplicationBusyState.ValidatingPackages => TextResources.Get("State_ValidatingPackages"),
        _ => TextResources.Get("Tracker_Working")
    };

    private void StartAutoDismissTimer(int milliseconds)
    {
        StopAutoDismissTimer();
        autoDismissTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(milliseconds)
        };
        autoDismissTimer.Tick += (s, e) =>
        {
            StopAutoDismissTimer();
            Dismiss();
        };
        autoDismissTimer.Start();
    }

    private void StopAutoDismissTimer()
    {
        if (autoDismissTimer != null)
        {
            autoDismissTimer.Stop();
            autoDismissTimer = null;
        }
    }

    private void OnCancelOperationClick(object sender, RoutedEventArgs e)
    {
        workflow.CancelCurrentOperation();
    }

    private void OnViewActivityClick(object sender, RoutedEventArgs e)
    {
        App.Navigate("activity");
    }
}
