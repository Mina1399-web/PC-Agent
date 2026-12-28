using System.Collections.Immutable;
using HostAgent.IncidentReportCenter;
using Xunit;

namespace HostAgent.IncidentReportCenter.Tests;

public sealed class IncidentExportConsentCoordinatorTests
{
    [Fact]
    public void Confirm_requires_explicit_consent_and_approves_exact_preparation()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var coordinator = new IncidentExportConsentCoordinator(clock.Read);
        var preparation = coordinator.Prepare(
            IncidentExportTestData.CreateSource(), ReportLanguage.English, IncidentExportTestData.DestinationA);

        var withoutConsent = coordinator.Confirm(preparation, null, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportConfirmationStatus.Denied, withoutConsent.Status);
        Assert.Equal(IncidentExportDenialReason.ConsentRequired, withoutConsent.DenialReason);
        Assert.Null(withoutConsent.Payload);

        var consent = coordinator.GrantConsent(preparation, IncidentExportTestData.DestinationA);
        var approved = coordinator.Confirm(preparation, consent, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportConfirmationStatus.Approved, approved.Status);
        Assert.Equal(IncidentExportDenialReason.None, approved.DenialReason);
        var payload = Assert.IsType<IncidentExportApprovedPayload>(approved.Payload);
        Assert.Equal(preparation.PreparationId, payload.PreparationId);
        Assert.Equal(preparation.PayloadSha256, payload.PayloadSha256);
        Assert.Equal(preparation.ExpiresAtUtc, payload.ExpiresAtUtc);
        Assert.Equal(IncidentExportTestData.Now, payload.ApprovedAtUtc);
    }

    [Fact]
    public void Confirm_rejects_changed_destination_and_consumes_the_grant()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var coordinator = new IncidentExportConsentCoordinator(clock.Read);
        var preparation = coordinator.Prepare(
            IncidentExportTestData.CreateSource(), ReportLanguage.English, IncidentExportTestData.DestinationA);
        var consent = coordinator.GrantConsent(preparation, IncidentExportTestData.DestinationA);

        var changed = coordinator.Confirm(preparation, consent, IncidentExportTestData.DestinationB);
        Assert.Equal(IncidentExportConfirmationStatus.Denied, changed.Status);
        Assert.Equal(IncidentExportDenialReason.DestinationMismatch, changed.DenialReason);

        var retry = coordinator.Confirm(preparation, consent, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportConfirmationStatus.Denied, retry.Status);
        Assert.Equal(IncidentExportDenialReason.ConsentMismatch, retry.DenialReason);
    }

    [Fact]
    public void Confirm_rejects_replaced_preparation_and_changed_digest()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var coordinator = new IncidentExportConsentCoordinator(clock.Read);
        var first = coordinator.Prepare(
            IncidentExportTestData.CreateSource(), ReportLanguage.English, IncidentExportTestData.DestinationA);
        var firstConsent = coordinator.GrantConsent(first, IncidentExportTestData.DestinationA);
        var changedSource = IncidentExportTestData.CreateSource() with
        {
            Evidence =
            [
                IncidentExportTestData.CreateEvidence(
                    EvidenceKind.DiskFreeSpace, EvidenceCoverage.Partial,
                    IncidentExportTestData.Now.AddMinutes(-3), 4)
            ]
        };
        var second = coordinator.Prepare(changedSource, ReportLanguage.English, IncidentExportTestData.DestinationA);
        Assert.NotEqual(first.PayloadSha256, second.PayloadSha256);

        var oldConfirmation = coordinator.Confirm(first, firstConsent, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportConfirmationStatus.Denied, oldConfirmation.Status);
        Assert.Equal(IncidentExportDenialReason.ReplacedPreparation, oldConfirmation.DenialReason);

        var oldGrantOnNew = coordinator.Confirm(second, firstConsent, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportConfirmationStatus.Denied, oldGrantOnNew.Status);
        Assert.Equal(IncidentExportDenialReason.ConsentMismatch, oldGrantOnNew.DenialReason);
    }

    [Fact]
    public void Cancel_and_expiry_invalidate_confirmation()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var coordinator = new IncidentExportConsentCoordinator(clock.Read);
        var preparation = coordinator.Prepare(
            IncidentExportTestData.CreateSource(), ReportLanguage.English, IncidentExportTestData.DestinationA,
            TimeSpan.FromMinutes(1));
        var consent = coordinator.GrantConsent(preparation, IncidentExportTestData.DestinationA);

        Assert.True(coordinator.CancelPending());
        Assert.False(coordinator.CancelPending());
        var cancelled = coordinator.Confirm(preparation, consent, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportConfirmationStatus.NotReady, cancelled.Status);
        Assert.Equal(IncidentExportDenialReason.NoPendingPreparation, cancelled.DenialReason);

        var expiredPrep = coordinator.Prepare(
            IncidentExportTestData.CreateSource(), ReportLanguage.English, IncidentExportTestData.DestinationA,
            TimeSpan.FromMinutes(1));
        var expiredConsent = coordinator.GrantConsent(expiredPrep, IncidentExportTestData.DestinationA);
        clock.UtcNow = IncidentExportTestData.Now.AddMinutes(1);
        var expired = coordinator.Confirm(expiredPrep, expiredConsent, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportConfirmationStatus.Denied, expired.Status);
        Assert.Equal(IncidentExportDenialReason.PreparationExpired, expired.DenialReason);
    }

    [Fact]
    public void Foreign_preparation_and_consent_are_rejected()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var first = new IncidentExportConsentCoordinator(clock.Read);
        var second = new IncidentExportConsentCoordinator(clock.Read);
        var preparationA = first.Prepare(
            IncidentExportTestData.CreateSource(), ReportLanguage.English, IncidentExportTestData.DestinationA);
        var consentA = first.GrantConsent(preparationA, IncidentExportTestData.DestinationA);
        var preparationB = second.Prepare(
            IncidentExportTestData.CreateSource(), ReportLanguage.English, IncidentExportTestData.DestinationA);

        var foreignPreparation = second.Confirm(preparationA, consentA, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportConfirmationStatus.Denied, foreignPreparation.Status);
        Assert.Equal(IncidentExportDenialReason.ForeignPreparation, foreignPreparation.DenialReason);

        var foreignConsent = second.Confirm(preparationB, consentA, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportConfirmationStatus.Denied, foreignConsent.Status);
        Assert.Equal(IncidentExportDenialReason.ForeignConsent, foreignConsent.DenialReason);
    }

    [Fact]
    public void Approved_consent_cannot_be_replayed()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var coordinator = new IncidentExportConsentCoordinator(clock.Read);
        var preparation = coordinator.Prepare(
            IncidentExportTestData.CreateSource(), ReportLanguage.English, IncidentExportTestData.DestinationA);
        var consent = coordinator.GrantConsent(preparation, IncidentExportTestData.DestinationA);

        var first = coordinator.Confirm(preparation, consent, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportConfirmationStatus.Approved, first.Status);
        var replay = coordinator.Confirm(preparation, consent, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportConfirmationStatus.NotReady, replay.Status);
        Assert.Equal(IncidentExportDenialReason.NoPendingPreparation, replay.DenialReason);
        Assert.Null(replay.Payload);
    }

    [Fact]
    public void Malformed_input_is_denied_and_failed_prepare_clears_stale_state()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var coordinator = new IncidentExportConsentCoordinator(clock.Read);

        var malformed = coordinator.Confirm(null, null, null);
        Assert.Equal(IncidentExportConfirmationStatus.Denied, malformed.Status);
        Assert.Equal(IncidentExportDenialReason.MalformedRequest, malformed.DenialReason);

        var preparation = coordinator.Prepare(
            IncidentExportTestData.CreateSource(), ReportLanguage.English, IncidentExportTestData.DestinationA);
        var consent = coordinator.GrantConsent(preparation, IncidentExportTestData.DestinationA);
        Assert.Throws<ArgumentOutOfRangeException>(() => coordinator.Prepare(
            IncidentExportTestData.CreateSource(), ReportLanguage.English,
            IncidentExportTestData.DestinationA, TimeSpan.Zero));
        var stale = coordinator.Confirm(preparation, consent, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportConfirmationStatus.NotReady, stale.Status);
        Assert.Equal(IncidentExportDenialReason.NoPendingPreparation, stale.DenialReason);
    }

    [Fact]
    public void Prepare_rejects_invalid_bounds_destination_and_missing_evidence()
    {
        var coordinator = new IncidentExportConsentCoordinator(() => IncidentExportTestData.Now);
        Assert.Throws<ArgumentException>(() => IncidentExportDestinationIdentity.FromOpaqueToken(string.Empty));
        Assert.Throws<ArgumentException>(() => IncidentExportDestinationIdentity.FromOpaqueToken(
            new string('x', IncidentExportConsentCoordinator.MaxDestinationIdentityLength + 1)));
        Assert.Throws<ArgumentException>(() => IncidentExportDestinationIdentity.FromOpaqueToken("bad\nname"));
        Assert.Throws<ArgumentOutOfRangeException>(() => coordinator.Prepare(
            IncidentExportTestData.CreateSource(), ReportLanguage.English,
            IncidentExportTestData.DestinationA, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => coordinator.Prepare(
            IncidentExportTestData.CreateSource(), ReportLanguage.English,
            IncidentExportTestData.DestinationA,
            IncidentExportConsentCoordinator.MaximumPendingLifetime + TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentException>(() => coordinator.Prepare(
            IncidentExportTestData.CreateSource() with { Evidence = null! },
            ReportLanguage.English, IncidentExportTestData.DestinationA));
    }

    [Fact]
    public void Concurrent_confirmation_allows_exactly_one_approval()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var coordinator = new IncidentExportConsentCoordinator(clock.Read);
        var preparation = coordinator.Prepare(
            IncidentExportTestData.CreateSource(), ReportLanguage.English, IncidentExportTestData.DestinationA);
        var consent = coordinator.GrantConsent(preparation, IncidentExportTestData.DestinationA);
        var results = new System.Collections.Concurrent.ConcurrentBag<IncidentExportConfirmationResult>();
        Parallel.For(0, 32, _ => results.Add(
            coordinator.Confirm(preparation, consent, IncidentExportTestData.DestinationA)));

        Assert.Single(results, result => result.Status == IncidentExportConfirmationStatus.Approved);
        Assert.All(results.Where(result => result.Status != IncidentExportConfirmationStatus.Approved),
            result => Assert.Equal(IncidentExportConfirmationStatus.NotReady, result.Status));
    }

    [Fact]
    public void Tampered_preparation_digest_is_rejected()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var coordinator = new IncidentExportConsentCoordinator(clock.Read);
        var preparation = coordinator.Prepare(
            IncidentExportTestData.CreateSource(), ReportLanguage.English, IncidentExportTestData.DestinationA);
        var consent = coordinator.GrantConsent(preparation, IncidentExportTestData.DestinationA);
        var changedDigest = preparation.PayloadDigest.ToBuilder();
        changedDigest[0] ^= 0xFF;
        var tampered = new IncidentExportPreparation(
            preparation.CoordinatorId,
            preparation.PreparationId,
            changedDigest.ToImmutable(),
            preparation.DestinationDigest,
            preparation.Display,
            preparation.PreparedAtUtc,
            preparation.ExpiresAtUtc);

        var result = coordinator.Confirm(tampered, consent, IncidentExportTestData.DestinationA);

        Assert.Equal(IncidentExportConfirmationStatus.Denied, result.Status);
        Assert.Equal(IncidentExportDenialReason.PayloadDigestMismatch, result.DenialReason);
        Assert.Null(result.Payload);
    }

    [Fact]
    public void Forged_consent_nonce_is_rejected_and_consumed()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var coordinator = new IncidentExportConsentCoordinator(clock.Read);
        var preparation = coordinator.Prepare(
            IncidentExportTestData.CreateSource(), ReportLanguage.English, IncidentExportTestData.DestinationA);
        var forged = new IncidentExportConsentGrant(
            preparation.CoordinatorId,
            preparation.PreparationId,
            preparation.PayloadDigest,
            preparation.DestinationDigest,
            ImmutableArray.Create<byte>(0x01),
            IncidentExportTestData.Now,
            preparation.ExpiresAtUtc);

        var result = coordinator.Confirm(preparation, forged, IncidentExportTestData.DestinationA);

        Assert.Equal(IncidentExportConfirmationStatus.Denied, result.Status);
        Assert.Equal(IncidentExportDenialReason.ConsentMismatch, result.DenialReason);
        Assert.Null(result.Payload);
    }
    [Fact]
    public void Clock_rollback_invalidates_consent()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var coordinator = new IncidentExportConsentCoordinator(clock.Read);
        var prep = coordinator.Prepare(IncidentExportTestData.CreateSource(), ReportLanguage.English, IncidentExportTestData.DestinationA);
        clock.UtcNow = IncidentExportTestData.Now.AddSeconds(5);
        var grant = coordinator.GrantConsent(prep, IncidentExportTestData.DestinationA);
        clock.UtcNow = IncidentExportTestData.Now.AddSeconds(3);
        var result = coordinator.Confirm(prep, grant, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportConfirmationStatus.Denied, result.Status);
        Assert.Null(result.Payload);
        Assert.Equal(IncidentExportConfirmationStatus.Denied, coordinator.Confirm(prep, grant, IncidentExportTestData.DestinationA).Status);
    }

    [Fact]
    public void Destination_token_rejects_invalid_unicode()
    {
        Assert.ThrowsAny<ArgumentException>(() => IncidentExportDestinationIdentity.FromOpaqueToken("\uD800"));
    }

    [Fact]
    public void Cloned_preparation_does_not_authorize_even_with_correct_digest()
    {
        var coordinator = new IncidentExportConsentCoordinator(() => IncidentExportTestData.Now);
        var prep = coordinator.Prepare(IncidentExportTestData.CreateSource(), ReportLanguage.English, IncidentExportTestData.DestinationA);
        var grant = coordinator.GrantConsent(prep, IncidentExportTestData.DestinationA);
        var clone = new IncidentExportPreparation(prep.CoordinatorId, prep.PreparationId, prep.PayloadDigest, prep.DestinationDigest, prep.Display, prep.PreparedAtUtc, prep.ExpiresAtUtc);
        Assert.Throws<InvalidOperationException>(() => coordinator.GrantConsent(clone, IncidentExportTestData.DestinationA));
        Assert.Equal(IncidentExportConfirmationStatus.Denied, coordinator.Confirm(clone, grant, IncidentExportTestData.DestinationA).Status);
    }
}
