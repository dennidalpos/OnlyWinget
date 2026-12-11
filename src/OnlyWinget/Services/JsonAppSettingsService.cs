using System.Text.Json;
using System.Text.Json.Serialization;
using OnlyWinget.Application.Storage;
using OnlyWinget.Infrastructure.Storage;

namespace OnlyWinget.Services;

[JsonSerializable(typeof(AppSettings))]
[JsonSourceGenerationOptions(WriteIndented = true, AllowDuplicateProperties = false)]
internal partial class AppSettingsJsonContext : JsonSerializerContext
{
}

internal sealed class JsonAppSettingsService : IAppSettingsService
{
    private readonly string filePath;
    private readonly SemaphoreSlim saveGate = new(1, 1);

    public JsonAppSettingsService(string filePath)
    {
        this.filePath = filePath;
        Current = Load(filePath);
    }

    public static string DefaultFilePath => Path.Combine(
        AppDataPaths.Root,
        "settings.json");

    public event EventHandler? Changed;

    public AppSettings Current { get; private set; }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await saveGate.WaitAsync(cancellationToken);
        try
        {
            var directory = Path.GetDirectoryName(filePath)!;
            Directory.CreateDirectory(directory);
            await AtomicFile.WriteTextAsync(
                filePath,
                JsonSerializer.Serialize(settings, AppSettingsJsonContext.Default.AppSettings),
                cancellationToken);
            Current = settings;
        }
        finally
        {
            saveGate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public Task ResetAsync(CancellationToken cancellationToken) => SaveAsync(new AppSettings(), cancellationToken);

    private static AppSettings Load(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize(File.ReadAllText(path), AppSettingsJsonContext.Default.AppSettings) ?? new AppSettings()
                : new AppSettings();
        }
        catch (JsonException)
        {
            // Keep the unreadable file for recovery instead of letting the next save overwrite it.
            PreserveCorruptFile(path);
            return new AppSettings();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new AppSettings();
        }
    }

    private static void PreserveCorruptFile(string path)
    {
        try
        {
            File.Move(path, $"{path}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}", overwrite: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            global::System.Diagnostics.Debug.WriteLine($"JsonAppSettingsService: cannot preserve corrupt settings: {exception.Message}");
        }
    }
}
