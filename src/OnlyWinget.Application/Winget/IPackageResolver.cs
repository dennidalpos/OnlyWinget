using OnlyWinget.Domain.Packages;

namespace OnlyWinget.Application.Winget;

public interface IPackageResolver
{
    Task<PackageResolution> ResolveAsync(PackageIdentity package, CancellationToken cancellationToken);
    Task<PackageInstalledStatus> CheckInstalledStatusAsync(PackageIdentity package, CancellationToken cancellationToken);

    /// <summary>
    /// Finds an installed entry whose name equals <paramref name="name"/> under any id, such as an EXE install
    /// that winget correlates to another package than the one requested. Reports absence when nothing matches
    /// or the probe cannot be read.
    /// </summary>
    Task<PackageInstalledStatus> FindInstalledByNameAsync(string name, CancellationToken cancellationToken) =>
        Task.FromResult(new PackageInstalledStatus(false, null));
}
