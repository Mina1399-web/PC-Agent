using HostAgent.Core.Contracts;
using Xunit;

namespace HostAgent.Core.Tests;

public sealed class OutboundReadinessTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly OutboundReadinessGeneration Generation = new(42);
    private static readonly OutboundReadinessGeneration Previous = new(41);
    private static readonly DateTimeOffset Fresh = Now.AddSeconds(-10);
    private static readonly DateTimeOffset Expired = Now.Add(-OutboundReadinessMapper.MaximumEvidenceAge).AddTicks(-1);
    private static readonly DateTimeOffset Future = Now.AddTicks(1);

    [Theory]
    [InlineData(OutboundReadinessChannel.Pushover)]
    [InlineData(OutboundReadinessChannel.Heartbeat)]
    public void Complete_current_generation_and_matching_independent_readbacks_verify_configuration(
        OutboundReadinessChannel channel)
    {
        var request = Valid(channel);
        var result = OutboundReadinessMapper.Evaluate(request);
        Assert.Equal(OutboundReadinessState.KnownVerified, result.State);
        Assert.Equal(OutboundReadinessFailureCode.None, result.FailureCode);
        Assert.False(result.LocalPreferenceEnabled);

        // A display preference does not change configuration readiness.
        Assert.Equal(result with { LocalPreferenceEnabled = true },
            OutboundReadinessMapper.Evaluate(request with { LocalPreferenceEnabled = true }));
    }

    [Fact]
    public void Default_off_and_approved_disabled_policy_are_not_enabled_by_local_preference()
    {
        var request = Valid() with { LocalPreferenceEnabled = true };
        AssertResult(request with { Policy = null }, OutboundReadinessState.Disabled,
            OutboundReadinessFailureCode.PolicyMissing);
        AssertResult(request with { Policy = request.Policy! with { ChannelEnabled = false } },
            OutboundReadinessState.Disabled, OutboundReadinessFailureCode.Disabled);
        AssertResult(request with { Policy = request.Policy! with { Authorization = OutboundReadinessAuthorization.Denied } },
            OutboundReadinessState.Unknown, OutboundReadinessFailureCode.PolicyDenied);
    }

    [Fact]
    public void Policy_time_authorization_and_generation_failures_are_distinct()
    {
        var request = Valid();
        var policy = request.Policy!;
        AssertResult(request with { Policy = policy with { Authorization = OutboundReadinessAuthorization.Unknown } },
            OutboundReadinessState.Unknown, OutboundReadinessFailureCode.PolicyUnknown);
        AssertResult(request with { Policy = policy with { ObservedAtUtc = Expired } },
            OutboundReadinessState.Unknown, OutboundReadinessFailureCode.PolicyExpired);
        AssertResult(request with { Policy = policy with { ObservedAtUtc = Future } },
            OutboundReadinessState.Unknown, OutboundReadinessFailureCode.PolicyFuture);
        AssertResult(request with { CurrentApprovedGeneration = null },
            OutboundReadinessState.StaleGeneration, OutboundReadinessFailureCode.PolicyGenerationMissing);
        AssertResult(request with { Policy = policy with { Generation = null } },
            OutboundReadinessState.StaleGeneration, OutboundReadinessFailureCode.PolicyGenerationMissing);
        AssertResult(request with { Policy = policy with { Generation = Previous } },
            OutboundReadinessState.StaleGeneration, OutboundReadinessFailureCode.PolicyGenerationMismatch);
    }

    [Fact]
    public void Missing_presence_evidence_does_not_assert_missing_credentials()
    {
        var request = Valid();
        AssertResult(request with { Presence = [] }, OutboundReadinessState.Unknown,
            OutboundReadinessFailureCode.RequirementsEvidenceMissing);
        AssertResult(request with { Presence = [request.Presence[0]] }, OutboundReadinessState.Unknown,
            OutboundReadinessFailureCode.RequirementsEvidencePartial);
        AssertResult(request with { Presence = request.Presence.Select(e => e with
            { State = OutboundReadinessPresenceState.Missing }).ToArray() },
            OutboundReadinessState.KnownMissing, OutboundReadinessFailureCode.RequirementsMissing);
        AssertResult(ChangePresence(request, e => e with { State = OutboundReadinessPresenceState.Missing }),
            OutboundReadinessState.KnownMissing, OutboundReadinessFailureCode.RequirementsPartial);
    }

    [Fact]
    public void Presence_bad_or_stale_evidence_prevents_verified_readiness()
    {
        var request = Valid();
        AssertResult(ChangePresence(request, e => e with { State = OutboundReadinessPresenceState.Unknown }),
            OutboundReadinessState.Unknown, OutboundReadinessFailureCode.RequirementsUnknown);
        AssertResult(ChangePresence(request, e => e with { State = OutboundReadinessPresenceState.Denied }),
            OutboundReadinessState.Unknown, OutboundReadinessFailureCode.RequirementsDenied);
        AssertResult(ChangePresence(request, e => e with { ObservedAtUtc = Expired }),
            OutboundReadinessState.Unknown, OutboundReadinessFailureCode.RequirementsExpired);
        AssertResult(ChangePresence(request, e => e with { ObservedAtUtc = Future }),
            OutboundReadinessState.Unknown, OutboundReadinessFailureCode.RequirementsFuture);
        AssertResult(ChangePresence(request, e => e with { Generation = null }),
            OutboundReadinessState.StaleGeneration, OutboundReadinessFailureCode.RequirementsGenerationMissing);
        AssertResult(ChangePresence(request, e => e with { Generation = Previous }),
            OutboundReadinessState.StaleGeneration, OutboundReadinessFailureCode.RequirementsGenerationMismatch);
    }

    [Fact]
    public void Identity_must_be_current_independent_and_matching()
    {
        var request = Valid();
        var identity = request.Identity!;
        AssertResult(request with { Identity = null }, OutboundReadinessState.PresentUnverified,
            OutboundReadinessFailureCode.IdentityMissing);
        AssertResult(request with { Identity = identity with { Verification = OutboundReadinessVerification.Unknown } },
            OutboundReadinessState.PresentUnverified, OutboundReadinessFailureCode.IdentityUnknown);
        AssertResult(request with { Identity = identity with { Verification = OutboundReadinessVerification.Denied } },
            OutboundReadinessState.Unknown, OutboundReadinessFailureCode.IdentityDenied);
        AssertResult(request with { Identity = identity with { Verification = OutboundReadinessVerification.Mismatch } },
            OutboundReadinessState.IdentityMismatch, OutboundReadinessFailureCode.IdentityMismatch);
        AssertResult(request with { Identity = identity with { IndependentlyVerified = false } },
            OutboundReadinessState.PresentUnverified, OutboundReadinessFailureCode.IdentityNotIndependent);
        AssertResult(request with { Identity = identity with { ObservedAtUtc = Expired } },
            OutboundReadinessState.Unknown, OutboundReadinessFailureCode.IdentityExpired);
        AssertResult(request with { Identity = identity with { ObservedAtUtc = Future } },
            OutboundReadinessState.Unknown, OutboundReadinessFailureCode.IdentityFuture);
        AssertResult(request with { Identity = identity with { Generation = null } },
            OutboundReadinessState.StaleGeneration, OutboundReadinessFailureCode.IdentityGenerationMissing);
        AssertResult(request with { Identity = identity with { Generation = Previous } },
            OutboundReadinessState.StaleGeneration, OutboundReadinessFailureCode.IdentityGenerationMismatch);
    }

    [Fact]
    public void Readbacks_must_cover_all_subjects_and_bind_to_current_generation_and_matching_identity()
    {
        var request = Valid();
        AssertResult(request with { Readbacks = [] }, OutboundReadinessState.PresentUnverified,
            OutboundReadinessFailureCode.ReadbackMissing);
        AssertResult(request with { Readbacks = [request.Readbacks[0]] }, OutboundReadinessState.PresentUnverified,
            OutboundReadinessFailureCode.ReadbackPartial);
        AssertResult(ChangeReadback(request, e => e with { Generation = null }),
            OutboundReadinessState.StaleGeneration, OutboundReadinessFailureCode.ReadbackGenerationMissing);
        AssertResult(ChangeReadback(request, e => e with { Generation = Previous }),
            OutboundReadinessState.StaleGeneration, OutboundReadinessFailureCode.ReadbackGenerationMismatch);
        AssertResult(ChangeReadback(request, e => e with { ObservedAtUtc = Expired }),
            OutboundReadinessState.Unknown, OutboundReadinessFailureCode.ReadbackExpired);
        AssertResult(ChangeReadback(request, e => e with { ObservedAtUtc = Future }),
            OutboundReadinessState.Unknown, OutboundReadinessFailureCode.ReadbackFuture);
        AssertResult(ChangeReadback(request, e => e with { Verification = OutboundReadinessVerification.Unknown }),
            OutboundReadinessState.PresentUnverified, OutboundReadinessFailureCode.ReadbackUnknown);
        AssertResult(ChangeReadback(request, e => e with { IdentityMatch = OutboundReadinessVerification.Unknown }),
            OutboundReadinessState.PresentUnverified, OutboundReadinessFailureCode.ReadbackUnknown);
        AssertResult(ChangeReadback(request, e => e with { Verification = OutboundReadinessVerification.Denied }),
            OutboundReadinessState.Unknown, OutboundReadinessFailureCode.ReadbackDenied);
        AssertResult(ChangeReadback(request, e => e with { IdentityMatch = OutboundReadinessVerification.Denied }),
            OutboundReadinessState.Unknown, OutboundReadinessFailureCode.ReadbackDenied);
        AssertResult(ChangeReadback(request, e => e with { Verification = OutboundReadinessVerification.Mismatch }),
            OutboundReadinessState.PresentUnverified, OutboundReadinessFailureCode.ReadbackMismatch);
        AssertResult(ChangeReadback(request, e => e with { IdentityMatch = OutboundReadinessVerification.Mismatch }),
            OutboundReadinessState.IdentityMismatch, OutboundReadinessFailureCode.ReadbackIdentityMismatch);
        AssertResult(ChangeReadback(request, e => e with { IndependentlyVerified = false }),
            OutboundReadinessState.PresentUnverified, OutboundReadinessFailureCode.ReadbackNotIndependent);
    }

    [Fact]
    public void Duplicate_subject_rows_are_not_treated_as_complete()
    {
        var request = Valid();
        AssertResult(request with { Presence = [.. request.Presence, request.Presence[0]] },
            OutboundReadinessState.Unknown, OutboundReadinessFailureCode.DuplicateEvidence);
        AssertResult(request with { Readbacks = [.. request.Readbacks, request.Readbacks[0]] },
            OutboundReadinessState.Unknown, OutboundReadinessFailureCode.DuplicateEvidence);
    }

    [Fact]
    public void Wrong_channel_or_subject_cannot_supply_required_evidence()
    {
        var request = Valid();
        AssertInvalid(request with { Policy = request.Policy! with { Channel = OutboundReadinessChannel.Heartbeat } });
        AssertInvalid(request with { Identity = request.Identity! with { Channel = OutboundReadinessChannel.Heartbeat } });
        AssertInvalid(ChangePresence(request, e => e with { Channel = OutboundReadinessChannel.Heartbeat }));
        AssertInvalid(ChangeReadback(request, e => e with { Channel = OutboundReadinessChannel.Heartbeat }));
        AssertInvalid(ChangePresence(request, e => e with { Subject = SecretName.HeartbeatUrl }));
        AssertInvalid(ChangeReadback(request, e => e with { Subject = SecretName.HeartbeatUrl }));
        AssertInvalid(ChangePresence(Valid(OutboundReadinessChannel.Heartbeat), e => e with { Subject = SecretName.PushoverToken }));
    }

    [Fact]
    public void Invalid_enums_shapes_and_timestamps_fail_closed()
    {
        var request = Valid();
        AssertInvalid(null);
        AssertInvalid(request with { Channel = (OutboundReadinessChannel)999 });
        AssertInvalid(request with { CurrentApprovedGeneration = new OutboundReadinessGeneration(0) });
        AssertInvalid(request with { Policy = request.Policy! with { Authorization = (OutboundReadinessAuthorization)999 } });
        AssertInvalid(request with { Policy = request.Policy! with { Generation = new OutboundReadinessGeneration(0) } });
        AssertInvalid(request with { Identity = request.Identity! with { Verification = (OutboundReadinessVerification)999 } });
        AssertInvalid(ChangePresence(request, e => e with { State = (OutboundReadinessPresenceState)99 }));
        AssertInvalid(ChangePresence(request, e => e with { Subject = (SecretName)99 }));
        AssertInvalid(ChangeReadback(request, e => e with { Verification = (OutboundReadinessVerification)99 }));
        AssertInvalid(ChangeReadback(request, e => e with { IdentityMatch = (OutboundReadinessVerification)99 }));
        AssertInvalid(request with { Presence = null! });
        AssertInvalid(request with { Readbacks = null! });
        AssertInvalid(request with { Presence = [null!] });
        AssertInvalid(request with { Readbacks = [null!] });
        AssertInvalid(request with { NowUtc = default });
        AssertInvalid(ChangePresence(request, e => e with { ObservedAtUtc = default }));
        AssertInvalid(ChangeReadback(request, e => e with { ObservedAtUtc = Fresh.ToOffset(TimeSpan.FromHours(1)) }));
    }

    [Fact]
    public void Exact_age_boundary_is_current_but_older_evidence_expires()
    {
        var request = Valid();
        var boundary = Now.Add(-OutboundReadinessMapper.MaximumEvidenceAge);
        request = request with
        {
            Policy = request.Policy! with { ObservedAtUtc = boundary },
            Identity = request.Identity! with { ObservedAtUtc = boundary },
            Presence = request.Presence.Select(e => e with { ObservedAtUtc = boundary }).ToArray(),
            Readbacks = request.Readbacks.Select(e => e with { ObservedAtUtc = boundary }).ToArray()
        };
        AssertResult(request, OutboundReadinessState.KnownVerified, OutboundReadinessFailureCode.None);
        AssertResult(request with { NowUtc = Now.AddTicks(1) },
            OutboundReadinessState.Unknown, OutboundReadinessFailureCode.PolicyExpired);
    }

    [Fact]
    public void Public_evidence_and_result_have_no_free_form_string_fields()
    {
        foreach (var type in new[] { typeof(OutboundReadinessRequest), typeof(OutboundReadinessResult),
                     typeof(OutboundReadinessGeneration), typeof(OutboundReadinessPolicyEvidence),
                     typeof(OutboundReadinessIdentityEvidence), typeof(OutboundReadinessPresenceEvidence),
                     typeof(OutboundReadinessReadbackEvidence) })
        {
            Assert.DoesNotContain(type.GetProperties(), property => property.PropertyType == typeof(string));
        }
    }

    private static OutboundReadinessRequest Valid(OutboundReadinessChannel channel = OutboundReadinessChannel.Pushover)
    {
        SecretName[] subjects = channel == OutboundReadinessChannel.Pushover
            ? [SecretName.PushoverToken, SecretName.PushoverUser] : [SecretName.HeartbeatUrl];
        return new(channel, Generation,
            new(channel, Generation, OutboundReadinessAuthorization.Approved, true, Fresh),
            new(channel, Generation, OutboundReadinessVerification.Verified, true, Fresh),
            subjects.Select(subject => new OutboundReadinessPresenceEvidence(
                channel, Generation, subject, OutboundReadinessPresenceState.Present, Fresh)).ToArray(),
            subjects.Select(subject => new OutboundReadinessReadbackEvidence(
                channel, Generation, subject, OutboundReadinessVerification.Verified,
                OutboundReadinessVerification.Verified, true, Fresh)).ToArray(), Now);
    }

    private static OutboundReadinessRequest ChangePresence(OutboundReadinessRequest request,
        Func<OutboundReadinessPresenceEvidence, OutboundReadinessPresenceEvidence> change) =>
        request with { Presence = request.Presence.Select((e, i) => i == 0 ? change(e) : e).ToArray() };
    private static OutboundReadinessRequest ChangeReadback(OutboundReadinessRequest request,
        Func<OutboundReadinessReadbackEvidence, OutboundReadinessReadbackEvidence> change) =>
        request with { Readbacks = request.Readbacks.Select((e, i) => i == 0 ? change(e) : e).ToArray() };

    private static void AssertInvalid(OutboundReadinessRequest? request) =>
        AssertResult(request, OutboundReadinessState.Unknown, OutboundReadinessFailureCode.InvalidRequest);

    private static void AssertResult(OutboundReadinessRequest? request,
        OutboundReadinessState state, OutboundReadinessFailureCode failure) =>
        Assert.Equal(new OutboundReadinessResult(state, failure, request?.LocalPreferenceEnabled == true),
            OutboundReadinessMapper.Evaluate(request));
}