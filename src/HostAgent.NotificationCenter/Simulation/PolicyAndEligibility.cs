using HostAgent.NotificationCenter.Models;

namespace HostAgent.NotificationCenter.Simulation;

public static class PolicyEvaluator
{
    public static PolicyEvaluation Evaluate(SimulatedPolicySnapshot? snapshot)
    {
        if (snapshot is null || !snapshot.Known)
        {
            return DenyAll(known: false, killSwitch: false, SimulationCodes.PolicyUnknown);
        }

        if (snapshot.KillSwitch)
        {
            return DenyAll(known: true, killSwitch: true, SimulationCodes.PolicyKillSwitch);
        }

        return new PolicyEvaluation(
            Known: true,
            KillSwitch: false,
            LocalInApp: new(NotificationChannel.LocalInApp, true, SimulationCodes.PolicyLocalAllowed),
            PushoverPush: new(
                NotificationChannel.PushoverPush,
                snapshot.EnablePushover,
                snapshot.EnablePushover ? SimulationCodes.PolicyPushoverAllowed : SimulationCodes.PolicyPushoverDisabled),
            Heartbeat: new(
                NotificationChannel.Heartbeat,
                snapshot.EnableHeartbeat,
                snapshot.EnableHeartbeat ? SimulationCodes.PolicyHeartbeatAllowed : SimulationCodes.PolicyHeartbeatDisabled));
    }

    private static PolicyEvaluation DenyAll(bool known, bool killSwitch, string code) => new(
        known,
        killSwitch,
        new(NotificationChannel.LocalInApp, false, code),
        new(NotificationChannel.PushoverPush, false, code),
        new(NotificationChannel.Heartbeat, false, code));
}

public static class EligibilityEvaluator
{
    public static ChannelEligibility Evaluate(
        NotificationPreferences? preferences,
        SimulationReadback? readback,
        PolicyEvaluation? policy,
        SyntheticCredentialFlags? credentials,
        NotificationChannel channel)
    {
        var knownChannel = Enum.IsDefined(channel);
        var definition = knownChannel ? NotificationChannelCatalog.For(channel) : null;
        var decision = policy?.For(channel) ?? new PolicyChannelDecision(channel, false, SimulationCodes.PolicyUnknown);
        var desired = preferences?.IsEnabled(channel) ?? false;
        var readbackAvailable = readback?.IsAvailable == true;
        var revision = readbackAvailable ? readback!.Target!.Revision : (long?)null;
        var credential = definition?.RequiresCredentials == true
            ? credentials?.For(channel) ?? CredentialPresence.Unknown
            : (CredentialPresence?)null;

        if (!knownChannel || definition is null)
        {
            return new(
                channel,
                UserDesiredEnabled: false,
                PolicyAllowed: false,
                PolicyCode: SimulationCodes.InvalidChannel,
                Credentials: credential,
                ReadbackAvailable: readbackAvailable,
                AuthoritativeRevision: revision,
                WouldBeEligible: false,
                ReasonCode: SimulationCodes.InvalidChannel);
        }

        if (!readbackAvailable)
        {
            var availability = readback?.Availability ?? SimulationConfigAvailability.Uncertain;
            return new(
                channel,
                desired,
                decision.Allowed,
                decision.Code,
                credential,
                ReadbackAvailable: false,
                AuthoritativeRevision: null,
                WouldBeEligible: false,
                ReasonCode: ReadbackReason(availability));
        }

        if (!decision.Allowed)
        {
            return new(
                channel,
                desired,
                false,
                decision.Code,
                credential,
                ReadbackAvailable: true,
                AuthoritativeRevision: revision,
                WouldBeEligible: false,
                ReasonCode: decision.Code);
        }

        if (!desired)
        {
            return new(
                channel,
                false,
                true,
                decision.Code,
                credential,
                ReadbackAvailable: true,
                AuthoritativeRevision: revision,
                WouldBeEligible: false,
                ReasonCode: SimulationCodes.UserDisabled);
        }

        if (definition.RequiresCredentials && credential != CredentialPresence.Present)
        {
            return new(
                channel,
                true,
                true,
                decision.Code,
                credential,
                ReadbackAvailable: true,
                AuthoritativeRevision: revision,
                WouldBeEligible: false,
                ReasonCode: credential == CredentialPresence.Absent
                    ? SimulationCodes.CredentialsAbsent
                    : SimulationCodes.CredentialsUnknown);
        }

        var eligibleCode = channel switch
        {
            NotificationChannel.LocalInApp => SimulationCodes.EligibleLocal,
            NotificationChannel.PushoverPush => SimulationCodes.EligiblePushover,
            NotificationChannel.Heartbeat => SimulationCodes.EligibleHeartbeat,
            _ => SimulationCodes.InvalidChannel
        };
        return new(
            channel,
            true,
            true,
            decision.Code,
            credential,
            ReadbackAvailable: true,
            AuthoritativeRevision: revision,
            WouldBeEligible: true,
            ReasonCode: eligibleCode);
    }

    private static string ReadbackReason(SimulationConfigAvailability availability) => availability switch
    {
        SimulationConfigAvailability.Missing => SimulationCodes.ReadbackMissing,
        SimulationConfigAvailability.Corrupt => SimulationCodes.ReadbackCorrupt,
        _ => SimulationCodes.ReadbackUncertain
    };
}

public static class NotificationEventEligibilityEvaluator
{
    public static EventEligibility EvaluateEvent(
        SimulatedEventDefinition? eventDefinition,
        NotificationChannel channel,
        NotificationPreferences? preferences,
        SimulationReadback? readback,
        PolicyEvaluation? policy,
        SyntheticCredentialFlags? credentials)
    {
        if (eventDefinition is null || !SimulatedEventCatalog.IsKnown(eventDefinition))
        {
            return new(channel, false, SimulationCodes.InvalidPayload);
        }

        if (channel == NotificationChannel.Heartbeat)
        {
            return new(channel, false, SimulationCodes.HeartbeatHealthOnly);
        }

        var eligibility = EligibilityEvaluator.Evaluate(preferences, readback, policy, credentials, channel);
        if (!eligibility.WouldBeEligible)
        {
            return new(channel, false, eligibility.ReasonCode);
        }

        if (channel == NotificationChannel.PushoverPush &&
            eventDefinition.Severity == NotificationSeverity.Information)
        {
            return new(channel, false, SimulationCodes.LocalOnlyInformation);
        }

        var filter = channel switch
        {
            NotificationChannel.LocalInApp => preferences!.LocalInApp.Filter,
            NotificationChannel.PushoverPush => preferences!.PushoverPush.Filter,
            _ => null
        };
        if (filter is null ||
            !filter.Matches(eventDefinition.Category, eventDefinition.Severity))
        {
            return new(channel, false, SimulationCodes.FilteredOut);
        }

        return new(channel, true, channel == NotificationChannel.LocalInApp
            ? SimulationCodes.EligibleLocal
            : SimulationCodes.EligiblePushover);
    }
}
