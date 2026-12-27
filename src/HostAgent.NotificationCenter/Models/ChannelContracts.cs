using HostAgent.NotificationCenter.Localization;
using HostAgent.NotificationCenter.Simulation;

namespace HostAgent.NotificationCenter.Models;

public sealed record ChannelDefinition(
    NotificationChannel Channel,
    string NameKey,
    string SummaryKey,
    string DisclosureKey,
    ChannelDeliveryScope Scope,
    ChannelSupportKind Support,
    bool SimulationOnly,
    bool RequiresCredentials);

public static class NotificationChannelCatalog
{
    private static readonly ChannelDefinition[] Definitions =
    [
        new(
            NotificationChannel.LocalInApp,
            UiText.LocalInAppName,
            UiText.LocalInAppSummary,
            UiText.LocalInAppDisclosure,
            ChannelDeliveryScope.LocalOnly,
            ChannelSupportKind.SupportedProductContract,
            SimulationOnly: true,
            RequiresCredentials: false),
        new(
            NotificationChannel.PushoverPush,
            UiText.PushoverName,
            UiText.PushoverSummary,
            UiText.PushoverDisclosure,
            ChannelDeliveryScope.Outbound,
            ChannelSupportKind.SupportedProductContract,
            SimulationOnly: true,
            RequiresCredentials: true),
        new(
            NotificationChannel.Heartbeat,
            UiText.HeartbeatName,
            UiText.HeartbeatSummary,
            UiText.HeartbeatDisclosure,
            ChannelDeliveryScope.Outbound,
            ChannelSupportKind.SupportedProductContract,
            SimulationOnly: true,
            RequiresCredentials: true)
    ];

    public static IReadOnlyList<ChannelDefinition> All { get; } = Array.AsReadOnly(Definitions);

    public static ChannelDefinition For(NotificationChannel channel) => channel switch
    {
        NotificationChannel.LocalInApp => Definitions[0],
        NotificationChannel.PushoverPush => Definitions[1],
        NotificationChannel.Heartbeat => Definitions[2],
        _ => throw new ArgumentOutOfRangeException(nameof(channel))
    };
}

public sealed record FutureFeatureDescriptor(string NameKey, string AvailabilityKey, bool IsLive)
{
    public bool IsAvailable => false;
}

public static class FutureIntegrationCandidates
{
    public static FutureFeatureDescriptor QuietHours { get; } = new(
        UiText.QuietHoursCandidateLabel,
        UiText.FutureUnavailableText,
        IsLive: false);

    public static FutureFeatureDescriptor TimingAndCooldown { get; } = new(
        UiText.CooldownCandidateLabel,
        UiText.FutureUnavailableText,
        IsLive: false);

    public static IReadOnlyList<FutureFeatureDescriptor> All { get; } =
        Array.AsReadOnly([QuietHours, TimingAndCooldown]);

    public static QuietHoursCandidate SampleQuietHours { get; } = new(
        new TimeOnly(22, 0),
        new TimeOnly(7, 0),
        "Europe/Prague");

    public static TimeSpan SampleCooldown { get; } = TimeSpan.FromMinutes(15);
}

public sealed record SyntheticCredentialFlags(
    CredentialPresence PushoverToken,
    CredentialPresence PushoverUser,
    CredentialPresence HeartbeatEndpoint)
{
    public static SyntheticCredentialFlags AllPresent { get; } = new(
        CredentialPresence.Present,
        CredentialPresence.Present,
        CredentialPresence.Present);

    public static SyntheticCredentialFlags AllAbsent { get; } = new(
        CredentialPresence.Absent,
        CredentialPresence.Absent,
        CredentialPresence.Absent);

    public static SyntheticCredentialFlags AllUnknown { get; } = new(
        CredentialPresence.Unknown,
        CredentialPresence.Unknown,
        CredentialPresence.Unknown);

    public CredentialPresence? For(NotificationChannel channel) => channel switch
    {
        NotificationChannel.LocalInApp => null,
        NotificationChannel.PushoverPush => Combine(PushoverToken, PushoverUser),
        NotificationChannel.Heartbeat => HeartbeatEndpoint,
        _ => CredentialPresence.Unknown
    };

    private static CredentialPresence Combine(CredentialPresence first, CredentialPresence second)
    {
        if (first == CredentialPresence.Absent || second == CredentialPresence.Absent)
        {
            return CredentialPresence.Absent;
        }

        if (first == CredentialPresence.Unknown || second == CredentialPresence.Unknown)
        {
            return CredentialPresence.Unknown;
        }

        return CredentialPresence.Present;
    }
}

public sealed record SimulatedPolicySnapshot(
    bool Known,
    bool EnablePushover,
    bool EnableHeartbeat,
    bool KillSwitch)
{
    public static SimulatedPolicySnapshot Allowing { get; } = new(
        Known: true,
        EnablePushover: true,
        EnableHeartbeat: true,
        KillSwitch: false);

    public static SimulatedPolicySnapshot DefaultOff { get; } = new(
        Known: true,
        EnablePushover: false,
        EnableHeartbeat: false,
        KillSwitch: false);

    public static SimulatedPolicySnapshot Unknown { get; } = new(
        Known: false,
        EnablePushover: false,
        EnableHeartbeat: false,
        KillSwitch: false);

    public static SimulatedPolicySnapshot Killed { get; } = new(
        Known: true,
        EnablePushover: true,
        EnableHeartbeat: true,
        KillSwitch: true);
}
