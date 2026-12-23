namespace OnlyWinget.Application.WindowsUpdate;

public sealed record WindowsUpdateOperationOutcome<T>(
    bool Succeeded,
    IReadOnlyList<T> Rows,
    string RawOutput,
    WindowsUpdateError? Error)
{
    /// <summary>Additional services that could not be searched. Never null, also when the worker JSON omits it.</summary>
    public IReadOnlyList<WindowsUpdateServiceWarning> Warnings { get; init => field = value ?? []; } = [];

    public static WindowsUpdateOperationOutcome<T> Success(IReadOnlyList<T> rows, string rawOutput) =>
        new(true, rows, rawOutput, null);

    public static WindowsUpdateOperationOutcome<T> Failure(WindowsUpdateError error, string rawOutput) =>
        new(false, [], rawOutput, error);
}
