namespace OnlyWinget.Application.WindowsUpdate;

public sealed record WindowsUpdateOperationOutcome<T>(
    bool Succeeded,
    IReadOnlyList<T> Rows,
    string RawOutput,
    WindowsUpdateError? Error)
{
    /// <summary>Additional services that could not be searched. Never null, also when the worker JSON omits it.</summary>
    public IReadOnlyList<WindowsUpdateServiceWarning> Warnings { get; init => field = value ?? []; } = [];

    /// <summary>
    /// The operation was cancelled after some rows were processed; the rows are kept. A cancellation without rows is an
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    public bool IsCancelled { get; init; }

    public static WindowsUpdateOperationOutcome<T> Success(IReadOnlyList<T> rows, string rawOutput) =>
        new(true, rows, rawOutput, null);

    public static WindowsUpdateOperationOutcome<T> Failure(WindowsUpdateError error, string rawOutput) =>
        new(false, [], rawOutput, error);

    public static WindowsUpdateOperationOutcome<T> Cancelled(IReadOnlyList<T> processedRows) =>
        new(false, processedRows, string.Empty,
            new WindowsUpdateError("The operation was cancelled after some updates were already processed. Check Windows Update before retrying."))
        { IsCancelled = true };
}
