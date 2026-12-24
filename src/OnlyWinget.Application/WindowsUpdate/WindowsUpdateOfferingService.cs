namespace OnlyWinget.Application.WindowsUpdate;

/// <summary>
/// The update service that offered an update in a scan. A null ID is the default service; an unknown service is a
/// missing <see cref="WindowsUpdateOfferingService"/>. It only orders later searches and is not part of the update's identity.
/// </summary>
public sealed record WindowsUpdateOfferingService(string? ServiceId);
