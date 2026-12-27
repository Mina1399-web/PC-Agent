namespace HostAgent.NotificationCenter.Models;

public sealed record ConfigTarget(string TargetId, long Revision)
{
    public const string DefaultProfileId = "simulated.notification-center.profile";

    public static ConfigTarget Initial { get; } = new(DefaultProfileId, 1);

    public bool IsValid => string.Equals(TargetId, DefaultProfileId, StringComparison.Ordinal) && Revision > 0;
}

public sealed record SimulationReadback(
    SimulationConfigAvailability Availability,
    ConfigTarget? Target,
    NotificationPreferences? Preferences,
    DateTimeOffset? SavedAtUtc,
    string? ReasonCode)
{
    public bool SimulationOnly => true;

    public bool IsAvailable =>
        Availability == SimulationConfigAvailability.Available &&
        Target is not null &&
        Target.IsValid &&
        Preferences is not null;

    public static SimulationReadback CreateAvailable(
        ConfigTarget target,
        NotificationPreferences preferences,
        DateTimeOffset savedAtUtc) =>
        new(SimulationConfigAvailability.Available, target, preferences, savedAtUtc, null);

    public static SimulationReadback CreateMissing(string? reasonCode = SimulationCodes.ConfigurationMissing) =>
        new(SimulationConfigAvailability.Missing, null, null, null, reasonCode);

    public static SimulationReadback CreateCorrupt(string? reasonCode = SimulationCodes.ConfigurationCorrupt) =>
        new(SimulationConfigAvailability.Corrupt, null, null, null, reasonCode);

    public static SimulationReadback CreateUncertain(string? reasonCode = SimulationCodes.ConfigurationUncertain) =>
        new(SimulationConfigAvailability.Uncertain, null, null, null, reasonCode);
}

public sealed record SimulationConfigurationSeed(
    SimulationConfigAvailability Availability,
    ConfigTarget? Target,
    NotificationPreferences? Preferences,
    SimulatedPolicySnapshot Policy,
    SyntheticCredentialFlags Credentials,
    DateTimeOffset? SavedAtUtc,
    string? ReasonCode)
{
    public static SimulationConfigurationSeed Normal(DateTimeOffset? savedAtUtc = null) => new(
        SimulationConfigAvailability.Available,
        ConfigTarget.Initial,
        NotificationPreferences.DefaultOff,
        SimulatedPolicySnapshot.Allowing,
        SyntheticCredentialFlags.AllPresent,
        savedAtUtc,
        null);

    public static SimulationConfigurationSeed Missing(
        SimulatedPolicySnapshot? policy = null,
        SyntheticCredentialFlags? credentials = null) => new(
        SimulationConfigAvailability.Missing,
        null,
        null,
        policy ?? SimulatedPolicySnapshot.Allowing,
        credentials ?? SyntheticCredentialFlags.AllPresent,
        null,
        SimulationCodes.ConfigurationMissing);

    public static SimulationConfigurationSeed Corrupt(
        SimulatedPolicySnapshot? policy = null,
        SyntheticCredentialFlags? credentials = null,
        string? reasonCode = null) => new(
        SimulationConfigAvailability.Corrupt,
        null,
        null,
        policy ?? SimulatedPolicySnapshot.Allowing,
        credentials ?? SyntheticCredentialFlags.AllPresent,
        null,
        reasonCode ?? SimulationCodes.ConfigurationCorrupt);

    public static SimulationConfigurationSeed Uncertain(
        SimulatedPolicySnapshot? policy = null,
        SyntheticCredentialFlags? credentials = null) => new(
        SimulationConfigAvailability.Uncertain,
        null,
        null,
        policy ?? SimulatedPolicySnapshot.Allowing,
        credentials ?? SyntheticCredentialFlags.AllPresent,
        null,
        SimulationCodes.ConfigurationUncertain);
}

public sealed record SimulationChangeRequest(
    ConfigTarget? ExpectedTarget,
    NotificationPreferences? ProposedPreferences,
    bool Confirmed);

public sealed record SimulationChangeResult(
    bool Succeeded,
    SimulationReadback Readback,
    string Code,
    IReadOnlyList<string> Issues)
{
    public static SimulationChangeResult Success(SimulationReadback readback, string code = "confirmed") =>
        new(true, readback, code, Array.Empty<string>());

    public static SimulationChangeResult Failure(
        SimulationReadback readback,
        string code,
        IReadOnlyList<string>? issues = null) =>
        new(false, readback, code, issues is null || issues.Count == 0
            ? Array.Empty<string>()
            : Array.AsReadOnly(issues.ToArray()));
}

public sealed record PolicyChannelDecision(
    NotificationChannel Channel,
    bool Allowed,
    string Code);

public sealed record PolicyEvaluation(
    bool Known,
    bool KillSwitch,
    PolicyChannelDecision LocalInApp,
    PolicyChannelDecision PushoverPush,
    PolicyChannelDecision Heartbeat)
{
    public PolicyChannelDecision For(NotificationChannel channel) => channel switch
    {
        NotificationChannel.LocalInApp => LocalInApp,
        NotificationChannel.PushoverPush => PushoverPush,
        NotificationChannel.Heartbeat => Heartbeat,
        _ => new PolicyChannelDecision(channel, false, SimulationCodes.PolicyUnknown)
    };
}

public sealed record ChannelEligibility(
    NotificationChannel Channel,
    bool UserDesiredEnabled,
    bool PolicyAllowed,
    string PolicyCode,
    CredentialPresence? Credentials,
    bool ReadbackAvailable,
    long? AuthoritativeRevision,
    bool WouldBeEligible,
    string ReasonCode)
{
    public bool SimulationOnly => true;
}

public sealed record ChannelOverview(
    ChannelDefinition Definition,
    bool DesiredEnabled,
    PolicyChannelDecision Policy,
    CredentialPresence? Credentials,
    ChannelEligibility Eligibility,
    SimulationReadback Readback);

public sealed record SimulationTestRequest(
    ConfigTarget? ExpectedTarget,
    NotificationChannel Channel,
    SimulationDeliveryScenario Scenario,
    bool Confirmed);

public sealed record SimulationReceipt(
    string ReceiptId,
    bool SimulationOnly,
    string Label,
    NotificationChannel Channel,
    ConfigTarget? Target,
    long? Revision,
    SimulationDeliveryOutcome Outcome,
    string Code,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? RetryAfterUtc)
{
    public bool NoRealTransmission => true;
}

public sealed record EventEligibility(
    NotificationChannel Channel,
    bool Eligible,
    string Code)
{
    public bool SimulationOnly => true;
}
