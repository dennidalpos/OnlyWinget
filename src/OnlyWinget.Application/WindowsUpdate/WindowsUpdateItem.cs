namespace OnlyWinget.Application.WindowsUpdate;

public sealed record WindowsUpdateItem(
    WindowsUpdateIdentity Identity,
    string Title,
    string? Description,
    string? Severity,
    IReadOnlyList<string> Categories,
    IReadOnlyList<string> KnowledgeBaseArticles,
    ulong MaxDownloadSize,
    bool IsDownloaded,
    bool RebootRequired,
    WindowsUpdateClassification Classification = WindowsUpdateClassification.Other,
    bool IsHidden = false,
    bool IsUninstallable = false,
    WindowsUpdateOfferingService? Service = null);
