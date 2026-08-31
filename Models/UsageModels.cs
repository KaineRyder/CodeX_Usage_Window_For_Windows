namespace CodeXUsageFloat.Models;

public enum PlanTier
{
    Unknown,
    Free,
    Go,
    Plus,
    Pro,
    Pro5x,
    Pro20x,
    Business,
    Edu,
    Enterprise,
}

public enum UsageSource
{
    None,
    AppServer,
    Cli,
    Clipboard,
}

public enum DisplayMode
{
    Full,
    Widget,
    Edge,
}

public enum EdgeDock
{
    None,
    Left,
    Right,
    Top,
    Bottom,
}

public enum EdgeUsageWindow
{
    FiveHour,
    Weekly,
}

public sealed record UsageWindowSnapshot(int? RemainingPercent, DateTimeOffset? ResetAt);

public sealed record UsageSnapshot(
    string AccountName,
    string AccountEmail,
    PlanTier Plan,
    string ModelName,
    int? RemainingPercent,
    int? AvailableResetCount,
    DateTimeOffset? NextResetAt,
    decimal? CreditsRemaining,
    DateTimeOffset UpdatedAt,
    UsageSource Source,
    string? Warning)
{
    public UsageWindowSnapshot? FiveHourWindow { get; init; }
    public UsageWindowSnapshot? WeeklyWindow { get; init; }

    public static UsageSnapshot Empty(string warning) => new(
        "未登录",
        string.Empty,
        PlanTier.Unknown,
        "Codex",
        null,
        null,
        null,
        null,
        DateTimeOffset.Now,
        UsageSource.None,
        warning);
}

public sealed record LoginStatus(bool IsLoggedIn, string Method, string AccountName, string? Warning);

public sealed class AppSettings
{
    public string CustomAccountName { get; set; } = string.Empty;
    public string CustomAvatarPath { get; set; } = string.Empty;
    public bool LaunchOnStart { get; set; } = true;
    public bool SnapToEdge { get; set; } = true;
    public bool AnimateChanges { get; set; } = true;
    public double Opacity { get; set; } = 1.0;
    public string Theme { get; set; } = "Light";
    public string HighColor { get; set; } = "#FF921F";
    public string MidColor { get; set; } = "#E5A21A";
    public string LowColor { get; set; } = "#D94A56";
    public int HighThreshold { get; set; } = 50;
    public int LowThreshold { get; set; } = 20;
    public double CornerRadius { get; set; } = 30;
    public double WindowScale { get; set; } = 1.0;
    public int RefreshMinutes { get; set; } = 1;
    public bool StartWidgetMode { get; set; }
    public EdgeUsageWindow EdgeUsageWindow { get; set; } = EdgeUsageWindow.FiveHour;
}
