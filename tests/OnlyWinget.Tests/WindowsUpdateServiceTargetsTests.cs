using OnlyWinget.Infrastructure.WindowsUpdate;

namespace OnlyWinget.Tests;

public sealed class WindowsUpdateServiceTargetsTests
{
    private const string Flighting = "8b24b027-1dee-babb-9a95-3517dfb9c552";

    // Services registered on a Windows Insider build (26300): cumulative updates and drivers arrive from the
    // flighting service, which a default-only search never sees.
    private static readonly string[] InsiderServices =
    [
        WindowsUpdateServiceTargets.MicrosoftUpdateServiceId,
        Flighting,
        WindowsUpdateServiceTargets.StoreServiceId,
        WindowsUpdateServiceTargets.WindowsUpdateServiceId
    ];

    [Fact]
    public void AdditionalServicesKeepsFlightingAndSkipsStoreAndPrimaryServices()
    {
        Assert.Equal([Flighting], WindowsUpdateServiceTargets.AdditionalServices(InsiderServices));
    }

    [Fact]
    public void AllStartsWithThePrimarySearch()
    {
        var targets = WindowsUpdateServiceTargets.All(InsiderServices);

        Assert.Equal(2, targets.Count);
        Assert.Null(targets[0]);
        Assert.Equal(Flighting, targets[1]);
    }

    [Fact]
    public void RetailRegistrationSearchesOnlyThePrimaryService()
    {
        string?[] retail = [WindowsUpdateServiceTargets.WindowsUpdateServiceId, WindowsUpdateServiceTargets.StoreServiceId];

        Assert.Equal([null], WindowsUpdateServiceTargets.All(retail));
    }

    [Fact]
    public void AdditionalServicesIgnoresBlanksCaseAndDuplicates()
    {
        string?[] registered = [null, " ", Flighting.ToUpperInvariant(), Flighting, WindowsUpdateServiceTargets.StoreServiceId.ToUpperInvariant()];

        Assert.Equal([Flighting.ToUpperInvariant()], WindowsUpdateServiceTargets.AdditionalServices(registered));
    }
}
