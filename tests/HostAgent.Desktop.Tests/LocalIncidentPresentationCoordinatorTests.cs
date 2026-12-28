using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HostAgent.Core.Dashboard;
using HostAgent.Desktop;
using HostAgent.NotificationCenter.Models;
using HostAgent.NotificationCenter.Persistence;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class LocalIncidentPresentationCoordinatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly ViewDataState Available = new("collector", Now, "available", null);
    private static readonly string IncidentA = Id(1);
    private static readonly string IncidentB = Id(2);

    [Fact]
    public void Exact_fresh_candidate_is_acknowledged_without_delivery_or_user_seen_claim()
    {
        var clock = new FakeClock(Now);
        var sink = new RecordingSink();
        var coordinator = new LocalIncidentPresentationCoordinator(sink, clock);

        var result = coordinator.Present(
            Snapshot(Incident(IncidentA, Now.AddSeconds(-10))),
            true,
            EnabledPreferences(),
            Now);

        var receipt = Assert.Single(result.Receipts);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Presented, receipt.Status);
        Assert.Equal(IncidentA, receipt.IncidentId);
        Assert.Equal(LocalIncidentPresentationCoordinator.PresentedAcknowledged, receipt.Reason);
        Assert.True(receipt.IsPresentationAcknowledged);
        Assert.False(receipt.UserSeenClaimed);
        Assert.False(receipt.DeliveryClaimed);
        Assert.False(result.IsDeliveryClaim);
        Assert.False(result.IsUserSeenClaim);
        Assert.True(result.CallerRevalidationRequired);
        Assert.Single(sink.Requests);
        Assert.Equal(IncidentA, sink.Requests[0].Candidate.IncidentId);
        Assert.Single(coordinator.SessionReceipts);
        Assert.True(coordinator.SessionReceipts[0].IsPresentationAcknowledged);
    }

    [Fact]
    public void Duplicate_candidate_is_suppressed_without_a_second_sink_call()
    {
        var clock = new FakeClock(Now);
        var sink = new RecordingSink();
        var coordinator = new LocalIncidentPresentationCoordinator(sink, clock);
        var snapshot = Snapshot(Incident(IncidentA, Now.AddSeconds(-10)));

        var first = coordinator.Present(snapshot, true, EnabledPreferences(), Now);
        var second = coordinator.Present(snapshot, true, EnabledPreferences(), Now);

        Assert.Equal(LocalIncidentPresentationReceiptStatus.Presented, Assert.Single(first.Receipts).Status);
        Assert.Single(sink.Requests);
        var suppressed = Assert.Single(second.Receipts);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Suppressed, suppressed.Status);
        Assert.Equal(LocalIncidentPresentationCoordinator.DuplicateCandidate, suppressed.Reason);
        Assert.False(suppressed.IsPresentationAcknowledged);
        Assert.Single(coordinator.SessionReceipts);
    }

    [Fact]
    public void Sink_exception_is_uncertain_and_retry_is_suppressed_without_evicting_claim()
    {
        var clock = new FakeClock(Now);
        var sink = new RecordingSink
        {
            Respond = _ => throw new InvalidOperationException("sink failure")
        };
        var coordinator = new LocalIncidentPresentationCoordinator(sink, clock);
        var snapshot = Snapshot(Incident(IncidentA, Now.AddSeconds(-10)));

        var failed = coordinator.Present(snapshot, true, EnabledPreferences(), Now);
        sink.Respond = request => AckExact(request, Id(990));
        var retry = coordinator.Present(snapshot, true, EnabledPreferences(), Now);

        var failedReceipt = Assert.Single(failed.Receipts);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Uncertain, failedReceipt.Status);
        Assert.Equal(LocalIncidentPresentationCoordinator.SinkException, failedReceipt.Reason);
        Assert.Single(sink.Requests);
        var suppressed = Assert.Single(retry.Receipts);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Suppressed, suppressed.Status);
        Assert.Equal(LocalIncidentPresentationCoordinator.DuplicateCandidate, suppressed.Reason);
        Assert.DoesNotContain(coordinator.SessionReceipts,
            receipt => receipt.Status == LocalIncidentPresentationReceiptStatus.Presented);
    }

    [Fact]
    public void Non_presented_sink_outcomes_are_failed_or_uncertain_but_never_presented()
    {
        foreach (var (outcome, expectedStatus, expectedReason) in new[]
                 {
                     (LocalIncidentPresentationAckOutcome.Rejected,
                         LocalIncidentPresentationReceiptStatus.Failed,
                         LocalIncidentPresentationCoordinator.SinkRejected),
                     (LocalIncidentPresentationAckOutcome.Unavailable,
                         LocalIncidentPresentationReceiptStatus.Uncertain,
                         LocalIncidentPresentationCoordinator.SinkUnavailable),
                     (LocalIncidentPresentationAckOutcome.Conflicted,
                         LocalIncidentPresentationReceiptStatus.Uncertain,
                         LocalIncidentPresentationCoordinator.SinkConflicted)
                 })
        {
            var clock = new FakeClock(Now);
            var sink = new RecordingSink
            {
                Respond = request => new LocalIncidentPresentationAcknowledgement(
                    outcome, request.Candidate, null, request.Sequence)
            };
            var coordinator = new LocalIncidentPresentationCoordinator(sink, clock);

            var result = coordinator.Present(
                Snapshot(Incident(IncidentA, Now.AddSeconds(-10))),
                true,
                EnabledPreferences(),
                Now);

            var receipt = Assert.Single(result.Receipts);
            Assert.Equal(expectedStatus, receipt.Status);
            Assert.Equal(expectedReason, receipt.Reason);
            Assert.False(receipt.IsPresentationAcknowledged);
        }
    }

    [Fact]
    public void Candidate_sequence_or_dedup_mismatch_is_uncertain_and_not_presented()
    {
        var mismatches = new Func<LocalIncidentPresentationRequest, LocalIncidentPresentationAcknowledgement>[]
        {
            request => new(
                LocalIncidentPresentationAckOutcome.Presented,
                request.Candidate with { Code = "service_stopped" },
                Id(991),
                request.Sequence),
            request => new(
                LocalIncidentPresentationAckOutcome.Presented,
                request.Candidate,
                Id(992),
                request.Sequence + 1),
            request => new(
                LocalIncidentPresentationAckOutcome.Presented,
                request.Candidate,
                " ",
                request.Sequence)
        };

        foreach (var respond in mismatches)
        {
            var clock = new FakeClock(Now);
            var sink = new RecordingSink { Respond = respond };
            var coordinator = new LocalIncidentPresentationCoordinator(sink, clock);

            var result = coordinator.Present(
                Snapshot(Incident(IncidentA, Now.AddSeconds(-10))),
                true,
                EnabledPreferences(),
                Now);

            var receipt = Assert.Single(result.Receipts);
            Assert.Equal(LocalIncidentPresentationReceiptStatus.Uncertain, receipt.Status);
            Assert.Equal(LocalIncidentPresentationCoordinator.AckMismatch, receipt.Reason);
            Assert.False(receipt.IsPresentationAcknowledged);
            Assert.Null(receipt.DedupIdentity);
        }
    }

    [Fact]
    public void Reused_dedup_identity_is_uncertain_and_not_presented()
    {
        var clock = new FakeClock(Now);
        var sink = new RecordingSink
        {
            Respond = request => AckExact(request, Id(993))
        };
        var coordinator = new LocalIncidentPresentationCoordinator(sink, clock);

        var first = coordinator.Present(
            Snapshot(Incident(IncidentA, Now.AddSeconds(-10))),
            true,
            EnabledPreferences(),
            Now);
        var second = coordinator.Present(
            Snapshot(Incident(IncidentB, Now.AddSeconds(-9))),
            true,
            EnabledPreferences(),
            Now);

        Assert.Equal(LocalIncidentPresentationReceiptStatus.Presented, Assert.Single(first.Receipts).Status);
        var receipt = Assert.Single(second.Receipts);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Uncertain, receipt.Status);
        Assert.Equal(LocalIncidentPresentationCoordinator.AckIdentityReused, receipt.Reason);
        Assert.False(receipt.IsPresentationAcknowledged);
    }

    [Fact]
    public void Reentrant_sink_invocation_is_rejected_and_outer_presentation_completes()
    {
        var clock = new FakeClock(Now);
        LocalIncidentPresentationCoordinator? coordinator = null;
        LocalIncidentPresentationResult? inner = null;
        var sink = new RecordingSink
        {
            Respond = request =>
            {
                inner = coordinator!.Present(
                    Snapshot(Incident(IncidentA, Now.AddSeconds(-10))),
                    true,
                    EnabledPreferences(),
                    Now);
                return AckExact(request, Id(994));
            }
        };
        coordinator = new LocalIncidentPresentationCoordinator(sink, clock);

        var outer = coordinator.Present(
            Snapshot(Incident(IncidentA, Now.AddSeconds(-10))),
            true,
            EnabledPreferences(),
            Now);

        Assert.NotNull(inner);
        Assert.Contains(LocalIncidentPresentationCoordinator.ReentrantInvocation, inner!.RejectionReasons);
        Assert.Empty(inner.Receipts);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Presented, Assert.Single(outer.Receipts).Status);
        Assert.Single(sink.Requests);
    }

    [Fact]
    public async Task Concurrent_overlap_is_rejected_without_calling_sink()
    {
        var clock = new FakeClock(Now);
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var sink = new RecordingSink
        {
            Respond = request =>
            {
                started.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                return AckExact(request, Id(995));
            }
        };
        var coordinator = new LocalIncidentPresentationCoordinator(sink, clock);
        var snapshot = Snapshot(Incident(IncidentA, Now.AddSeconds(-10)));
        var outerTask = Task.Run(() => coordinator.Present(snapshot, true, EnabledPreferences(), Now));
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));

        LocalIncidentPresentationResult? overlapping;
        try
        {
            overlapping = coordinator.Present(snapshot, true, EnabledPreferences(), Now);
        }
        finally
        {
            release.Set();
        }

        var outer = await outerTask;
        Assert.NotNull(overlapping);
        Assert.Contains(LocalIncidentPresentationCoordinator.OverlapInProgress, overlapping!.RejectionReasons);
        Assert.Empty(overlapping.Receipts);
        Assert.Single(outer.Receipts);
        Assert.Single(sink.Requests);
    }

    [Fact]
    public void Clock_rollback_is_rejected_without_calling_sink()
    {
        var clock = new FakeClock(Now);
        var sink = new RecordingSink();
        var coordinator = new LocalIncidentPresentationCoordinator(sink, clock);
        var snapshot = Snapshot(Incident(IncidentA, Now.AddSeconds(-10)));
        coordinator.Present(snapshot, true, EnabledPreferences(), Now);

        clock.UtcNow = Now.AddSeconds(-1);
        var rollback = coordinator.Present(
            Snapshot(Incident(IncidentB, Now.AddSeconds(-9))),
            true,
            EnabledPreferences(),
            Now);

        Assert.Contains(LocalIncidentPresentationCoordinator.ClockRollback, rollback.RejectionReasons);
        Assert.Empty(rollback.Receipts);
        Assert.Single(sink.Requests);
    }

    [Fact]
    public void Disconnected_kill_switch_and_malformed_inputs_fail_closed()
    {
        var clock = new FakeClock(Now);
        var sink = new RecordingSink();
        var coordinator = new LocalIncidentPresentationCoordinator(sink, clock);
        var snapshot = Snapshot(Incident(IncidentA, Now.AddSeconds(-10)));

        var nullSnapshot = coordinator.Present(null, true, EnabledPreferences(), Now);
        var disconnected = coordinator.Present(snapshot, false, EnabledPreferences(), Now);
        var killed = coordinator.Present(snapshot with { KillSwitch = true }, true, EnabledPreferences(), Now);
        var missingPreferences = coordinator.Present(snapshot, true, null, Now);

        Assert.Contains(LocalIncidentNotificationAdapter.SnapshotMissing, nullSnapshot.RejectionReasons);
        Assert.Contains(LocalIncidentNotificationAdapter.SnapshotDisconnected, disconnected.RejectionReasons);
        Assert.Contains(LocalIncidentNotificationAdapter.KillSwitchActive, killed.RejectionReasons);
        Assert.Contains(LocalIncidentNotificationAdapter.PreferencesMissing, missingPreferences.RejectionReasons);
        Assert.Empty(sink.Requests);
        Assert.Empty(coordinator.SessionReceipts);
    }

    [Fact]
    public void Stale_preferences_and_wrong_target_fail_closed()
    {
        var clock = new FakeClock(Now);
        var sink = new RecordingSink();
        var coordinator = new LocalIncidentPresentationCoordinator(sink, clock);
        var snapshot = Snapshot(Incident(IncidentA, Now.AddSeconds(-10)));

        var stale = coordinator.Present(
            snapshot, true, EnabledPreferences(), Now.AddMinutes(-4));
        var wrongTarget = coordinator.Present(
            snapshot,
            true,
            PreferencesWithTarget("hostagent.desktop/other-user", 1, Enabled()),
            Now);

        Assert.Contains(LocalIncidentNotificationAdapter.PreferenceStale, stale.RejectionReasons);
        Assert.Contains(LocalIncidentNotificationAdapter.PreferencesTargetMismatch, wrongTarget.RejectionReasons);
        Assert.Empty(sink.Requests);
        Assert.Empty(coordinator.SessionReceipts);
    }

    [Fact]
    public void Capacity_is_bounded_and_duplicate_retry_does_not_evict_claim_state()
    {
        var clock = new FakeClock(Now);
        var sink = new RecordingSink();
        var coordinator = new LocalIncidentPresentationCoordinator(sink, clock);

        for (var batch = 0; batch < LocalIncidentPresentationCoordinator.MaximumSessionReceipts / 8; batch++)
        {
            var at = Now.AddSeconds(batch);
            clock.UtcNow = at;
            var incidents = Enumerable.Range(1, 8)
                .Select(offset => Incident(Id(batch * 8 + offset), at.AddSeconds(-1)))
                .ToArray();
            var result = coordinator.Present(SnapshotAt(at, incidents), true, EnabledPreferences(), Now);
            Assert.Equal(8, result.Receipts.Count);
            Assert.All(result.Receipts,
                receipt => Assert.Equal(LocalIncidentPresentationReceiptStatus.Presented, receipt.Status));
        }

        Assert.Equal(LocalIncidentPresentationCoordinator.MaximumSessionReceipts, coordinator.SessionReceipts.Count);
        var overflowAt = Now.AddSeconds(8);
        clock.UtcNow = overflowAt;
        var overflow = coordinator.Present(
            SnapshotAt(overflowAt, Incident(Id(65), overflowAt.AddSeconds(-1))),
            true,
            EnabledPreferences(),
            Now);
        var retry = coordinator.Present(
            SnapshotAt(overflowAt, Incident(Id(1), Now.AddSeconds(-1))),
            true,
            EnabledPreferences(),
            Now);

        var overflowReceipt = Assert.Single(overflow.Receipts);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Suppressed, overflowReceipt.Status);
        Assert.Equal(LocalIncidentPresentationCoordinator.CapacityExhausted, overflowReceipt.Reason);
        Assert.Equal(LocalIncidentPresentationCoordinator.DuplicateCandidate,
            Assert.Single(retry.Receipts).Reason);
        Assert.Equal(LocalIncidentPresentationCoordinator.MaximumSessionReceipts, sink.Requests.Count);
        Assert.Equal(LocalIncidentPresentationCoordinator.MaximumSessionReceipts, coordinator.SessionReceipts.Count);
    }

    [Fact]
    public void Null_acknowledgement_is_uncertain_and_mismatched_rejection_is_not_definitive()
    {
        var clock = new FakeClock(Now);
        var sink = new RecordingSink { Respond = _ => null };
        var coordinator = new LocalIncidentPresentationCoordinator(sink, clock);
        var first = coordinator.Present(Snapshot(Incident(IncidentA, Now.AddSeconds(-10))), true, EnabledPreferences(), Now);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Uncertain, Assert.Single(first.Receipts).Status);
        Assert.Equal(LocalIncidentPresentationCoordinator.SinkException, Assert.Single(first.Receipts).Reason);
        sink.Respond = request => new(LocalIncidentPresentationAckOutcome.Rejected, request.Candidate, null, request.Sequence + 1);
        var second = coordinator.Present(Snapshot(Incident(IncidentB, Now.AddSeconds(-9))), true, EnabledPreferences(), Now);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Uncertain, Assert.Single(second.Receipts).Status);
        Assert.Equal(LocalIncidentPresentationCoordinator.AckMismatch, Assert.Single(second.Receipts).Reason);
        Assert.All(coordinator.SessionReceipts, receipt => Assert.Null(receipt.DedupIdentity));
    }

    [Theory]
    [InlineData("C:\\private\\path\\secret.json")]
    [InlineData("alice@example.invalid")]
    [InlineData("00000000000000000000000000000000")]
    [InlineData("1111111111111111111111111111111A")]
    [InlineData("11111111-1111-1111-1111-111111111111")]
    public void Noncanonical_or_sensitive_ack_identity_never_enters_history(string identity)
    {
        var clock = new FakeClock(Now);
        var sink = new RecordingSink { Respond = request => AckExact(request, identity) };
        var coordinator = new LocalIncidentPresentationCoordinator(sink, clock);
        var result = coordinator.Present(Snapshot(Incident(IncidentA, Now.AddSeconds(-10))), true, EnabledPreferences(), Now);
        var receipt = Assert.Single(result.Receipts);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Uncertain, receipt.Status);
        Assert.Equal(LocalIncidentPresentationCoordinator.AckMismatch, receipt.Reason);
        Assert.Null(receipt.DedupIdentity);
        Assert.Null(Assert.Single(coordinator.SessionReceipts).DedupIdentity);
    }

    [Fact]
    public void Ambiguous_ack_identity_cannot_be_reused_as_a_definitive_presentation()
    {
        var clock = new FakeClock(Now);
        var dedup = Id(993);
        var sink = new RecordingSink
        {
            Respond = request => new(LocalIncidentPresentationAckOutcome.Presented, request.Candidate, dedup, request.Sequence + 1)
        };
        var coordinator = new LocalIncidentPresentationCoordinator(sink, clock);
        var first = coordinator.Present(Snapshot(Incident(IncidentA, Now.AddSeconds(-10))), true, EnabledPreferences(), Now);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Uncertain, Assert.Single(first.Receipts).Status);
        sink.Respond = request => AckExact(request, dedup);
        var second = coordinator.Present(Snapshot(Incident(IncidentB, Now.AddSeconds(-9))), true, EnabledPreferences(), Now);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Uncertain, Assert.Single(second.Receipts).Status);
        Assert.Equal(LocalIncidentPresentationCoordinator.AckIdentityReused, Assert.Single(second.Receipts).Reason);
        Assert.All(coordinator.SessionReceipts, receipt => Assert.Null(receipt.DedupIdentity));
    }

    [Fact]
    public void Initial_clock_failure_and_invalid_time_release_the_entire_invocation_gate()
    {
        var step = 0;
        var clock = new CallbackClock(() => step switch
        {
            0 => throw new InvalidOperationException("private error"),
            1 => DateTimeOffset.UnixEpoch,
            _ => Now
        });
        var sink = new RecordingSink();
        var coordinator = new LocalIncidentPresentationCoordinator(sink, clock);
        var snapshot = Snapshot(Incident(IncidentA, Now.AddSeconds(-10)));
        var failed = coordinator.Present(snapshot, true, EnabledPreferences(), Now);
        Assert.Contains(LocalIncidentPresentationCoordinator.ClockUnavailable, failed.RejectionReasons);
        step++;
        var invalid = coordinator.Present(snapshot, true, EnabledPreferences(), Now);
        Assert.Contains(LocalIncidentNotificationAdapter.CurrentTimeInvalid, invalid.RejectionReasons);
        Assert.Empty(sink.Requests);
        step++;
        var result = coordinator.Present(snapshot, true, EnabledPreferences(), Now);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Presented, Assert.Single(result.Receipts).Status);
        Assert.Single(sink.Requests);
    }

    [Fact]
    public void Reentrant_clock_is_rejected_before_it_reads_or_evaluates()
    {
        LocalIncidentPresentationCoordinator? coordinator = null;
        LocalIncidentPresentationResult? nested = null;
        var clock = new CallbackClock(() =>
        {
            nested = coordinator!.Present(Snapshot(Incident(IncidentB, Now.AddSeconds(-9))), true, EnabledPreferences(100), Now);
            return Now;
        });
        var sink = new RecordingSink();
        coordinator = new LocalIncidentPresentationCoordinator(sink, clock);
        var result = coordinator.Present(Snapshot(Incident(IncidentA, Now.AddSeconds(-10))), true, EnabledPreferences(), Now);
        Assert.Equal(2, clock.Reads); // initial evaluation and immediate pre-sink check only
        Assert.NotNull(nested);
        Assert.Contains(LocalIncidentPresentationCoordinator.ReentrantInvocation, nested.RejectionReasons);
        Assert.Empty(nested.Receipts);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Presented, Assert.Single(result.Receipts).Status);
        Assert.Single(sink.Requests);
    }

    [Fact]
    public async Task Overlap_during_initial_clock_is_rejected_without_advancing_clock_or_revision()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var clock = new CallbackClock(() =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return Now;
        });
        var sink = new RecordingSink();
        var coordinator = new LocalIncidentPresentationCoordinator(sink, clock);
        var task = Task.Run(() => coordinator.Present(Snapshot(Incident(IncidentA, Now.AddSeconds(-10))), true, EnabledPreferences(), Now));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            var overlap = coordinator.Present(Snapshot(Incident(IncidentB, Now.AddSeconds(-9))), true, EnabledPreferences(100), Now);
            Assert.Contains(LocalIncidentPresentationCoordinator.OverlapInProgress, overlap.RejectionReasons);
            Assert.Empty(overlap.Receipts);
            Assert.Equal(1, clock.Reads);
            Assert.Empty(coordinator.SessionReceipts);
        }
        finally { release.Set(); }
        var result = await task;
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Presented, Assert.Single(result.Receipts).Status);
        Assert.Equal(2, clock.Reads);
        Assert.Single(sink.Requests);
    }

    [Fact]
    public void Newer_disabled_preference_on_disconnected_input_prevents_older_or_conflicting_enable()
    {
        var clock = new FakeClock(Now);
        var sink = new RecordingSink();
        var coordinator = new LocalIncidentPresentationCoordinator(sink, clock);
        var snapshot = Snapshot(Incident(IncidentA, Now.AddSeconds(-10)));
        var disabled = PreferencesWithTarget(LocalNotificationPreferenceStoreInitializer.CurrentUserTarget.TargetId,
            4, NotificationPreferences.DefaultOff);
        var observed = coordinator.Present(snapshot, false, disabled, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.SnapshotDisconnected, observed.RejectionReasons);
        Assert.Contains(LocalIncidentNotificationAdapter.LocalInAppDisabled, observed.RejectionReasons);
        var rollback = coordinator.Present(snapshot, true, EnabledPreferences(3), Now);
        Assert.Contains(LocalIncidentPresentationCoordinator.PreferenceRevisionRollback, rollback.RejectionReasons);
        var conflict = coordinator.Present(snapshot, true, EnabledPreferences(4), Now);
        Assert.Contains(LocalIncidentPresentationCoordinator.PreferenceRevisionConflict, conflict.RejectionReasons);
        var same = coordinator.Present(snapshot, true, disabled, Now);
        Assert.Contains(LocalIncidentPresentationCoordinator.PreferenceRevisionConflict, same.RejectionReasons);
        Assert.Empty(sink.Requests);
        var valid = coordinator.Present(snapshot, true, EnabledPreferences(5), Now);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Presented, Assert.Single(valid.Receipts).Status);
    }

    [Fact]
    public void Valid_preference_acquisition_floor_rejects_older_same_revision_and_invalid_newer_does_not_poison()
    {
        var clock = new FakeClock(Now);
        var sink = new RecordingSink();
        var coordinator = new LocalIncidentPresentationCoordinator(sink, clock);
        var snapshot = Snapshot(Incident(IncidentA, Now.AddSeconds(-10)));
        var valid = coordinator.Present(snapshot, false, EnabledPreferences(2), Now);
        Assert.Empty(valid.Receipts);
        var invalid = coordinator.Present(snapshot, true, PreferencesWithTarget("foreign", 999, Enabled()), Now);
        Assert.Contains(LocalIncidentNotificationAdapter.PreferencesTargetMismatch, invalid.RejectionReasons);
        var older = coordinator.Present(snapshot, true, EnabledPreferences(2), Now.AddSeconds(-1));
        Assert.Contains(LocalIncidentPresentationCoordinator.PreferenceAcquisitionRollback, older.RejectionReasons);
        Assert.Empty(sink.Requests);
        var result = coordinator.Present(snapshot, true, EnabledPreferences(2), Now);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Presented, Assert.Single(result.Receipts).Status);
    }

    [Fact]
    public void Mid_batch_time_expiry_suppresses_remaining_candidates()
    {
        var clock = new FakeClock(Now);
        var sink = new RecordingSink { Respond = request =>
            {
                clock.UtcNow = Now.AddMinutes(4);
                return AckExact(request, Id(996));
            }
        };
        var coordinator = new LocalIncidentPresentationCoordinator(sink, clock);
        var result = coordinator.Present(Snapshot(Incident(IncidentA, Now.AddSeconds(-10)),
            Incident(IncidentB, Now.AddSeconds(-9))), true, EnabledPreferences(), Now);
        Assert.Equal(2, result.Receipts.Count);
        Assert.Equal(IncidentB, result.Receipts[0].IncidentId);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Presented, result.Receipts[0].Status);
        Assert.Equal(Now, result.Receipts[0].RecordedAtUtc);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Suppressed, result.Receipts[1].Status);
        Assert.Equal(LocalIncidentPresentationCoordinator.CandidateRevalidationFailed, result.Receipts[1].Reason);
        Assert.Contains(LocalIncidentNotificationAdapter.SnapshotStale, result.RejectionReasons);
        Assert.Contains(LocalIncidentNotificationAdapter.PreferenceStale, result.RejectionReasons);
        Assert.Single(sink.Requests);
        Assert.Single(coordinator.SessionReceipts);
    }

    [Theory]
    [InlineData(false, LocalIncidentPresentationCoordinator.ClockRollback)]
    [InlineData(true, LocalIncidentPresentationCoordinator.ClockUnavailable)]
    public void Mid_batch_clock_rollback_or_failure_suppresses_all_remaining_and_keeps_history_order(bool throws, string reason)
    {
        var switched = false;
        var clock = new CallbackClock(() => switched
            ? throws ? throw new InvalidOperationException("private error") : Now.AddSeconds(-1)
            : Now);
        var sink = new RecordingSink { Respond = request =>
            {
                switched = true;
                return AckExact(request, Id(997));
            }
        };
        var coordinator = new LocalIncidentPresentationCoordinator(sink, clock);
        var result = coordinator.Present(Snapshot(Incident(IncidentA, Now.AddSeconds(-10)),
            Incident(IncidentB, Now.AddSeconds(-9)), Incident(Id(3), Now.AddSeconds(-8))), true, EnabledPreferences(), Now);
        Assert.Equal(3, result.Receipts.Count);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Presented, result.Receipts[0].Status);
        Assert.All(result.Receipts.Skip(1), receipt =>
        {
            Assert.Equal(LocalIncidentPresentationReceiptStatus.Suppressed, receipt.Status);
            Assert.Equal(reason, receipt.Reason);
            Assert.Equal(Now, receipt.RecordedAtUtc);
        });
        Assert.Contains(reason, result.RejectionReasons);
        Assert.Single(sink.Requests);
        Assert.Single(coordinator.SessionReceipts);
        switched = false;
        sink.Respond = request => AckExact(request, Id(998));
        var next = coordinator.Present(Snapshot(Incident(IncidentA, Now.AddSeconds(-10))), true, EnabledPreferences(), Now);
        Assert.Equal(2L, Assert.Single(next.Receipts).Sequence);
        Assert.Equal(new long[] { 1, 2 }, coordinator.SessionReceipts.Select(receipt => receipt.Sequence));
    }

    [Fact]
    public void Revalidation_rejects_changed_candidate_content_without_attempting_replacement()
    {
        var clock = new FakeClock(Now);
        var incidents = new List<ViewIncident>
        {
            Incident(IncidentA, Now.AddSeconds(-10)), Incident(IncidentB, Now.AddSeconds(-9))
        };
        var sink = new RecordingSink { Respond = request =>
            {
                incidents[0] = incidents[0] with { Code = "service_stopped" };
                return AckExact(request, Id(999));
            }
        };
        var coordinator = new LocalIncidentPresentationCoordinator(sink, clock);
        var snapshot = Snapshot() with { Incidents = incidents };
        var result = coordinator.Present(snapshot, true, EnabledPreferences(), Now);
        Assert.Equal(2, result.Receipts.Count);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Presented, result.Receipts[0].Status);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Suppressed, result.Receipts[1].Status);
        Assert.Equal(LocalIncidentPresentationCoordinator.CandidateRevalidationFailed, result.Receipts[1].Reason);
        Assert.Single(sink.Requests);
        Assert.Single(coordinator.SessionReceipts);
    }

    private sealed class CallbackClock(Func<DateTimeOffset> read) : ILocalIncidentPresentationClock
    {
        private int _reads;
        public int Reads => Volatile.Read(ref _reads);
        public DateTimeOffset UtcNow
        {
            get { Interlocked.Increment(ref _reads); return read(); }
        }
    }

    private static LocalIncidentPresentationAcknowledgement AckExact(
        LocalIncidentPresentationRequest request,
        string dedupIdentity) =>
        new(
            LocalIncidentPresentationAckOutcome.Presented,
            request.Candidate,
            dedupIdentity,
            request.Sequence);

    private static DashboardSnapshot Snapshot(params ViewIncident[] incidents) =>
        SnapshotAt(Now, incidents);

    private static DashboardSnapshot SnapshotAt(DateTimeOffset generatedAt, params ViewIncident[] incidents) =>
        new(generatedAt, "Shadow", true, false,
            new ViewMetric(generatedAt, 10), new ViewMetric(generatedAt, 20), null,
            [], [], [], 0, incidents, [], [], [])
        {
            DataState = new(Available, Available, Available, Available, Available, Available, Available)
        };

    private static ViewIncident Incident(string id, DateTimeOffset atUtc) =>
        new(id, "Active", "disk_capacity", 90, "High", atUtc, 1);

    private static string Id(int value) =>
        $"{value:x8}{value:x8}{value:x8}{value:x8}";

    private static NotificationPreferences Enabled() =>
        NotificationPreferences.DefaultOff.WithEnabled(NotificationChannel.LocalInApp, true);

    private static NotificationPreferenceLoadResult EnabledPreferences(long revision = 1) =>
        PreferencesWithTarget(
            LocalNotificationPreferenceStoreInitializer.CurrentUserTarget.TargetId,
            revision,
            Enabled());

    private static NotificationPreferenceLoadResult PreferencesWithTarget(
        string targetId, long revision, NotificationPreferences preferences) =>
        new(
            true,
            PersistenceCodes.Success,
            new NotificationPreferenceTarget(targetId),
            revision,
            preferences,
            preferences);

    private sealed class FakeClock(DateTimeOffset now) : ILocalIncidentPresentationClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }

    private sealed class RecordingSink : ILocalIncidentPresentationSink
    {
        public Func<LocalIncidentPresentationRequest, LocalIncidentPresentationAcknowledgement?>? Respond { get; set; }
        public List<LocalIncidentPresentationRequest> Requests { get; } = [];

        public LocalIncidentPresentationAcknowledgement? Present(LocalIncidentPresentationRequest request)
        {
            Requests.Add(request);
            return Respond is null ? AckExact(request, Id(checked((int)request.Sequence + 1000))) : Respond(request);
        }
    }
}
