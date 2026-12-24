using System.Runtime.InteropServices;
using OnlyWinget.Application.WindowsUpdate;

namespace OnlyWinget.Infrastructure.WindowsUpdate;

/// <summary>A service to search. A null ID is the primary search.</summary>
internal sealed record WindowsUpdateSearchTarget(string? ServiceId, string? Name = null);

/// <summary>
/// Searches the primary service and the additional ones. Only the primary search can fail the operation: an
/// additional service gets a limited time, and its failure or timeout becomes a warning.
/// </summary>
internal static class WindowsUpdateServiceSearch
{
    internal static readonly TimeSpan AdditionalServiceLimit = TimeSpan.FromMinutes(2);

    // Time for the native abort and cleanup after the limit, before the search is left behind.
    internal static readonly TimeSpan AbortGrace = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Puts the services that offered the selected updates before the others. Both parts keep the scan order, in which the
    /// first service that offers an update wins, so an update offered by several services keeps the same one.
    /// </summary>
    internal static IReadOnlyList<WindowsUpdateSearchTarget> Order(
        IReadOnlyList<WindowsUpdateSearchTarget> targets, IReadOnlyList<WindowsUpdateOfferingService> searchFirst) =>
        targets.OrderBy(target => searchFirst.Any(service =>
            string.Equals(service.ServiceId, target.ServiceId, StringComparison.OrdinalIgnoreCase)) ? 0 : 1).ToArray();

    /// <summary>
    /// Runs the searches one at a time and passes each result to <paramref name="accept"/>, which returns false when no
    /// further service is needed. A search that ignores the abort is left running, so <paramref name="search"/> must own
    /// everything it uses and must not change shared state. Returns false when a search may still be active; a
    /// cancellation in that state is a <see cref="WindowsUpdateComCompletionException"/>, not a confirmed cancellation.
    /// </summary>
    internal static async Task<bool> RunAsync<T>(
        IReadOnlyList<WindowsUpdateSearchTarget> targets,
        Func<WindowsUpdateSearchTarget, CancellationToken, Task<T>> search,
        Func<WindowsUpdateSearchTarget, T, bool> accept,
        List<WindowsUpdateServiceWarning> warnings,
        CancellationToken cancellationToken,
        TimeProvider? timeProvider = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var allEnded = true;
        try
        {
            foreach (var target in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                T result;
                if (target.ServiceId is null)
                {
                    result = await search(target, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    // Disposed only when the search has ended, because an abandoned search still uses the token.
                    var timeout = new CancellationTokenSource(AdditionalServiceLimit, clock);
                    var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
                    Task<T> pending;
                    using (var stopWaiting = new CancellationTokenSource())
                    {
                        var deadline = Task.Delay(AdditionalServiceLimit + AbortGrace, clock, stopWaiting.Token);
                        // Creating the searcher and starting the job can block too, so the whole search runs on its own task.
                        pending = Task.Run(() => search(target, stop.Token), CancellationToken.None);
                        await Task.WhenAny(pending, deadline).ConfigureAwait(false);
                        await stopWaiting.CancelAsync().ConfigureAwait(false);
                    }

                    if (!pending.IsCompleted)
                    {
                        allEnded = false;
                        _ = pending.ContinueWith(ended => _ = ended.Exception, CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                        cancellationToken.ThrowIfCancellationRequested();
                        warnings.Add(new(target.ServiceId, target.Name, WindowsUpdateServiceWarningReason.TimedOut));
                        continue;
                    }

                    try
                    {
                        result = await pending.ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // The native job could not be aborted or cleaned up: it may still be active.
                        if (ex is WindowsUpdateComCompletionException) allEnded = false;
                        cancellationToken.ThrowIfCancellationRequested();
                        warnings.Add(timeout.IsCancellationRequested
                            ? new(target.ServiceId, target.Name, WindowsUpdateServiceWarningReason.TimedOut)
                            : new(target.ServiceId, target.Name, WindowsUpdateServiceWarningReason.Failed, Describe(ex)));
                        continue;
                    }
                    finally
                    {
                        stop.Dispose();
                        timeout.Dispose();
                    }
                }

                if (!accept(target, result)) return allEnded;
            }

            if (!allEnded) cancellationToken.ThrowIfCancellationRequested();
            return allEnded;
        }
        catch (OperationCanceledException ex) when (!allEnded && cancellationToken.IsCancellationRequested)
        {
            throw new WindowsUpdateComCompletionException(
                "The operation was cancelled, but Windows Update did not confirm that a search has stopped. Its state is uncertain. Check Windows Update before retrying.", ex);
        }
    }

    private static string Describe(Exception ex) =>
        ex is COMException com ? WindowsUpdateErrorCodes.Describe(com.HResult) ?? ex.Message : ex.Message;
}
