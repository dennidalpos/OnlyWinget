namespace OnlyWinget.Application.Winget;

/// <param name="InstalledId">The installed entry's id when it differs from the requested package (found by name).</param>
public sealed record PackageInstalledStatus(bool IsInstalled, string? InstalledVersion, string? InstalledId = null);
