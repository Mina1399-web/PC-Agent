namespace HostAgent.PowerDiagnostics.Models;

public enum PowerPlanKind
{
    Balanced,
    HighPerformance,
    PowerSaver,
    Other
}

public enum PowerSettingTarget
{
    AcSleep,
    DcSleep,
    AcDisplay,
    DcDisplay
}

public enum PowerControlOutcome
{
    Succeeded,
    Unsupported,
    Unauthorized,
    InvalidRequest,
    Failed,
    Canceled
}

public sealed record PowerPlanOption(
    Guid Guid,
    string Name,
    bool IsActive,
    PowerPlanKind Kind);

public sealed record PowerPlanCatalog(
    DataAvailability Availability,
    IReadOnlyList<PowerPlanOption> Plans,
    Guid? ActiveSchemeGuid,
    string? FailureCode,
    string DataSource);

public sealed record PowerTimeoutOption(
    int Minutes,
    string LabelKey,
    bool IsNever);

public sealed record PowerControlResult(
    PowerControlOutcome Outcome,
    string Operation,
    string? ErrorCode,
    string? Detail,
    DateTimeOffset CompletedAtUtc)
{
    public bool Succeeded => Outcome == PowerControlOutcome.Succeeded;
}

public sealed record PowerPlanSwitchResult(
    PowerControlResult Result,
    Guid? PreviousSchemeGuid,
    Guid? ActiveSchemeGuid);

public sealed record PowerTimeoutUpdateResult(
    PowerControlResult Result,
    PowerSettingTarget Target,
    PowerTimeout RequestedTimeout,
    PowerTimeout? ReadBackTimeout,
    Guid? SchemeGuid = null,
    bool ConfigurationSaved = false,
    bool SchemeActivated = false,
    bool ReadBackVerified = false,
    Guid? ActualActiveSchemeGuid = null);

public static class PowerControlOptions
{
    public const int MaxTimeoutMinutes = 1440;

    public static IReadOnlyList<PowerTimeoutOption> TimeoutChoices { get; } =
    [
        new(0, "TimeoutNever", true),
        new(1, "TimeoutOneMinute", false),
        new(2, "TimeoutTwoMinutes", false),
        new(5, "TimeoutFiveMinutes", false),
        new(10, "TimeoutTenMinutes", false),
        new(15, "TimeoutFifteenMinutes", false),
        new(20, "TimeoutTwentyMinutes", false),
        new(30, "TimeoutThirtyMinutes", false),
        new(45, "TimeoutFortyFiveMinutes", false),
        new(60, "TimeoutOneHour", false),
        new(90, "TimeoutNinetyMinutes", false),
        new(120, "TimeoutTwoHours", false),
        new(180, "TimeoutThreeHours", false),
        new(240, "TimeoutFourHours", false)
    ];

    public static IReadOnlyList<Guid> BuiltInSchemeGuids { get; } =
    [
        new("381b4222-f694-41f0-9685-ff5bb260df2e"),
        new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c"),
        new("a1841308-3541-4fab-bc81-f71556f20b4a")
    ];

    public static PowerPlanKind ClassifyPlan(Guid guid) =>
        guid switch
        {
            { } g when g == BuiltInSchemeGuids[0] => PowerPlanKind.Balanced,
            { } g when g == BuiltInSchemeGuids[1] => PowerPlanKind.HighPerformance,
            { } g when g == BuiltInSchemeGuids[2] => PowerPlanKind.PowerSaver,
            _ => PowerPlanKind.Other
        };
}
