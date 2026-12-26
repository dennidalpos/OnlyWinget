using OnlyWinget.Domain.Packages;

namespace OnlyWinget.Application.Winget;

/// <summary>
/// How the packages of the last package operation ended. Each package counts once. The progress cannot tell this:
/// it stops at the last package that ran, which is not always the one that failed.
/// </summary>
public sealed record OperationSummary(
    int Succeeded,
    int Skipped,
    IReadOnlyList<string> Failed,
    IReadOnlyList<string> Interrupted,
    int NotStarted)
{
    public bool IsComplete => Failed.Count == 0 && Interrupted.Count == 0 && NotStarted == 0;

    /// <summary>Returns null when no package was handled, for example after an early cancellation.</summary>
    /// <param name="results">The recorded results.</param>
    /// <param name="planned">The number of packages in the operation.</param>
    /// <param name="finalAction">
    /// Set when a package takes more than one step, such as a reinstall: it succeeds only when this last step does.
    /// </param>
    public static OperationSummary? Create(
        IReadOnlyList<OperationExecutionResult> results, int planned, PackageAction? finalAction = null)
    {
        var packages = finalAction is null
            ? results.Select(result => new[] { result }).ToArray()
            : results.GroupBy(result => result.Selection.Package.Id, StringComparer.OrdinalIgnoreCase)
                .Select(steps => steps.ToArray()).ToArray();
        int succeeded = 0, skipped = 0, notStarted = Math.Max(0, planned - packages.Length);
        List<string> failed = [], interrupted = [];
        foreach (var steps in packages)
        {
            var id = steps[0].Selection.Package.Id;
            var unsuccessful = steps.Where(step => !step.Succeeded).ToArray();
            if (unsuccessful.Any(step => step.Error?.Kind != WingetErrorKind.Cancelled)) failed.Add(id);
            else if (unsuccessful.Length > 0 && steps.All(step => step.AttemptCount == 0)) notStarted++;
            else if (unsuccessful.Length > 0 || (finalAction is not null && steps.All(step => step.Selection.Action != finalAction))) interrupted.Add(id);
            else if (steps.All(WasSkipped)) skipped++;
            else succeeded++;
        }

        return succeeded + skipped + failed.Count + interrupted.Count == 0
            ? null
            : new OperationSummary(succeeded, skipped, failed, interrupted, notStarted);
    }

    private static bool WasSkipped(OperationExecutionResult result) =>
        result.AttemptCount == 0 || result.Error?.Kind is WingetErrorKind.NoUpdates or WingetErrorKind.AlreadyInstalled;
}
