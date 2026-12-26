namespace OnlyWinget.Application.Presentation;

public sealed record OperationResultRow(
    string PackageId,
    string? Source,
    string Status,
    string? ErrorDetails,
    string? Output);
