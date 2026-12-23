namespace OnlyWinget.Application.WindowsUpdate;

public enum WindowsUpdateServiceWarningReason
{
    Failed,
    TimedOut
}

/// <summary>An additional update service whose search did not complete, so its updates are missing from the result.</summary>
public sealed record WindowsUpdateServiceWarning(
    string ServiceId,
    string? ServiceName,
    WindowsUpdateServiceWarningReason Reason,
    string? Detail = null);
