namespace HostAgent.Core.Contracts;

// Pure, redacted evidence about configuration readiness. Nothing here grants
// authorization to change configuration or asserts that a delivery took place.
public enum OutboundReadinessChannel { Pushover = 1, Heartbeat = 2 }
public enum OutboundReadinessState { Disabled, KnownMissing, PresentUnverified, KnownVerified, Unknown, StaleGeneration, IdentityMismatch }
public enum OutboundReadinessFailureCode
{
    None, Disabled, InvalidRequest, DuplicateEvidence,
    PolicyMissing, PolicyUnknown, PolicyDenied, PolicyExpired, PolicyFuture,
    PolicyGenerationMissing, PolicyGenerationMismatch,
    RequirementsEvidenceMissing, RequirementsEvidencePartial,
    RequirementsMissing, RequirementsPartial, RequirementsUnknown, RequirementsDenied,
    RequirementsExpired, RequirementsFuture, RequirementsGenerationMissing, RequirementsGenerationMismatch,
    IdentityMissing, IdentityUnknown, IdentityDenied, IdentityExpired, IdentityFuture,
    IdentityMismatch, IdentityNotIndependent, IdentityGenerationMissing, IdentityGenerationMismatch,
    ReadbackMissing, ReadbackPartial, ReadbackUnknown, ReadbackDenied, ReadbackExpired,
    ReadbackFuture, ReadbackMismatch, ReadbackNotIndependent, ReadbackGenerationMissing, ReadbackGenerationMismatch,
    ReadbackIdentityMismatch
}
public enum OutboundReadinessAuthorization { Unknown, Approved, Denied }
public enum OutboundReadinessPresenceState { Unknown, Missing, Present, Denied }
public enum OutboundReadinessVerification { Unknown, Verified, Mismatch, Denied }

// An exact positive generation number, not a secret-bearing string or identity.
public readonly record struct OutboundReadinessGeneration(ulong Value)
{
    public bool IsValid => Value != 0;
}

public sealed record OutboundReadinessPolicyEvidence(
    OutboundReadinessChannel Channel,
    OutboundReadinessGeneration? Generation,
    OutboundReadinessAuthorization Authorization,
    bool ChannelEnabled,
    DateTimeOffset ObservedAtUtc);

public sealed record OutboundReadinessIdentityEvidence(
    OutboundReadinessChannel Channel,
    OutboundReadinessGeneration? Generation,
    OutboundReadinessVerification Verification,
    bool IndependentlyVerified,
    DateTimeOffset ObservedAtUtc);

public sealed record OutboundReadinessPresenceEvidence(
    OutboundReadinessChannel Channel,
    OutboundReadinessGeneration? Generation,
    SecretName Subject,
    OutboundReadinessPresenceState State,
    DateTimeOffset ObservedAtUtc);

public sealed record OutboundReadinessReadbackEvidence(
    OutboundReadinessChannel Channel,
    OutboundReadinessGeneration? Generation,
    SecretName Subject,
    OutboundReadinessVerification Verification,
    OutboundReadinessVerification IdentityMatch,
    bool IndependentlyVerified,
    DateTimeOffset ObservedAtUtc);

public sealed record OutboundReadinessRequest(
    OutboundReadinessChannel Channel,
    OutboundReadinessGeneration? CurrentApprovedGeneration,
    OutboundReadinessPolicyEvidence? Policy,
    OutboundReadinessIdentityEvidence? Identity,
    IReadOnlyList<OutboundReadinessPresenceEvidence> Presence,
    IReadOnlyList<OutboundReadinessReadbackEvidence> Readbacks,
    DateTimeOffset NowUtc,
    bool LocalPreferenceEnabled = false);

// LocalPreferenceEnabled is an independent display preference. KnownVerified
// is configuration evidence for the supplied generation, never a delivery result.
public sealed record OutboundReadinessResult(
    OutboundReadinessState State,
    OutboundReadinessFailureCode FailureCode,
    bool LocalPreferenceEnabled);

public static class OutboundReadinessMapper
{
    public static readonly TimeSpan MaximumEvidenceAge = TimeSpan.FromMinutes(5);

    public static OutboundReadinessResult Evaluate(OutboundReadinessRequest? request)
    {
        OutboundReadinessResult Result(OutboundReadinessState state, OutboundReadinessFailureCode reason) =>
            new(state, reason, request?.LocalPreferenceEnabled == true);
        OutboundReadinessResult Unknown(OutboundReadinessFailureCode reason) =>
            Result(OutboundReadinessState.Unknown, reason);
        OutboundReadinessResult Stale(OutboundReadinessFailureCode reason) =>
            Result(OutboundReadinessState.StaleGeneration, reason);
        OutboundReadinessResult Unverified(OutboundReadinessFailureCode reason) =>
            Result(OutboundReadinessState.PresentUnverified, reason);

        if (request is null || !Enum.IsDefined(request.Channel) || !IsUtc(request.NowUtc) ||
            request.CurrentApprovedGeneration is { IsValid: false } ||
            request.Presence is null || request.Readbacks is null)
            return Unknown(OutboundReadinessFailureCode.InvalidRequest);

        var channel = request.Channel;
        var required = RequiredSubjects(channel);
        var now = request.NowUtc;
        if (request.Policy is { } policyShape &&
            (policyShape.Channel != channel || !Enum.IsDefined(policyShape.Authorization) ||
             !ValidEvidenceShape(policyShape.Generation, policyShape.ObservedAtUtc)) ||
            request.Identity is { } identityShape &&
            (identityShape.Channel != channel || !Enum.IsDefined(identityShape.Verification) ||
             !ValidEvidenceShape(identityShape.Generation, identityShape.ObservedAtUtc)) ||
            request.Presence.Any(e => e is null || e.Channel != channel || !required.Contains(e.Subject) ||
                !Enum.IsDefined(e.State) || !ValidEvidenceShape(e.Generation, e.ObservedAtUtc)) ||
            request.Readbacks.Any(e => e is null || e.Channel != channel || !required.Contains(e.Subject) ||
                !Enum.IsDefined(e.Verification) || !Enum.IsDefined(e.IdentityMatch) ||
                !ValidEvidenceShape(e.Generation, e.ObservedAtUtc)))
            return Unknown(OutboundReadinessFailureCode.InvalidRequest);

        if (request.Presence.GroupBy(e => e.Subject).Any(g => g.Count() != 1) ||
            request.Readbacks.GroupBy(e => e.Subject).Any(g => g.Count() != 1))
            return Unknown(OutboundReadinessFailureCode.DuplicateEvidence);

        // Default off, even if a local preference says otherwise.
        if (request.Policy is not { } policy)
            return Result(OutboundReadinessState.Disabled, OutboundReadinessFailureCode.PolicyMissing);
        if (policy.ObservedAtUtc > now)
            return Unknown(OutboundReadinessFailureCode.PolicyFuture);
        if (Expired(policy.ObservedAtUtc, now))
            return Unknown(OutboundReadinessFailureCode.PolicyExpired);
        if (policy.Authorization == OutboundReadinessAuthorization.Unknown)
            return Unknown(OutboundReadinessFailureCode.PolicyUnknown);
        if (policy.Authorization == OutboundReadinessAuthorization.Denied)
            return Unknown(OutboundReadinessFailureCode.PolicyDenied);
        if (request.CurrentApprovedGeneration is not { } current || policy.Generation is null)
            return Stale(OutboundReadinessFailureCode.PolicyGenerationMissing);
        if (policy.Generation != current)
            return Stale(OutboundReadinessFailureCode.PolicyGenerationMismatch);
        if (!policy.ChannelEnabled)
            return Result(OutboundReadinessState.Disabled, OutboundReadinessFailureCode.Disabled);

        // Reject bad evidence before considering missing rows. Absence of a row
        // is not evidence that the underlying credential is known to be absent.
        if (request.Presence.Any(e => e.Generation is null))
            return Stale(OutboundReadinessFailureCode.RequirementsGenerationMissing);
        if (request.Presence.Any(e => e.Generation != current))
            return Stale(OutboundReadinessFailureCode.RequirementsGenerationMismatch);
        if (request.Presence.Any(e => e.State == OutboundReadinessPresenceState.Denied))
            return Unknown(OutboundReadinessFailureCode.RequirementsDenied);
        if (request.Presence.Any(e => e.ObservedAtUtc > now))
            return Unknown(OutboundReadinessFailureCode.RequirementsFuture);
        if (request.Presence.Any(e => Expired(e.ObservedAtUtc, now)))
            return Unknown(OutboundReadinessFailureCode.RequirementsExpired);
        if (request.Presence.Any(e => e.State == OutboundReadinessPresenceState.Unknown))
            return Unknown(OutboundReadinessFailureCode.RequirementsUnknown);
        if (request.Presence.Count != required.Length)
            return Unknown(request.Presence.Count == 0 ? OutboundReadinessFailureCode.RequirementsEvidenceMissing :
                OutboundReadinessFailureCode.RequirementsEvidencePartial);
        if (request.Presence.Any(e => e.State == OutboundReadinessPresenceState.Missing))
            return Result(OutboundReadinessState.KnownMissing,
                request.Presence.All(e => e.State == OutboundReadinessPresenceState.Missing)
                    ? OutboundReadinessFailureCode.RequirementsMissing : OutboundReadinessFailureCode.RequirementsPartial);

        if (request.Identity is not { } identity)
            return Unverified(OutboundReadinessFailureCode.IdentityMissing);
        if (identity.Generation is null)
            return Stale(OutboundReadinessFailureCode.IdentityGenerationMissing);
        if (identity.Generation != current)
            return Stale(OutboundReadinessFailureCode.IdentityGenerationMismatch);
        if (identity.ObservedAtUtc > now)
            return Unknown(OutboundReadinessFailureCode.IdentityFuture);
        if (Expired(identity.ObservedAtUtc, now))
            return Unknown(OutboundReadinessFailureCode.IdentityExpired);
        if (identity.Verification == OutboundReadinessVerification.Denied)
            return Unknown(OutboundReadinessFailureCode.IdentityDenied);
        if (identity.Verification == OutboundReadinessVerification.Unknown)
            return Unverified(OutboundReadinessFailureCode.IdentityUnknown);
        if (identity.Verification == OutboundReadinessVerification.Mismatch)
            return Result(OutboundReadinessState.IdentityMismatch, OutboundReadinessFailureCode.IdentityMismatch);
        if (!identity.IndependentlyVerified)
            return Unverified(OutboundReadinessFailureCode.IdentityNotIndependent);

        if (request.Readbacks.Any(e => e.Generation is null))
            return Stale(OutboundReadinessFailureCode.ReadbackGenerationMissing);
        if (request.Readbacks.Any(e => e.Generation != current))
            return Stale(OutboundReadinessFailureCode.ReadbackGenerationMismatch);
        if (request.Readbacks.Any(e => e.ObservedAtUtc > now))
            return Unknown(OutboundReadinessFailureCode.ReadbackFuture);
        if (request.Readbacks.Any(e => Expired(e.ObservedAtUtc, now)))
            return Unknown(OutboundReadinessFailureCode.ReadbackExpired);
        if (request.Readbacks.Any(e => e.Verification == OutboundReadinessVerification.Denied ||
                                      e.IdentityMatch == OutboundReadinessVerification.Denied))
            return Unknown(OutboundReadinessFailureCode.ReadbackDenied);
        if (request.Readbacks.Any(e => e.IdentityMatch == OutboundReadinessVerification.Mismatch))
            return Result(OutboundReadinessState.IdentityMismatch, OutboundReadinessFailureCode.ReadbackIdentityMismatch);
        if (request.Readbacks.Any(e => e.Verification == OutboundReadinessVerification.Mismatch))
            return Unverified(OutboundReadinessFailureCode.ReadbackMismatch);
        if (request.Readbacks.Any(e => e.Verification == OutboundReadinessVerification.Unknown ||
                                      e.IdentityMatch == OutboundReadinessVerification.Unknown))
            return Unverified(OutboundReadinessFailureCode.ReadbackUnknown);
        if (request.Readbacks.Any(e => !e.IndependentlyVerified))
            return Unverified(OutboundReadinessFailureCode.ReadbackNotIndependent);
        if (request.Readbacks.Count != required.Length)
            return Unverified(request.Readbacks.Count == 0 ? OutboundReadinessFailureCode.ReadbackMissing :
                OutboundReadinessFailureCode.ReadbackPartial);

        // All required subjects have current presence and independent readback,
        // both channel- and generation-bound, with a matching identity.
        return Result(OutboundReadinessState.KnownVerified, OutboundReadinessFailureCode.None);
    }

    private static SecretName[] RequiredSubjects(OutboundReadinessChannel channel) =>
        channel == OutboundReadinessChannel.Pushover
            ? [SecretName.PushoverToken, SecretName.PushoverUser]
            : [SecretName.HeartbeatUrl];

    private static bool ValidEvidenceShape(OutboundReadinessGeneration? generation, DateTimeOffset observed) =>
        generation is not { IsValid: false } && IsUtc(observed);

    private static bool IsUtc(DateTimeOffset value) => value != default && value.Offset == TimeSpan.Zero;
    private static bool Expired(DateTimeOffset observed, DateTimeOffset now) =>
        now - observed > MaximumEvidenceAge;
}