using OnlyWinget.Services;

namespace OnlyWinget.Tests;

public sealed class JsonAppSettingsServiceTests : IDisposable
{
    private const string Original = "{\"Language\":\"it\",\"Theme\":\"dark\"}";

    private readonly string directory = Path.Combine(Path.GetTempPath(), $"onlywinget-settings-{Guid.NewGuid():N}");
    private readonly string path;

    public JsonAppSettingsServiceTests()
    {
        Directory.CreateDirectory(directory);
        path = Path.Combine(directory, "settings.json");
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Fact]
    public void BrieflyLockedSettingsAreLoadedAfterARetry()
    {
        File.WriteAllText(path, Original);
        using var locked = Lock();

        var service = new JsonAppSettingsService(path, _ => locked.Dispose());

        Assert.Equal("it", service.Current.Language);
        Assert.Equal("dark", service.Current.Theme);
        Assert.Null(service.LoadWarning);
    }

    [Fact]
    public async Task UnreadSettingsAreCopiedAsideOnceBeforeTheFirstSave()
    {
        File.WriteAllText(path, Original);
        var service = LoadWhileLocked(out var waited);

        Assert.Equal(new AppSettings(), service.Current);
        Assert.Contains(path, service.LoadWarning);
        Assert.InRange(waited, TimeSpan.FromTicks(1), TimeSpan.FromMilliseconds(999));

        await service.SaveAsync(new AppSettings(Language: "en"), CancellationToken.None);
        await service.SaveAsync(new AppSettings(Language: "it"), CancellationToken.None);

        var preserved = Assert.Single(Directory.GetFiles(directory, "settings.json.unread-*"));
        Assert.Matches(@"\.unread-\d{8}-\d{6}$", preserved);
        Assert.Equal(Original, File.ReadAllText(preserved));
        Assert.Equal("it", new JsonAppSettingsService(path).Current.Language);
    }

    [Fact]
    public async Task EarlierPreservedFilesAreNeverOverwritten()
    {
        File.WriteAllText(path, Original);
        var service = LoadWhileLocked(out _);
        var now = DateTime.Now;
        var earlier = Enumerable.Range(-1, 60)
            .Select(second => $"{path}.unread-{now.AddSeconds(second):yyyyMMdd-HHmmss}")
            .ToArray();
        foreach (var file in earlier) File.WriteAllText(file, "earlier");

        await service.SaveAsync(new AppSettings(), CancellationToken.None);

        Assert.All(earlier, file => Assert.Equal("earlier", File.ReadAllText(file)));
        var added = Assert.Single(Directory.GetFiles(directory, "settings.json.unread-*").Except(earlier));
        Assert.Equal(Original, File.ReadAllText(added));
    }

    [Fact]
    public async Task FailedPreservationBlocksTheSaveUntilALaterOneSucceeds()
    {
        File.WriteAllText(path, Original);
        var service = LoadWhileLocked(out _);

        using (Lock())
        {
            var failure = await Assert.ThrowsAsync<IOException>(() =>
                service.SaveAsync(new AppSettings(Language: "en"), CancellationToken.None));
            Assert.Contains("could not be preserved", failure.Message);
        }

        Assert.Equal(Original, File.ReadAllText(path));
        Assert.Equal(new AppSettings(), service.Current);

        await service.SaveAsync(new AppSettings(Language: "en"), CancellationToken.None);

        Assert.Equal(Original, File.ReadAllText(Assert.Single(Directory.GetFiles(directory, "settings.json.unread-*"))));
        Assert.Equal("en", new JsonAppSettingsService(path).Current.Language);
    }

    [Fact]
    public async Task UnreadSettingsRemovedBeforeTheSaveNeedNoCopy()
    {
        File.WriteAllText(path, Original);
        var service = LoadWhileLocked(out _);
        File.Delete(path);

        await service.SaveAsync(new AppSettings(Language: "en"), CancellationToken.None);

        Assert.Equal(path, Assert.Single(Directory.GetFiles(directory)));
    }

    [Fact]
    public async Task MissingSettingsUseDefaultsWithoutWaitingOrExtraFiles()
    {
        var service = new JsonAppSettingsService(path, _ => Assert.Fail("A missing file must not be retried."));

        Assert.Equal(new AppSettings(), service.Current);
        Assert.Null(service.LoadWarning);
        await service.SaveAsync(new AppSettings(), CancellationToken.None);
        Assert.Equal(path, Assert.Single(Directory.GetFiles(directory)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CorruptSettingsAreMovedAside(bool lockedAtFirst)
    {
        File.WriteAllText(path, "{not-json");
        var locked = lockedAtFirst ? Lock() : null;

        var service = new JsonAppSettingsService(path, _ => locked?.Dispose());

        Assert.Equal(new AppSettings(), service.Current);
        var preserved = Assert.Single(Directory.GetFiles(directory));
        Assert.StartsWith(path + ".corrupt-", preserved);
        Assert.Equal("{not-json", File.ReadAllText(preserved));
        await service.SaveAsync(new AppSettings(), CancellationToken.None);
        Assert.Empty(Directory.GetFiles(directory, "settings.json.unread-*"));
    }

    private FileStream Lock() => new(path, FileMode.Open, FileAccess.Read, FileShare.None);

    private JsonAppSettingsService LoadWhileLocked(out TimeSpan waited)
    {
        var total = TimeSpan.Zero;
        using var locked = Lock();
        var service = new JsonAppSettingsService(path, delay => total += delay);
        waited = total;
        return service;
    }
}
