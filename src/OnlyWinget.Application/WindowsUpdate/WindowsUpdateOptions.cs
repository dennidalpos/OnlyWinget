namespace OnlyWinget.Application.WindowsUpdate;

public sealed record WindowsUpdateOptions(
    bool IncludeSoftware = true,
    bool IncludeDrivers = false,
    bool IncludeMicrosoftUpdates = false,
    bool IncludeOptionalUpdates = false,
    bool ShowHidden = false,
    bool DownloadOnly = false)
{
    /// <summary>
    /// Services that offered the selected updates, searched before the others by installation, download and hide/show.
    /// Never null, also when the worker JSON omits it.
    /// </summary>
    public IReadOnlyList<WindowsUpdateOfferingService> SearchFirst { get; init => field = value ?? []; } = [];
}
