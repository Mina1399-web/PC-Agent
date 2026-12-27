namespace HostAgent.NotificationCenter.Models;

public enum NotificationChannel
{
    LocalInApp,
    PushoverPush,
    Heartbeat
}

public enum NotificationCategory
{
    SystemHealth,
    Storage,
    ThermalPower,
    Network,
    Security,
    Maintenance
}

[Flags]
public enum NotificationCategoryFilter
{
    None = 0,
    SystemHealth = 1 << 0,
    Storage = 1 << 1,
    ThermalPower = 1 << 2,
    Network = 1 << 3,
    Security = 1 << 4,
    Maintenance = 1 << 5,
    All = SystemHealth | Storage | ThermalPower | Network | Security | Maintenance
}

public enum NotificationSeverity
{
    Information,
    Warning,
    High,
    Critical
}

[Flags]
public enum NotificationSeverityFilter
{
    None = 0,
    Information = 1 << 0,
    Warning = 1 << 1,
    High = 1 << 2,
    Critical = 1 << 3,
    All = Information | Warning | High | Critical,
    PushoverSupported = Warning | High | Critical
}

public enum ChannelSupportKind
{
    SupportedProductContract,
    FutureIntegrationCandidate
}

public enum ChannelDeliveryScope
{
    LocalOnly,
    Outbound
}

public enum CredentialPresence
{
    Absent,
    Present,
    Unknown
}

public enum SimulationConfigAvailability
{
    Available,
    Missing,
    Corrupt,
    Uncertain
}

public enum NotificationLanguage
{
    English,
    Czech,
    German
}

public enum SimulationDeliveryScenario
{
    Success,
    Denied,
    RetryableFailed,
    Uncertain,
    Cooldown
}

public enum SimulationDeliveryOutcome
{
    Success,
    Denied,
    RetryableFailed,
    Uncertain,
    Cooldown
}

public enum AgentHealthState
{
    Healthy,
    Degraded
}

public static class NotificationMaskCatalog
{
    public static NotificationCategoryFilter ToMask(NotificationCategory category) => category switch
    {
        NotificationCategory.SystemHealth => NotificationCategoryFilter.SystemHealth,
        NotificationCategory.Storage => NotificationCategoryFilter.Storage,
        NotificationCategory.ThermalPower => NotificationCategoryFilter.ThermalPower,
        NotificationCategory.Network => NotificationCategoryFilter.Network,
        NotificationCategory.Security => NotificationCategoryFilter.Security,
        NotificationCategory.Maintenance => NotificationCategoryFilter.Maintenance,
        _ => throw new ArgumentOutOfRangeException(nameof(category))
    };

    public static NotificationSeverityFilter ToMask(NotificationSeverity severity) => severity switch
    {
        NotificationSeverity.Information => NotificationSeverityFilter.Information,
        NotificationSeverity.Warning => NotificationSeverityFilter.Warning,
        NotificationSeverity.High => NotificationSeverityFilter.High,
        NotificationSeverity.Critical => NotificationSeverityFilter.Critical,
        _ => throw new ArgumentOutOfRangeException(nameof(severity))
    };

    public static bool IsKnown(NotificationCategoryFilter value) =>
        (value & ~NotificationCategoryFilter.All) == 0;

    public static bool IsKnown(NotificationSeverityFilter value) =>
        (value & ~NotificationSeverityFilter.All) == 0;

    public static bool Contains(NotificationCategoryFilter filter, NotificationCategory category) =>
        (filter & ToMask(category)) != 0;

    public static bool Contains(NotificationSeverityFilter filter, NotificationSeverity severity) =>
        (filter & ToMask(severity)) != 0;
}
