using OnlyWinget.Infrastructure.Storage;
using OnlyWinget.Infrastructure.System;

namespace OnlyWinget.Tests;

public sealed class FileAndProcessSafetyTests
{
    private sealed class FailingProgress : IProgress<string>
    {
        public void Report(string value) => throw new IOException("Output consumer failed");
    }

    [Fact]
    public async Task OutputFailureCannotBeReportedAsSuccess()
    {
        var result = await new ProcessExternalProcessRunner().RunAsync("powershell.exe",
            ["-NoProfile", "-Command", "Write-Output 'test'"], CancellationToken.None, new FailingProgress());
        Assert.False(result.Succeeded);
        Assert.Contains("Output consumer failed", result.StandardError);
    }

    [Fact]
    public async Task CancelledRestartRequestsNeverLaunchTheSystemCommand()
    {
        var service = new ShutdownRestartService { StartProcess = _ => throw new IOException("Unexpected launch") };
        var token = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ScheduleRestartAsync(TimeSpan.Zero, "Test", token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CancelRestartAsync(token));
    }

    [Fact]
    public void ExecutableSearchRequiresAnExplicitAbsoluteDirectory()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "winget.exe");
            File.WriteAllText(path, "");
            var name = OperatingSystem.IsWindows() ? "winget" : "winget.exe";
            Assert.Null(ProcessExternalProcessRunner.ResolveExecutable(name, "."));
            Assert.Null(ProcessExternalProcessRunner.ResolveExecutable(Path.Combine(".", name), directory.FullName));
            Assert.Equal(path, ProcessExternalProcessRunner.ResolveExecutable(name, directory.FullName));
            Assert.Equal(path, ProcessExternalProcessRunner.ResolveExecutable(path, null));

            Environment.SetEnvironmentVariable("ONLYWINGET_TEST_DIR", directory.FullName);
            try
            {
                Assert.Equal(path, ProcessExternalProcessRunner.ResolveExecutable(name, "%ONLYWINGET_TEST_DIR%"));
            }
            finally
            {
                Environment.SetEnvironmentVariable("ONLYWINGET_TEST_DIR", null);
            }
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task InterruptedWritesPreserveDestinationAndUnrelatedTemporaryFile()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "export.json");
            File.WriteAllText(path + ".tmp", "unrelated");
            await AtomicFile.WriteTextAsync(path, "original", CancellationToken.None);
            using var cancellation = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AtomicFile.WriteAsync(path, stream =>
            {
                stream.WriteByte(1);
                cancellation.Cancel();
                return Task.CompletedTask;
            }, cancellation.Token));
            await Assert.ThrowsAsync<IOException>(() => AtomicFile.WriteAsync(path, stream =>
            {
                stream.WriteByte(2);
                throw new IOException();
            }, CancellationToken.None));
            Assert.Equal("original", File.ReadAllText(path));
            await AtomicFile.WriteTextAsync(path, "updated", CancellationToken.None);
            Assert.Equal("updated", File.ReadAllText(path));
            Assert.Equal("unrelated", File.ReadAllText(path + ".tmp"));
            Assert.Equal(2, directory.GetFiles().Length);
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
