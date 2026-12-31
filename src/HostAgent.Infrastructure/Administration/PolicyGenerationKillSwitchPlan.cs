using System.Collections.Immutable;
using System.Text.Json;
using HostAgent.Infrastructure.Security;

namespace HostAgent.Infrastructure.Administration;

// Deliberately separate from the mode-transition result: the existing writer/codec
// cannot accept this plan. No authorization, journal mutation, or I/O occurs here.
internal sealed record PolicyGenerationKillSwitchPlan(
    PolicyGenerationTransitionPlanStatus Status,
    string? Reason,
    ulong? TargetGeneration,
    ServiceConfiguration? Service,
    HelperConfiguration? Helper,
    ImmutableArray<InstallerProjectionKind> WriteOrder);

internal static class PolicyGenerationKillSwitchPlanner
{
    internal static PolicyGenerationKillSwitchPlan Plan(
        PolicyGenerationJournalV2Chain current,
        byte[] serviceBytes,
        byte[] helperBytes,
        bool target)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(serviceBytes);
        ArgumentNullException.ThrowIfNull(helperBytes);
        if (current.PendingRecord is not null) return Reject("pending_record");
        if (current.RecoveryRequired) return Reject("recovery_required");
        if (current.ActivePolicy is not { InstalledIdentity: { } identity } active ||
            current.EffectivePolicyGeneration is not > 0) return Reject("active_policy_missing");
        if (current.EffectivePolicyGeneration != active.PolicyGeneration ||
            current.PolicyGenerationHighWater < active.PolicyGeneration) return Reject("generation_mismatch");

        // Capture both exact supplied bytes; unrelated changes or an unsigned/stale
        // projection cannot be silently incorporated into a proposed operation.
        try
        {
            var service = ServiceConfiguration.Parse(serviceBytes);
            var helper = HelperConfiguration.Parse(helperBytes);
            var pair = InstallerProjectionPairParser.Capture(serviceBytes, helperBytes, identity);
            if (pair.Service?.RawFileSha256 != active.ServiceProjectionSha256 ||
                pair.Helper?.RawFileSha256 != active.HelperProjectionSha256 ||
                !pair.CanonicalPolicyPayload.AsSpan().SequenceEqual(active.CanonicalPolicyPayload.AsSpan()) ||
                service.ReadOnly != (service.Mode == OperatingMode.Shadow) ||
                helper.Shadow != (service.Mode == OperatingMode.Shadow) ||
                helper.ReadOnly != service.ReadOnly || helper.KillSwitch != service.KillSwitch)
                return Reject("projection_pair_mismatch");
            if (service.KillSwitch == target)
                return new(PolicyGenerationTransitionPlanStatus.NoChange, null, active.PolicyGeneration,
                    null, null, []);
            if (current.PolicyGenerationHighWater == ulong.MaxValue || current.JournalSequence > ulong.MaxValue - 2)
                return Reject("generation_overflow");
            return new(PolicyGenerationTransitionPlanStatus.Planned, null, current.PolicyGenerationHighWater + 1,
                service with { KillSwitch = target }, helper with { KillSwitch = target },
                target ? [InstallerProjectionKind.Helper, InstallerProjectionKind.Service]
                    : [InstallerProjectionKind.Service, InstallerProjectionKind.Helper]);
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or JsonException or
            InvalidOperationException or NotSupportedException or NullReferenceException)
        {
            return Reject("projection_pair_invalid");
        }
    }

    private static PolicyGenerationKillSwitchPlan Reject(string reason) => new(
        PolicyGenerationTransitionPlanStatus.Rejected, reason, null, null, null, []);
}
