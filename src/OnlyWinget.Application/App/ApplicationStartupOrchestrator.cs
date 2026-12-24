namespace OnlyWinget.Application.App;

public sealed class ApplicationStartupOrchestrator(OnlyWingetApplication application)
{
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(application);

        if (!await RunStepAsync(application.LoadWorkspaceAsync, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await RunStepAsync(application.RefreshCapabilitiesAsync, cancellationToken).ConfigureAwait(false);

        if (!application.State.Capabilities.CanUseWinget)
        {
            return;
        }

        await RunStepAsync(application.RefreshSourcesAsync, cancellationToken).ConfigureAwait(false);
        await RunStepAsync(application.UpdateSourcesAsync, cancellationToken).ConfigureAwait(false);
        await RunStepAsync(application.RefreshWorkspacePackageMetadataAsync, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> RunStepAsync(
        Func<CancellationToken, Task<ApplicationActionResult>> step,
        CancellationToken cancellationToken)
    {
        // Startup steps are not user requests: one that finds the user's operation running is skipped without notice.
        var succeeded = application.State.BusyState == ApplicationBusyState.Idle &&
            (await step(cancellationToken).ConfigureAwait(false)).Succeeded;
        cancellationToken.ThrowIfCancellationRequested();
        return succeeded;
    }
}
