using System.Text.Json;
using System.Text.Json.Serialization;
using HostAgent.NotificationCenter.Models;

namespace HostAgent.NotificationCenter.Simulation;

public sealed record SimulatedEventDefinition(
    string EventCode,
    NotificationCategory Category,
    NotificationSeverity Severity);

public static class SimulatedEventCatalog
{
    private static readonly SimulatedEventDefinition[] Definitions =
    [
        new("sim_system_health_degraded", NotificationCategory.SystemHealth, NotificationSeverity.Warning),
        new("sim_storage_capacity_low", NotificationCategory.Storage, NotificationSeverity.High),
        new("sim_thermal_pressure", NotificationCategory.ThermalPower, NotificationSeverity.High),
        new("sim_network_probe_failed", NotificationCategory.Network, NotificationSeverity.Warning),
        new("sim_security_event_detected", NotificationCategory.Security, NotificationSeverity.Critical),
        new("sim_maintenance_window_missed", NotificationCategory.Maintenance, NotificationSeverity.Information)
    ];

    public static IReadOnlyList<SimulatedEventDefinition> All { get; } = Array.AsReadOnly(Definitions);

    public static SimulatedEventDefinition SampleThermalPressure => Definitions[2];

    public static bool IsKnown(SimulatedEventDefinition? definition) =>
        definition is not null && Array.IndexOf(Definitions, definition) >= 0;

    public static SimulatedEventDefinition? Find(string? eventCode)
    {
        if (string.IsNullOrEmpty(eventCode))
        {
            return null;
        }

        foreach (var definition in Definitions)
        {
            if (string.Equals(definition.EventCode, eventCode, StringComparison.Ordinal))
            {
                return definition;
            }
        }

        return null;
    }
}

public sealed record MinimalPayloadPreview(
    bool SimulationOnly,
    string Channel,
    bool LeavesDeviceIfLive,
    string? SyntheticEventCode,
    string? Category,
    string? Severity,
    int? PushoverPriority,
    DateTimeOffset? EventMinuteUtc,
    string? HeartbeatState,
    DateTimeOffset? ObservedMinuteUtc)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
}

public sealed record PayloadBuildResult(
    bool Succeeded,
    string Code,
    MinimalPayloadPreview? Payload)
{
    public static PayloadBuildResult Failure(string code) => new(false, code, null);
}

public static class SimulatedPayloadBuilder
{
    public static PayloadBuildResult BuildEventPayload(
        NotificationChannel channel,
        SimulatedEventDefinition? eventDefinition,
        DateTimeOffset occurredAtUtc)
    {
        if (!Enum.IsDefined(channel) || !SimulatedEventCatalog.IsKnown(eventDefinition))
        {
            return PayloadBuildResult.Failure(SimulationCodes.InvalidPayload);
        }

        if (channel == NotificationChannel.Heartbeat)
        {
            return PayloadBuildResult.Failure(SimulationCodes.HeartbeatHealthOnly);
        }

        if (channel == NotificationChannel.PushoverPush &&
            eventDefinition!.Severity == NotificationSeverity.Information)
        {
            return PayloadBuildResult.Failure(SimulationCodes.PushoverInformationLocalOnly);
        }

        var isLocal = channel == NotificationChannel.LocalInApp;
        var priority = isLocal ? (int?)null : PushoverPriority(eventDefinition!.Severity);
        var payload = new MinimalPayloadPreview(
            SimulationOnly: true,
            Channel: ChannelCode(channel),
            LeavesDeviceIfLive: !isLocal,
            SyntheticEventCode: eventDefinition!.EventCode,
            Category: isLocal ? CategoryCode(eventDefinition.Category) : null,
            Severity: SeverityCode(eventDefinition.Severity),
            PushoverPriority: priority,
            EventMinuteUtc: MinuteBucket(occurredAtUtc),
            HeartbeatState: null,
            ObservedMinuteUtc: null);
        return new(true, "payload_preview", payload);
    }

    public static PayloadBuildResult BuildHeartbeatPayload(
        AgentHealthState state,
        DateTimeOffset observedAtUtc)
    {
        if (!Enum.IsDefined(state))
        {
            return PayloadBuildResult.Failure(SimulationCodes.InvalidPayload);
        }

        var payload = new MinimalPayloadPreview(
            SimulationOnly: true,
            Channel: ChannelCode(NotificationChannel.Heartbeat),
            LeavesDeviceIfLive: true,
            SyntheticEventCode: null,
            Category: null,
            Severity: null,
            PushoverPriority: null,
            EventMinuteUtc: null,
            HeartbeatState: state == AgentHealthState.Degraded ? "degraded" : "healthy",
            ObservedMinuteUtc: MinuteBucket(observedAtUtc));
        return new(true, "payload_preview", payload);
    }

    private static int PushoverPriority(NotificationSeverity severity) => severity switch
    {
        NotificationSeverity.Warning => 0,
        NotificationSeverity.High => 1,
        NotificationSeverity.Critical => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(severity))
    };

    private static string ChannelCode(NotificationChannel channel) => channel switch
    {
        NotificationChannel.LocalInApp => "local_in_app",
        NotificationChannel.PushoverPush => "pushover_push",
        NotificationChannel.Heartbeat => "heartbeat",
        _ => throw new ArgumentOutOfRangeException(nameof(channel))
    };

    private static string CategoryCode(NotificationCategory category) => category switch
    {
        NotificationCategory.SystemHealth => "system_health",
        NotificationCategory.Storage => "storage",
        NotificationCategory.ThermalPower => "thermal_power",
        NotificationCategory.Network => "network",
        NotificationCategory.Security => "security",
        NotificationCategory.Maintenance => "maintenance",
        _ => throw new ArgumentOutOfRangeException(nameof(category))
    };

    private static string SeverityCode(NotificationSeverity severity) => severity switch
    {
        NotificationSeverity.Information => "information",
        NotificationSeverity.Warning => "warning",
        NotificationSeverity.High => "high",
        NotificationSeverity.Critical => "critical",
        _ => throw new ArgumentOutOfRangeException(nameof(severity))
    };

    private static DateTimeOffset MinuteBucket(DateTimeOffset instant)
    {
        var utc = instant.ToUniversalTime();
        var truncatedTicks = utc.UtcTicks - (utc.UtcTicks % TimeSpan.TicksPerMinute);
        return new DateTimeOffset(truncatedTicks, TimeSpan.Zero);
    }
}
