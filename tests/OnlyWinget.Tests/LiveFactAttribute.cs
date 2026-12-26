using System.Runtime.CompilerServices;

namespace OnlyWinget.Tests;

public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("ONLYWINGET_RUN_WINGET_SMOKE") != "1")
        {
            Skip = "Live validation requires ONLYWINGET_RUN_WINGET_SMOKE=1.";
        }
    }
}
