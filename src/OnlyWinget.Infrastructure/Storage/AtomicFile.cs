namespace OnlyWinget.Infrastructure.Storage;

internal static class AtomicFile
{
    internal static Task WriteTextAsync(string path, string content, CancellationToken token) =>
        WriteAsync(path, async stream =>
        {
            await using var writer = new StreamWriter(stream, leaveOpen: true);
            await writer.WriteAsync(content.AsMemory(), token).ConfigureAwait(false);
        }, token);

    internal static async Task WriteAsync(string path, Func<Stream, Task> write, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var destination = Path.GetFullPath(path);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetRandomFileName());
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            4096, FileOptions.Asynchronous);
        try
        {
            await using (stream)
            {
                await write(stream).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
                // Reach the disk before the rename, or a power loss can leave an empty file in place of the old one.
                stream.Flush(flushToDisk: true);
            }

            token.ThrowIfCancellationRequested();
            if (File.Exists(destination))
                File.Replace(temporary, destination, null);
            else
                File.Move(temporary, destination);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}
