namespace OnlyWinget.Infrastructure.WindowsUpdate;

internal static class PowerShellWindowsUpdateJob
{
    // The callback runs on COM threads without entering a PowerShell runspace.
    // Keep the source compatible with Windows PowerShell 5.1's C# compiler.
    // The app reads UTF-8, but Windows PowerShell writes the console code page unless it is told otherwise.
    // LimitMs is only given for the search on an additional service. When it expires, or the native cleanup fails, the
    // service is skipped; ##OWU-SEARCH-ACTIVE## then says that its search is not known to have stopped.
    internal const string Script = """
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false } catch { }
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Threading;
[ComVisible(true)]
[Guid("F179B75E-0F1B-4A45-BA39-C94E0B3017F6")]
[InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IOnlyWingetUpdateCallback {
    [DispId(0)] void Invoke(object job, object args);
}
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
[ComDefaultInterface(typeof(IOnlyWingetUpdateCallback))]
public sealed class OnlyWingetUpdateCallback : IOnlyWingetUpdateCallback {
    public readonly ManualResetEvent Completed = new ManualResetEvent(false);
    public void Invoke(object job, object args) { Completed.Set(); }
}
'@
$cancellationEvent = [Threading.EventWaitHandle]::OpenExisting('__CANCELLATION_EVENT__')
$searchState = @{ timedOut = $false; active = @() }
function Stop-OnlyWingetUpdateJob {
    param($Job)
    try { $Job.RequestAbort() }
    catch {
        [Console]::Error.WriteLine('##OWU-ABORT-FAILED##' + $_.Exception.Message)
        throw
    }
    throw [OperationCanceledException]::new()
}
function Invoke-OnlyWingetUpdateJob {
    param([scriptblock]$Begin, [scriptblock]$End, [int]$LimitMs)
    if ($cancellationEvent.WaitOne(0)) { throw [OperationCanceledException]::new() }
    $callback = New-Object OnlyWingetUpdateCallback
    $progressCallback = New-Object OnlyWingetUpdateCallback
    $job = $null
    $leave = $false
    $clock = [Diagnostics.Stopwatch]::StartNew()
    try {
        $job = & $Begin $callback $progressCallback
        while (-not $callback.Completed.WaitOne(100)) {
            if ($cancellationEvent.WaitOne(0) -and -not $callback.Completed.WaitOne(0)) {
                Stop-OnlyWingetUpdateJob $job
            }
            if ($LimitMs -gt 0 -and $clock.ElapsedMilliseconds -ge $LimitMs) {
                $searchState.timedOut = $true
                $leave = $true
                $job.RequestAbort()
                $clock.Restart()
                while ($leave -and $clock.ElapsedMilliseconds -lt __ABORT_GRACE_MS__) {
                    $leave = -not ($callback.Completed.WaitOne(100) -or $job.IsCompleted)
                }
                throw [TimeoutException]::new()
            }
        }
        & $End $job
    }
    finally {
        if ($leave) {
            # CleanUp would wait for the search: leave it, and keep everything it still uses.
            $searchState.active += ,@($job, $callback, $progressCallback)
            [Console]::Error.WriteLine('##OWU-SEARCH-ACTIVE##')
        }
        else {
            try {
                if ($null -ne $job) { $job.CleanUp() }
            }
            catch {
                if ($LimitMs -gt 0) {
                    $searchState.active += ,$job
                    [Console]::Error.WriteLine('##OWU-SEARCH-ACTIVE##')
                }
                else { [Console]::Error.WriteLine('##OWU-CLEANUP-FAILED##' + $_.Exception.Message) }
                throw
            }
            finally {
                if ($null -ne $job -and [Runtime.InteropServices.Marshal]::IsComObject($job)) {
                    [void][Runtime.InteropServices.Marshal]::ReleaseComObject($job)
                }
                $callback.Completed.Dispose()
                $progressCallback.Completed.Dispose()
            }
        }
    }
}
""";
}
