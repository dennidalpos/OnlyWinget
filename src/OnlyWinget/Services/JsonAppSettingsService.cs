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
    // Load runs synchronously before the UI, so all the waits together stay under one second.
    private static readonly int[] ReadRetryDelaysMs = [50, 100, 200, 400];

    private readonly string filePath;
    private readonly SemaphoreSlim saveGate = new(1, 1);
    private bool preserveBeforeSave;

    public JsonAppSettingsService(string filePath, Action<TimeSpan>? delay = null)
    {
        this.filePath = filePath;
        Current = Load(delay ?? Thread.Sleep);
    }

    public static string DefaultFilePath => Path.Combine(
        AppDataPaths.Root,
        "settings.json");

    public event EventHandler? Changed;

    public AppSettings Current { get; private set; }

    /// <summary>Why the existing file could not be read at startup; the logger is not ready at that point.</summary>
    public string? LoadWarning { get; private set; }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await saveGate.WaitAsync(cancellationToken);
        try
        {
            var directory = Path.GetDirectoryName(filePath)!;
            Directory.CreateDirectory(directory);
            if (preserveBeforeSave)
            {
                PreserveUnreadFile();
                preserveBeforeSave = false;
            }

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

    private AppSettings Load(Action<TimeSpan> delay)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return File.Exists(filePath)
                    ? JsonSerializer.Deserialize(File.ReadAllText(filePath), AppSettingsJsonContext.Default.AppSettings) ?? new AppSettings()
                    : new AppSettings();
            }
            catch (JsonException)
            {
                // Keep the unreadable file for recovery instead of letting the next save overwrite it.
                PreserveCorruptFile(filePath);
                return new AppSettings();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt == ReadRetryDelaysMs.Length)
                {
                    preserveBeforeSave = true;
                    LoadWarning = $"Cannot read '{filePath}', starting with default settings. The file is copied aside before the next save. {exception.Message}";
                    return new AppSettings();
                }

                delay(TimeSpan.FromMilliseconds(ReadRetryDelaysMs[attempt]));
            }
        }
    }

    // Copy rather than move: the original stays in place if the write that follows fails.
    private void PreserveUnreadFile()
    {
        var name = $"{filePath}.unread-{DateTime.Now:yyyyMMdd-HHmmss}";
        var destination = name;
        for (var suffix = 2; ; suffix++)
        {
            try
            {
                File.Copy(filePath, destination, overwrite: false);
                return;
            }
            catch (FileNotFoundException)
            {
                return;
            }
            catch (IOException) when (suffix <= 100 && File.Exists(destination))
            {
                destination = $"{name}-{suffix}";
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new IOException(
                    $"Settings were not saved: the existing file '{filePath}' could not be preserved first. {exception.Message}",
                    exception);
            }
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
