using System;
using System.Collections.Generic;
using System.Linq;
using HostAgent.Core.Dashboard;
using HostAgent.NotificationCenter.Models;
using HostAgent.NotificationCenter.Persistence;
using HostAgent.NotificationCenter.Simulation;

namespace HostAgent.Desktop;

internal enum LocalIncidentPresentationReceiptStatus
{
    Presented,
    Suppressed,
    Failed,
    Uncertain
}

internal sealed record LocalIncidentPresentationReceipt(
    LocalIncidentNotificationCandidate? Candidate,
    LocalIncidentPresentationReceiptStatus Status,
    string Reason,
    string? DedupIdentity,
    long Sequence,
    DateTimeOffset RecordedAtUtc)
{
    public string? IncidentId => Candidate?.IncidentId;

    public bool IsPresentationAcknowledged =>
        Status == LocalIncidentPresentationReceiptStatus.Presented;

    public bool UserSeenClaimed => false;

    public bool DeliveryClaimed => false;
}

internal sealed record LocalIncidentPresentationResult
{
    public IReadOnlyList<LocalIncidentPresentationReceipt> Receipts { get; }
    public IReadOnlyList<string> RejectionReasons { get; }
    public IReadOnlyList<LocalIncidentNotificationDenial> DeniedIncidents { get; }
    public bool IsDeliveryClaim => false;
    public bool IsUserSeenClaim => false;
    public bool CallerRevalidationRequired => true;

    internal LocalIncidentPresentationResult(
        IReadOnlyList<LocalIncidentPresentationReceipt> receipts,
        IReadOnlyList<string> rejectionReasons,
        IReadOnlyList<LocalIncidentNotificationDenial> deniedIncidents)
    {
        Receipts = Array.AsReadOnly(receipts.ToArray());
        RejectionReasons = Array.AsReadOnly(
            rejectionReasons.Distinct(StringComparer.Ordinal).ToArray());
        DeniedIncidents = Array.AsReadOnly(deniedIncidents.ToArray());
    }
}

internal sealed class LocalIncidentPresentationCoordinator
{
    internal const int MaximumSessionReceipts = 64;

    internal const string ClockUnavailable = "clock_unavailable";
    internal const string ClockRollback = "clock_rollback";
    internal const string ReentrantInvocation = "reentrant_invocation";
    internal const string OverlapInProgress = "overlap_in_progress";
    internal const string DuplicateCandidate = "duplicate_candidate";
    internal const string CapacityExhausted = "capacity_exhausted";
    internal const string AdapterFailure = "adapter_failure";
    internal const string SinkException = "sink_exception";
    internal const string SinkRejected = "sink_rejected";
    internal const string SinkNotVisible = "sink_not_visible";
    internal const string SinkUnavailable = "sink_unavailable";
    internal const string SinkConflicted = "sink_conflicted";
    internal const string AckMismatch = "ack_mismatch";
    internal const string AckIdentityReused = "ack_identity_reused";
    internal const string PresentedAcknowledged = "presented_acknowledged";
    internal const string CandidateRevalidationFailed = "candidate_revalidation_failed";
    internal const string PreferenceRevisionRollback = "preference_revision_rollback";
    internal const string PreferenceRevisionConflict = "preference_revision_conflict";
    internal const string PreferenceAcquisitionRollback = "preference_acquisition_rollback";

    private readonly ILocalIncidentPresentationSink _sink;
    private readonly ILocalIncidentPresentationClock _clock;
    private readonly object _sync = new();
    private readonly HashSet<CandidateKey> _claimed = [];
    private readonly HashSet<string> _dedupIdentities = new(StringComparer.Ordinal);
    private readonly List<LocalIncidentPresentationReceipt> _receipts = [];
    private long _nextSequence;
    private DateTimeOffset? _lastClockUtc;
    private bool _presenting;
    private int _presentingThreadId;
    private long _preferenceRevisionFloor;
    private NotificationPreferences? _preferenceRevisionValue;
    private DateTimeOffset _preferenceAcquiredAtUtc;
    private bool _preferenceRevisionConflict;

    internal LocalIncidentPresentationCoordinator(
        ILocalIncidentPresentationSink sink,
        ILocalIncidentPresentationClock clock)
    {
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    internal IReadOnlyList<LocalIncidentPresentationReceipt> SessionReceipts
    {
        get
        {
            lock (_sync)
            {
                return Array.AsReadOnly(_receipts.ToArray());
            }
        }
    }

    internal LocalIncidentPresentationResult Present(
        DashboardSnapshot? snapshot,
        bool connected,
        NotificationPreferenceLoadResult? preferences,
        DateTimeOffset preferenceAcquiredAtUtc)
    {
        // Reserve the entire invocation before calling either injected dependency. Never hold the
        // lock across a callback, but do not let an overlapping or reentrant caller evaluate,
        // advance clock/revision high-water marks or assign receipts until this batch completes.
        lock (_sync)
        {
            if (_presenting)
                return Reject(_presentingThreadId == Environment.CurrentManagedThreadId
                    ? ReentrantInvocation : OverlapInProgress);
            _presenting = true;
            _presentingThreadId = Environment.CurrentManagedThreadId;
        }
        try
        {
            if (!TryReadClock(out var now, out var clockDenial)) return Reject(clockDenial);
            // Valid preference evidence is independent of the dashboard and may be explicitly
            // disabled. Remember it even if no candidate can be evaluated from this snapshot.
            if (TryObservePreference(preferences, preferenceAcquiredAtUtc, now) is { } preferenceDenial)
                return Reject(preferenceDenial);
            if (!TryEvaluate(snapshot, connected, preferences, preferenceAcquiredAtUtc, now, out var initial))
                return Reject(AdapterFailure);
            if (initial.Candidates.Count == 0) return FromEvaluation(initial, []);

            var receipts = new List<LocalIncidentPresentationReceipt>();
            var rejectionReasons = new List<string>(initial.DenialReasons);
            var deniedIncidents = new List<LocalIncidentNotificationDenial>(initial.DeniedIncidents);
            string? batchDenial = null;
            foreach (var candidate in initial.Candidates)
            {
                // The caller supplies point-in-time inputs. Check the same exact candidate against
                // those inputs and a fresh trusted clock immediately before attempting the sink.
                // A long-running or failing sink may make the remaining candidates ineligible.
                if (batchDenial is null)
                {
                    if (!TryReadClock(out var freshNow, out clockDenial))
                        batchDenial = clockDenial;
                    else
                    {
                        now = freshNow;
                        if (TryObservePreference(preferences, preferenceAcquiredAtUtc, now) is { } recheckDenial)
                            batchDenial = recheckDenial;
                        else if (!TryEvaluate(snapshot, connected, preferences, preferenceAcquiredAtUtc, now, out var fresh))
                            batchDenial = AdapterFailure;
                        else if (!fresh.Candidates.Contains(candidate))
                        {
                            // Preserve the adapter's allowlisted, bounded denial evidence. Do not
                            // introduce newly eligible candidates or acknowledge altered content.
                            rejectionReasons.AddRange(fresh.DenialReasons);
                            deniedIncidents.AddRange(fresh.DeniedIncidents);
                            rejectionReasons.Add(CandidateRevalidationFailed);
                            receipts.Add(Suppressed(candidate, CandidateRevalidationFailed, now));
                            continue;
                        }
                    }
                }
                if (batchDenial is not null)
                {
                    rejectionReasons.Add(batchDenial);
                    // If the latest clock read failed, 'now' remains the last trusted timestamp.
                    receipts.Add(Suppressed(candidate, batchDenial, now));
                    continue;
                }
                if (!TryReserve(candidate, out var sequence, out var suppression))
                {
                    receipts.Add(Suppressed(candidate, suppression, now));
                    continue;
                }

                var request = new LocalIncidentPresentationRequest(candidate, sequence);
                LocalIncidentPresentationAcknowledgement? acknowledgement = null;
                var sinkFailed = false;
                try { acknowledgement = _sink.Present(request); }
                catch (Exception error) when (error is not OutOfMemoryException) { sinkFailed = true; }
                if (!sinkFailed && acknowledgement is
                    { Outcome: LocalIncidentPresentationAckOutcome.NotVisible, DedupIdentity: null } notVisible &&
                    notVisible.IsExactAttemptOf(request))
                {
                    // This is the one definitive no-side-effect result: the row never entered the
                    // visible viewport, so a later refresh after scrolling may try the same candidate.
                    lock (_sync) _claimed.Remove(CandidateKey.From(candidate));
                    rejectionReasons.Add(SinkNotVisible);
                    continue;
                }
                // RecordedAtUtc is the last verified time at attempt start, not a claim about when
                // a user saw the row. The next callback must pass a new clock/evidence check.
                var receipt = Complete(request, acknowledgement, sinkFailed, now);
                lock (_sync) _receipts.Add(receipt);
                receipts.Add(receipt);
            }
            return new(receipts, rejectionReasons, deniedIncidents.Distinct().ToArray());
        }
        finally
        {
            lock (_sync)
            {
                _presenting = false;
                _presentingThreadId = 0;
            }
        }
    }

    private bool TryReadClock(out DateTimeOffset now, out string denial)
    {
        now = default;
        try { now = _clock.UtcNow.ToUniversalTime(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            denial = ClockUnavailable;
            return false;
        }
        if (now <= DateTimeOffset.UnixEpoch)
        {
            denial = LocalIncidentNotificationAdapter.CurrentTimeInvalid;
            return false;
        }
        if (_lastClockUtc is { } last && now < last)
        {
            denial = ClockRollback;
            return false;
        }
        _lastClockUtc = now;
        denial = string.Empty;
        return true;
    }

    private string? TryObservePreference(NotificationPreferenceLoadResult? load, DateTimeOffset acquiredAt, DateTimeOffset now)
    {
        // Invalid/unavailable evidence never updates the floor; the adapter will reject it.
        if (load is not { Succeeded: true, Code: PersistenceCodes.Success, Revision: > 0,
                Target: not null, Preferences: not null, EffectivePreferences: not null } ||
            !Equals(load.Target, LocalNotificationPreferenceStoreInitializer.CurrentUserTarget) ||
            acquiredAt <= DateTimeOffset.UnixEpoch || acquiredAt > now ||
            now - acquiredAt > LocalIncidentNotificationAdapter.MaximumPreferenceAge ||
            !NotificationPreferencesValidator.Validate(load.Preferences).IsValid ||
            !NotificationPreferencesValidator.Validate(load.EffectivePreferences).IsValid ||
            !Equals(load.Preferences, load.EffectivePreferences))
            return null;

        var revision = load.Revision.Value;
        if (revision < _preferenceRevisionFloor) return PreferenceRevisionRollback;
        if (revision == _preferenceRevisionFloor)
        {
            if (!Equals(load.EffectivePreferences, _preferenceRevisionValue)) _preferenceRevisionConflict = true;
            if (_preferenceRevisionConflict) return PreferenceRevisionConflict;
            if (acquiredAt < _preferenceAcquiredAtUtc) return PreferenceAcquisitionRollback;
        }
        else
        {
            _preferenceRevisionFloor = revision;
            _preferenceRevisionValue = load.EffectivePreferences;
            _preferenceRevisionConflict = false;
        }
        _preferenceAcquiredAtUtc = acquiredAt;
        return null;
    }

    private static bool TryEvaluate(DashboardSnapshot? snapshot, bool connected,
        NotificationPreferenceLoadResult? preferences, DateTimeOffset acquiredAt, DateTimeOffset now,
        out LocalIncidentNotificationResult evaluation)
    {
        try
        {
            evaluation = LocalIncidentNotificationAdapter.Evaluate(snapshot, connected, preferences, acquiredAt, now);
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            evaluation = new([], [], [AdapterFailure]);
            return false;
        }
    }

    private bool TryReserve(LocalIncidentNotificationCandidate candidate, out long sequence, out string suppression)
    {
        lock (_sync)
        {
            var key = CandidateKey.From(candidate);
            if (_claimed.Contains(key))
            {
                suppression = DuplicateCandidate;
                sequence = 0;
                return false;
            }
            if (_claimed.Count >= MaximumSessionReceipts)
            {
                suppression = CapacityExhausted;
                sequence = 0;
                return false;
            }
            // Reserve before calling the sink. Failed/uncertain acknowledgements still consume the
            // attempt to prevent accidental repeated presentation after an ambiguous side effect.
            _claimed.Add(key);
            sequence = ++_nextSequence;
            suppression = string.Empty;
            return true;
        }
    }

    private static LocalIncidentPresentationReceipt Suppressed(LocalIncidentNotificationCandidate candidate, string reason, DateTimeOffset now) =>
        new(candidate, LocalIncidentPresentationReceiptStatus.Suppressed, reason, null, 0, now);

    private LocalIncidentPresentationReceipt Complete(
        LocalIncidentPresentationRequest request,
        LocalIncidentPresentationAcknowledgement? acknowledgement,
        bool sinkFailed,
        DateTimeOffset now)
    {
        if (sinkFailed || acknowledgement is null)
        {
            return Uncertain(request, SinkException, now);
        }

        // An ambiguous acknowledgement might follow a partial side effect. Even if the candidate
        // or sequence is wrong, reserve any canonical opaque identity returned by that attempt so
        // a later response cannot turn its reuse into an apparently independent presentation.
        var identityReused = false;
        if (LocalIncidentPresentationAcknowledgement.IsValidDedupIdentity(acknowledgement.DedupIdentity))
        {
            lock (_sync) identityReused = !_dedupIdentities.Add(acknowledgement.DedupIdentity!);
        }
        if (!acknowledgement.IsExactAttemptOf(request)) return Uncertain(request, AckMismatch, now);
        if (acknowledgement.Outcome != LocalIncidentPresentationAckOutcome.Presented)
        {
            return acknowledgement.Outcome switch
            {
                // Rejected is definitive only for an exact, explicit no-presentation response.
                LocalIncidentPresentationAckOutcome.Rejected when acknowledgement.DedupIdentity is null => Failed(request, SinkRejected, now),
                LocalIncidentPresentationAckOutcome.Unavailable => Uncertain(request, SinkUnavailable, now),
                LocalIncidentPresentationAckOutcome.Conflicted => Uncertain(request, SinkConflicted, now),
                _ => Uncertain(request, AckMismatch, now)
            };
        }
        if (!acknowledgement.IsExactAcknowledgementOf(request)) return Uncertain(request, AckMismatch, now);
        if (identityReused) return Uncertain(request, AckIdentityReused, now);

        return new LocalIncidentPresentationReceipt(
            request.Candidate,
            LocalIncidentPresentationReceiptStatus.Presented,
            PresentedAcknowledged,
            acknowledgement.DedupIdentity,
            request.Sequence,
            now);
    }

    private static LocalIncidentPresentationReceipt Failed(
        LocalIncidentPresentationRequest request,
        string reason,
        DateTimeOffset now) =>
        new(
            request.Candidate,
            LocalIncidentPresentationReceiptStatus.Failed,
            reason,
            null,
            request.Sequence,
            now);

    private static LocalIncidentPresentationReceipt Uncertain(
        LocalIncidentPresentationRequest request,
        string reason,
        DateTimeOffset now) =>
        new(
            request.Candidate,
            LocalIncidentPresentationReceiptStatus.Uncertain,
            reason,
            null,
            request.Sequence,
            now);

    private static LocalIncidentPresentationResult Reject(string reason) =>
        new([], [reason], []);

    private static LocalIncidentPresentationResult FromEvaluation(
        LocalIncidentNotificationResult evaluation,
        IReadOnlyList<LocalIncidentPresentationReceipt> receipts) =>
        new(receipts, evaluation.DenialReasons, evaluation.DeniedIncidents);

    private readonly record struct CandidateKey(string IncidentId, long AtUtcTicks)
    {
        internal static CandidateKey From(LocalIncidentNotificationCandidate candidate) =>
            new(candidate.IncidentId, candidate.AtUtc.UtcTicks);
    }
}
