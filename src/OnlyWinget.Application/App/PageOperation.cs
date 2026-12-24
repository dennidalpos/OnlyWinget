namespace OnlyWinget.Application.App;

/// <summary>
/// The work one page started: the guarded operation and the steps around it, such as a file picker or a follow-up
/// scan. A page runs one at a time.
/// </summary>
public sealed class PageOperation(OnlyWingetApplication application)
{
    private CancellationTokenSource? cancellation;

    public bool IsRunning => cancellation is not null;

    public async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (cancellation is not null)
        {
            application.ReportRefusedRequest();
            return;
        }

        var current = new CancellationTokenSource();
        cancellation = current;
        try { await action(current.Token); }
        finally
        {
            cancellation = null;
            current.Dispose();
        }
    }

    /// <summary>Stops this page's steps and the running operation, whichever page started it.</summary>
    public void Cancel()
    {
        try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
        application.CancelCurrentOperation();
    }
}
