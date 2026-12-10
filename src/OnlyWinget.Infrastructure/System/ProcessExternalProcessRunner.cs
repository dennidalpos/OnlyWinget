using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using OnlyWinget.Application.System;

namespace OnlyWinget.Infrastructure.System;

public sealed class ProcessExternalProcessRunner : IExternalProcessRunner
{
    public Task<ExternalProcessResult> RunAsync(
        string command,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        IProgress<string>? standardOutputLines = null,
        TimeSpan? timeout = null,
        IProgress<string>? standardErrorLines = null) =>
        RunCoreAsync(command, arguments, cancellationToken, standardOutputLines, timeout, standardErrorLines, null);

    internal Task<ExternalProcessResult> RunWithInputAsync(string command, IReadOnlyList<string> arguments,
        string input, IProgress<string>? output, CancellationToken token) =>
        RunCoreAsync(command, arguments, token, output, Timeout.InfiniteTimeSpan, null, input);

    internal static string? ResolveExecutable(string command, string? searchPath)
    {
        if (Path.IsPathFullyQualified(command)) return command;
        if (command != Path.GetFileName(command) || command.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return null;

        if (OperatingSystem.IsWindows() && command.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

        // Never let CreateProcess search the application or working directory implicitly.
        var fileName = OperatingSystem.IsWindows() && !Path.HasExtension(command) ? command + ".exe" : command;
        foreach (var entry in (searchPath ?? string.Empty).Split(Path.PathSeparator))
        {
            // A user PATH stored as REG_SZ reaches the process with %USERPROFILE% still unexpanded, which
            // would hide the WindowsApps folder that holds winget.
            var directory = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));
            if (!Path.IsPathFullyQualified(directory)) continue;
            var candidate = Path.Combine(directory, fileName);
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    private static async Task<ExternalProcessResult> RunCoreAsync(
        string command, IReadOnlyList<string> arguments, CancellationToken cancellationToken,
        IProgress<string>? standardOutputLines, TimeSpan? timeout, IProgress<string>? standardErrorLines,
        string? input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentNullException.ThrowIfNull(arguments);

        var actualTimeout = timeout ?? TimeSpan.FromSeconds(120);

        using var timeoutCts = actualTimeout != Timeout.InfiniteTimeSpan
            ? new CancellationTokenSource(actualTimeout)
            : null;
        using var linkedCts = timeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token)
            : null;
        var effectiveToken = linkedCts?.Token ?? cancellationToken;

        effectiveToken.ThrowIfCancellationRequested();
        using var process = new Process();
        var executable = ResolveExecutable(command, Environment.GetEnvironmentVariable("PATH"));
        if (executable is null)
            return new ExternalProcessResult(9009, string.Empty, $"Executable not found on PATH: {command}");
        process.StartInfo.FileName = executable;
        process.StartInfo.UseShellExecute = false;
        process.StartInfo.CreateNoWindow = true;
        process.StartInfo.RedirectStandardInput = input is not null;
        process.StartInfo.RedirectStandardOutput = true;
        process.StartInfo.RedirectStandardError = true;
        process.StartInfo.StandardOutputEncoding = Encoding.UTF8;
        process.StartInfo.StandardErrorEncoding = Encoding.UTF8;
        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        try
        {
            try
            {
                effectiveToken.ThrowIfCancellationRequested();
                process.Start();
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return new ExternalProcessResult(9009, string.Empty, exception.Message);
            }

            var standardOutput = ReadOutputAsync(process.StandardOutput, standardOutputLines, effectiveToken);
            var standardError = ReadOutputAsync(process.StandardError, standardErrorLines, effectiveToken);
            var standardInput = input is null ? Task.CompletedTask :
                WriteInputAsync(process.StandardInput.BaseStream, input, effectiveToken);
            try
            {
                // A failed reader must not leave the child blocked on a full pipe.
                var tasks = new[] { process.WaitForExitAsync(effectiveToken), standardInput, standardOutput, standardError };
                await foreach (var completed in Task.WhenEach(tasks).WithCancellation(effectiveToken).ConfigureAwait(false))
                {
                    await completed.ConfigureAwait(false);
                }
                effectiveToken.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                if (timeoutCts is not null && timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"Process execution timed out after {actualTimeout.TotalSeconds} seconds: {command}");
                }
                throw;
            }
            catch
            {
                TryKill(process);
                throw;
            }

            return new ExternalProcessResult(process.ExitCode,
                await standardOutput.ConfigureAwait(false), await standardError.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            global::System.Diagnostics.Debug.WriteLine($"ProcessExternalProcessRunner.RunAsync (general): {exception}");
            return new ExternalProcessResult(-1, string.Empty, exception.Message);
        }
    }

    private static async Task WriteInputAsync(Stream stream, string input, CancellationToken token)
    {
        await using var ownedStream = stream;
        await ownedStream.WriteAsync(Encoding.UTF8.GetBytes(input), token).ConfigureAwait(false);
    }

    private static async Task<string> ReadOutputAsync(
        StreamReader reader,
        IProgress<string>? outputLines,
        CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        var currentLine = new StringBuilder();
        var buffer = new char[256];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            output.Append(buffer, 0, read);
            for (var index = 0; index < read; index++)
            {
                if (buffer[index] is '\r' or '\n')
                {
                    ReportLine(currentLine, outputLines);
                }
                else
                {
                    currentLine.Append(buffer[index]);
                }
            }
        }

        ReportLine(currentLine, outputLines);
        return output.ToString();
    }

    private static void ReportLine(StringBuilder line, IProgress<string>? outputLines)
    {
        if (line.Length > 0)
        {
            outputLines?.Report(line.ToString());
            line.Clear();
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Win32Exception exception)
        {
            global::System.Diagnostics.Debug.WriteLine($"[ProcessRunner] Failed to kill process tree due to a Win32 error: {exception.Message} (Error code: {exception.NativeErrorCode})");
        }
        catch (InvalidOperationException exception)
        {
            global::System.Diagnostics.Debug.WriteLine($"[ProcessRunner] Failed to kill process tree because process was invalid/already closed: {exception.Message}");
        }
        catch (Exception exception)
        {
            global::System.Diagnostics.Debug.WriteLine($"[ProcessRunner] Unexpected exception when killing process tree: {exception}");
        }
    }
}
