using HostAgent.Infrastructure.Security;
using System.Security.Principal;
using System.Text.Json;

namespace HostAgent.Infrastructure.Administration;

public enum PolicyGenerationTransitionPlanStatus { Rejected, NoChange, Planned }

public sealed record PolicyGenerationTransitionPlan(
    PolicyGenerationTransitionPlanStatus Status,
    string? Reason,
    ulong? TargetGeneration,
    ServiceConfiguration? Service,
    HelperConfiguration? Helper,
    IReadOnlyList<InstallerProjectionKind> WriteOrder);

/// <summary>Pure planner only. It never writes projections, journals, or authorizes actions.</summary>
public static class PolicyGenerationTransitionPlanner
{
    public static PolicyGenerationTransitionPlan Plan(
        PolicyGenerationJournalV2Chain current,
        ServiceConfiguration service,
        HelperConfiguration helper,
        OperatingMode target)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(helper);

        if (target is not (OperatingMode.Shadow or OperatingMode.Confirmation)) return Reject("target_mode_invalid");
        if (current.PendingRecord is not null) return Reject("pending_record");
        if (current.RecoveryRequired) return Reject("recovery_required");
        if (current.ActivePolicy is null || current.EffectivePolicyGeneration is null) return Reject("active_policy_missing");
        if (current.EffectivePolicyGeneration.Value != current.ActivePolicy.PolicyGeneration) return Reject("generation_mismatch");
        if (!TryReadKillSwitch(current.ActivePolicy.CanonicalPolicyPayload.AsSpan(), out var killSwitch)
            || service.Mode != (helper.Shadow ? OperatingMode.Shadow : OperatingMode.Confirmation)
            || service.ReadOnly != helper.ReadOnly
            || service.KillSwitch != helper.KillSwitch
            || service.KillSwitch != killSwitch)
            return Reject("projection_mismatch");
        if (service.Mode == target)
            return new(PolicyGenerationTransitionPlanStatus.NoChange, null, current.EffectivePolicyGeneration, null, null, Array.Empty<InstallerProjectionKind>());
        if (current.PolicyGenerationHighWater == ulong.MaxValue) return Reject("generation_overflow");

        var generation = checked(current.PolicyGenerationHighWater + 1);
        var nextShadow = target == OperatingMode.Shadow;
        var nextService = service with { Mode = target, ReadOnly = nextShadow, KillSwitch = killSwitch };
        var nextHelper = helper with { Shadow = nextShadow, ReadOnly = nextShadow, KillSwitch = killSwitch };
        var order = target == OperatingMode.Shadow
            ? new[] { InstallerProjectionKind.Helper, InstallerProjectionKind.Service }
            : new[] { InstallerProjectionKind.Service, InstallerProjectionKind.Helper };
        return new(PolicyGenerationTransitionPlanStatus.Planned, null, generation, nextService, nextHelper, order);

        PolicyGenerationTransitionPlan Reject(string reason) => new(PolicyGenerationTransitionPlanStatus.Rejected, reason, null, null, null, Array.Empty<InstallerProjectionKind>());
    }

    internal static PolicyGenerationTransitionPlan PlanConfiguration(
        PolicyGenerationJournalV2Chain current,
        ServiceConfiguration service,
        HelperConfiguration helper,
        OperatingMode target,
        bool enablePushover,
        bool enableHeartbeat,
        string approverSid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(approverSid);
        var verifiedApproverSid = new SecurityIdentifier(approverSid).Value;
        var transition = Plan(current, service, helper, target);
        if (transition.Status == PolicyGenerationTransitionPlanStatus.Rejected) return transition;

        var desiredService = (transition.Service ?? service) with
        {
            EnablePushover = enablePushover,
            EnableHeartbeat = enableHeartbeat
        };
        // A confirmed entry into Confirmation enrolls only the authenticated caller.
        // Shadow has no active approvers, and a legacy Shadow list must not be
        // implicitly reactivated. Same-mode configuration preserves Helper bytes.
        var desiredHelper = transition.Status == PolicyGenerationTransitionPlanStatus.Planned
            ? (transition.Helper ?? helper) with
            {
                ApproverSids = target == OperatingMode.Shadow
                    ? Array.Empty<string>() : new[] { verifiedApproverSid }
            }
            : helper;
        if (transition.Status == PolicyGenerationTransitionPlanStatus.Planned)
            return transition with { Service = desiredService, Helper = desiredHelper };

        if (service.EnablePushover == desiredService.EnablePushover &&
            service.EnableHeartbeat == desiredService.EnableHeartbeat)
            return transition;

        if (current.PolicyGenerationHighWater == ulong.MaxValue)
            return new(PolicyGenerationTransitionPlanStatus.Rejected, "generation_overflow", null, null, null, Array.Empty<InstallerProjectionKind>());
        var generation = checked(current.PolicyGenerationHighWater + 1);
        return new(PolicyGenerationTransitionPlanStatus.Planned, null, generation, desiredService, desiredHelper,
            new[] { InstallerProjectionKind.Service });
    }

    internal static bool TryReadKillSwitch(ReadOnlySpan<byte> payload, out bool value)
    {
        value = false;
        try
        {
            using var document = JsonDocument.Parse(payload.ToArray(), new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("service", out var service)
                || !root.TryGetProperty("helper", out var helper)) return false;
            if (!ReadOne(service, out var serviceValue) || !ReadOne(helper, out var helperValue)
                || serviceValue != helperValue) return false;
            value = serviceValue;
            return true;
        }
        catch (JsonException) { return false; }

        static bool ReadOne(JsonElement projection, out bool result)
        {
            result = false;
            if (projection.ValueKind != JsonValueKind.Object) return false;
            var found = false;
            foreach (var property in projection.EnumerateObject())
                if (property.NameEquals("killSwitch"))
                {
                    if (found || property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                    found = true; result = property.Value.GetBoolean();
                }
            return found;
        }
    }
}
