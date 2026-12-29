using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.Desktop;

internal enum AudioSessionControlKind
{
    Volume,
    Mute,
}

internal sealed record AudioSessionControlRow(
    string EndpointId,
    string SessionInstanceId,
    string? IdentityFingerprint,
    string DisplayLabel,
    string? LabelKey,
    float? Volume,
    bool? Muted,
    AudioSessionState State,
    string? StateKey,
    bool IsEligible,
    string? DenialCode);

internal sealed record AudioSessionControlPresentation(
    string? EndpointId,
    bool IsEndpointEligible,
    string? EndpointDenialCode,
    IReadOnlyList<AudioSessionControlRow> Sessions);

internal sealed record AudioSessionControlProposal(
    long ProposalId,
    AudioSessionControlKind Kind,
    string EndpointId,
    string EndpointFingerprint,
    DateTimeOffset EndpointMeasuredAt,
    string SessionInstanceId,
    string SessionFingerprint,
    DateTimeOffset SnapshotMeasuredAt,
    long ProposalTimestamp,
    DateTimeOffset ProposalUtc,
    long ClockGeneration,
    float? ExpectedVolume,
    bool? ExpectedMuted,
    AudioSessionState ExpectedState,
    float? RequestedVolume,
    bool? RequestedMuted,
    string ActionCode,
    string TargetId,
    string ConfirmationKey,
    string DisplayLabel,
    string? DisplayLabelKey);

internal sealed record AudioSessionProposalResult(
    AudioSessionControlProposal? Proposal,
    string? DenialCode)
{
    internal bool IsSuccess => Proposal is not null;
}

internal sealed class DeviceCenterAudioSessionControls : IDisposable
{
    internal const string VolumeActionCode = "ActionAudioSessionVolumeSet";
    internal const string MuteActionCode = "ActionAudioSessionMuteSet";
    private const string KnownLiveSnapshotSource = "windows-wasapi";
    private const string AudioEndpointIdentityKind = "audio-endpoint";
    internal static readonly TimeSpan FreshnessWindow = TimeSpan.FromSeconds(30);

    private readonly Func<string, string, string?, float, CancellationToken, Task<OperationResult>> _setSessionVolume;
    private readonly Func<string, string, string?, bool, CancellationToken, Task<OperationResult>> _setSessionMute;
    private readonly TimeProvider _clock;
    private readonly object _sync = new();
    // A single outstanding proposal; a newer selection/intent supersedes the older one.
    private AudioSessionControlProposal? _issuedProposal;
    private long _proposalSequence;
    private bool _observedClock;
    private DateTimeOffset _utcHighWater;
    private long _timestampHighWater;
    private long _clockGeneration;
    private bool _closed;
    private bool _operationInFlight;
    private CancellationTokenSource? _operationCts;

    internal DeviceCenterAudioSessionControls(
        Func<string, string, string?, float, CancellationToken, Task<OperationResult>> setSessionVolume,
        Func<string, string, string?, bool, CancellationToken, Task<OperationResult>> setSessionMute,
        TimeProvider clock)
    {
        _setSessionVolume = setSessionVolume ?? throw new ArgumentNullException(nameof(setSessionVolume));
        _setSessionMute = setSessionMute ?? throw new ArgumentNullException(nameof(setSessionMute));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    internal AudioSessionControlPresentation Present(AudioSnapshot? snapshot, AudioEndpointRecord? selectedEndpoint)
    {
        var clockCurrent = TryObserveClock(out var now, out _, out _);
        var resolution = ResolveEndpoint(snapshot, selectedEndpoint, now);
        if (!clockCurrent)
            resolution = resolution with { DenialCode = "ErrStaleData" };
        var rows = BuildRows(resolution.Endpoint, resolution.DenialCode);
        return new AudioSessionControlPresentation(
            resolution.Endpoint?.Identity.StableId ?? selectedEndpoint?.Identity.StableId,
            resolution.DenialCode is null,
            resolution.DenialCode,
            rows);
    }

    internal AudioSessionProposalResult CreateVolumeProposal(
        AudioSnapshot? snapshot,
        AudioEndpointRecord? selectedEndpoint,
        string? sessionInstanceId,
        float volume) =>
        CreateProposal(snapshot, selectedEndpoint, sessionInstanceId, AudioSessionControlKind.Volume, volume, null);

    internal AudioSessionProposalResult CreateMuteProposal(
        AudioSnapshot? snapshot,
        AudioEndpointRecord? selectedEndpoint,
        string? sessionInstanceId,
        bool muted) =>
        CreateProposal(snapshot, selectedEndpoint, sessionInstanceId, AudioSessionControlKind.Mute, null, muted);

    internal async Task<OperationResult> DispatchAsync(
        AudioSessionControlProposal? proposal,
        AudioSnapshot? currentSnapshot,
        AudioEndpointRecord? currentSelection,
        string? selectedSessionInstanceId,
        bool confirmed,
        CancellationToken cancellationToken)
    {
        if (proposal is null)
        {
            return new OperationResult(
                OperationOutcome.Rejected,
                "ActionAudioSessionControl",
                null,
                _clock.GetUtcNow(),
                "ErrIdentityMismatch");
        }

        using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_sync)
        {
            if (_closed)
                return Result(proposal, OperationOutcome.Cancelled, "OpCancelled");
            if (_operationInFlight)
                return Result(proposal, OperationOutcome.Rejected, "ErrOperationPending");
            if (!ReferenceEquals(_issuedProposal, proposal))
                return Result(proposal, OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
            if (!confirmed)
                return Result(proposal, OperationOutcome.ConfirmationRequired, "ErrConfirmationRequired");
            _issuedProposal = null; // consume before revalidation; never retry implicitly
            _operationInFlight = true;
            _operationCts = operationCts;
        }

        try
        {
            if (operationCts.IsCancellationRequested)
                return Result(proposal, OperationOutcome.Cancelled, "OpCancelled");

            if (!TryValidateProposalClock(proposal, out var now))
                return Result(proposal, OperationOutcome.StaleIdentity, "ErrStaleData");
            var denial = Revalidate(proposal, currentSnapshot, currentSelection, selectedSessionInstanceId, now);
            if (denial is not null)
                return Result(proposal, OutcomeForDenial(denial), denial);

            if (operationCts.IsCancellationRequested)
                return Result(proposal, OperationOutcome.Cancelled, "OpCancelled");

            var isVolume = proposal.Kind == AudioSessionControlKind.Volume;
            if (isVolume && proposal.RequestedVolume is not float)
                return Result(proposal, OperationOutcome.Rejected, "ErrInvalidValue");
            if (!isVolume && proposal.RequestedMuted is not bool)
                return Result(proposal, OperationOutcome.Rejected, "ErrInvalidValue");

            var requestedVolume = proposal.RequestedVolume.GetValueOrDefault();
            var requestedMuted = proposal.RequestedMuted.GetValueOrDefault();

            // The confirmation lifetime and measured-time freshness must both hold at dispatch.
            if (!TryValidateProposalClock(proposal, out now) ||
                !IsFresh(proposal.SnapshotMeasuredAt, now) || !IsFresh(proposal.EndpointMeasuredAt, now))
                return Result(proposal, OperationOutcome.StaleIdentity, "ErrStaleData");
            if (operationCts.IsCancellationRequested)
                return Result(proposal, OperationOutcome.Cancelled, "OpCancelled");

            OperationResult? result;
            try
            {
                var operation = isVolume
                    ? _setSessionVolume(
                        proposal.EndpointId,
                        proposal.SessionInstanceId,
                        proposal.SessionFingerprint,
                        requestedVolume,
                        operationCts.Token)
                    : _setSessionMute(
                        proposal.EndpointId,
                        proposal.SessionInstanceId,
                        proposal.SessionFingerprint,
                        requestedMuted,
                        operationCts.Token);
                result = await operation.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return Result(proposal, OperationOutcome.Cancelled, "OpCancelled", "write_cancelled_uncertain", systemMayHaveChanged: true);
            }
            catch (Exception exception)
            {
                return Result(proposal, OperationOutcome.Failed, "ErrApiFailure", exception.GetType().Name, systemMayHaveChanged: true);
            }

            return NormalizeOperationResult(proposal, result, _clock.GetUtcNow());
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_operationCts, operationCts))
                    _operationCts = null;
                _operationInFlight = false;
            }
        }
    }

    internal void Close() => Dispose();

    public void Dispose()
    {
        CancellationTokenSource? operationCts;
        lock (_sync)
        {
            _closed = true;
            _issuedProposal = null;
            operationCts = _operationCts;
        }
        if (operationCts is null)
            return;
        try
        {
            operationCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private AudioSessionProposalResult CreateProposal(
        AudioSnapshot? snapshot,
        AudioEndpointRecord? selectedEndpoint,
        string? sessionInstanceId,
        AudioSessionControlKind kind,
        float? requestedVolume,
        bool? requestedMuted)
    {
        if (kind == AudioSessionControlKind.Volume)
        {
            if (requestedVolume is not float volume || !float.IsFinite(volume) || volume is < 0f or > 1f)
                return new AudioSessionProposalResult(null, "ErrInvalidValue");
        }
        else if (requestedMuted is null)
        {
            return new AudioSessionProposalResult(null, "ErrInvalidValue");
        }

        if (string.IsNullOrWhiteSpace(sessionInstanceId))
            return new AudioSessionProposalResult(null, "ErrIdentityIncomplete");

        lock (_sync)
        {
            if (_closed)
                return new AudioSessionProposalResult(null, "OpCancelled");
            if (_operationInFlight)
                return new AudioSessionProposalResult(null, "ErrOperationPending");
        }

        if (snapshot is null)
            return new AudioSessionProposalResult(null, "ErrStaleData");

        if (!TryObserveClock(out var now, out var proposalTimestamp, out var clockGeneration))
            return new AudioSessionProposalResult(null, "ErrStaleData");
        var resolution = ResolveEndpoint(snapshot, selectedEndpoint, now);
        var endpoint = resolution.Endpoint;
        if (resolution.DenialCode is not null || endpoint is null)
            return new AudioSessionProposalResult(null, resolution.DenialCode ?? "ErrStaleData");

        var matches = endpoint.Sessions
            .Where(candidate =>
                !string.IsNullOrWhiteSpace(candidate.SessionInstanceId) &&
                string.Equals(candidate.SessionInstanceId, sessionInstanceId, StringComparison.Ordinal))
            .ToArray();
        if (matches.Length == 0)
            return new AudioSessionProposalResult(null, "ErrIdentityMismatch");
        if (matches.Length > 1)
            return new AudioSessionProposalResult(null, "ErrAmbiguousIdentity");

        var session = matches[0];
        var instanceCounts = CountNonBlank(endpoint.Sessions.Select(candidate => candidate.SessionInstanceId));
        var fingerprintCounts = CountNonBlank(endpoint.Sessions.Select(candidate => candidate.IdentityFingerprint));
        var sessionDenial = EvaluateSessionDenial(endpoint, session, instanceCounts, fingerprintCounts);
        if (sessionDenial is not null)
            return new AudioSessionProposalResult(null, sessionDenial);

        var endpointFingerprint = endpoint.IdentityFingerprint;
        if (string.IsNullOrWhiteSpace(endpointFingerprint))
            return new AudioSessionProposalResult(null, "ErrIdentityIncomplete");
        var sessionFingerprint = session.IdentityFingerprint;
        if (string.IsNullOrWhiteSpace(sessionFingerprint))
            return new AudioSessionProposalResult(null, "ErrIdentityIncomplete");
        if (session.Volume is not float expectedVolume || session.Muted is not bool expectedMuted)
            return new AudioSessionProposalResult(null, "IssueAudioSessionUnavailable");

        var endpointId = endpoint.Identity.StableId;
        var label = SessionLabel(session);
        var labelKey = label.Length == 0 ? (session.IsSystemSounds ? "AudioSessionSystem" : "AudioSessionApp") : null;
        var proposal = new AudioSessionControlProposal(
            Interlocked.Increment(ref _proposalSequence),
            kind,
            endpointId,
            endpointFingerprint,
            endpoint.MeasuredAt,
            session.SessionInstanceId,
            sessionFingerprint,
            snapshot.MeasuredAt,
            proposalTimestamp,
            now,
            clockGeneration,
            expectedVolume,
            expectedMuted,
            session.State,
            kind == AudioSessionControlKind.Volume ? requestedVolume : null,
            kind == AudioSessionControlKind.Mute ? requestedMuted : null,
            kind == AudioSessionControlKind.Volume ? VolumeActionCode : MuteActionCode,
            $"{endpointId}#{session.SessionInstanceId}",
            kind == AudioSessionControlKind.Volume
                ? "AudioSessionConfirmVolume"
                : requestedMuted == true ? "AudioSessionConfirmMute" : "AudioSessionConfirmUnmute",
            label,
            labelKey);

        lock (_sync)
        {
            if (_closed)
                return new AudioSessionProposalResult(null, "OpCancelled");
            if (_operationInFlight)
                return new AudioSessionProposalResult(null, "ErrOperationPending");
            if (!TryValidateProposalClock(proposal, out var publishUtc) ||
                !IsFresh(proposal.SnapshotMeasuredAt, publishUtc) || !IsFresh(proposal.EndpointMeasuredAt, publishUtc))
                return new AudioSessionProposalResult(null, "ErrStaleData");
            _issuedProposal = proposal;
        }

        return new AudioSessionProposalResult(proposal, null);
    }

    // Clock samples are serialized so observations cannot move backwards unnoticed.
    // Once a rollback is observed, a previously issued proposal cannot revive on recovery.
    private bool TryObserveClock(out DateTimeOffset utc, out long timestamp, out long generation)
    {
        lock (_sync)
        {
            utc = _clock.GetUtcNow();
            timestamp = _clock.GetTimestamp();
            if (_observedClock && (utc < _utcHighWater || timestamp < _timestampHighWater))
            {
                generation = ++_clockGeneration;
                return false;
            }
            _observedClock = true;
            _utcHighWater = utc;
            _timestampHighWater = timestamp;
            generation = _clockGeneration;
            return true;
        }
    }

    private bool TryValidateProposalClock(AudioSessionControlProposal proposal, out DateTimeOffset utc)
    {
        if (!TryObserveClock(out utc, out var timestamp, out var generation) ||
            generation != proposal.ClockGeneration || utc < proposal.ProposalUtc ||
            timestamp < proposal.ProposalTimestamp)
            return false;
        try
        {
            var elapsed = _clock.GetElapsedTime(proposal.ProposalTimestamp, timestamp);
            return elapsed >= TimeSpan.Zero && elapsed <= FreshnessWindow;
        }
        catch (ArgumentException) { return false; }
        catch (OverflowException) { return false; }
    }

    private static string? Revalidate(
        AudioSessionControlProposal proposal,
        AudioSnapshot? snapshot,
        AudioEndpointRecord? selection,
        string? selectedSessionInstanceId,
        DateTimeOffset now)
    {
        if (!string.Equals(selectedSessionInstanceId, proposal.SessionInstanceId, StringComparison.Ordinal))
            return "ErrIdentityMismatch";
        if (snapshot is null || selection is null)
            return "ErrStaleData";
        if (snapshot.MeasuredAt != proposal.SnapshotMeasuredAt)
            return "ErrStaleData";

        var resolution = ResolveEndpoint(snapshot, selection, now);
        var endpoint = resolution.Endpoint;
        if (resolution.DenialCode is not null || endpoint is null)
            return resolution.DenialCode ?? "ErrStaleData";

        if (!string.Equals(endpoint.Identity.StableId, proposal.EndpointId, StringComparison.Ordinal) ||
            !string.Equals(endpoint.IdentityFingerprint, proposal.EndpointFingerprint, StringComparison.Ordinal) ||
            endpoint.MeasuredAt != proposal.EndpointMeasuredAt)
            return "ErrIdentityMismatch";

        var matches = endpoint.Sessions
            .Where(candidate =>
                !string.IsNullOrWhiteSpace(candidate.SessionInstanceId) &&
                string.Equals(candidate.SessionInstanceId, proposal.SessionInstanceId, StringComparison.Ordinal))
            .ToArray();
        if (matches.Length == 0)
            return "ErrIdentityMismatch";
        if (matches.Length > 1)
            return "ErrAmbiguousIdentity";

        var session = matches[0];
        var instanceCounts = CountNonBlank(endpoint.Sessions.Select(candidate => candidate.SessionInstanceId));
        var fingerprintCounts = CountNonBlank(endpoint.Sessions.Select(candidate => candidate.IdentityFingerprint));
        var sessionDenial = EvaluateSessionDenial(endpoint, session, instanceCounts, fingerprintCounts);
        if (sessionDenial is not null)
            return sessionDenial;

        if (!string.Equals(session.IdentityFingerprint, proposal.SessionFingerprint, StringComparison.Ordinal) ||
            session.Volume != proposal.ExpectedVolume ||
            session.Muted != proposal.ExpectedMuted ||
            session.State != proposal.ExpectedState)
            return "ErrIdentityMismatch";

        if (proposal.Kind == AudioSessionControlKind.Volume)
        {
            if (proposal.RequestedVolume is not float volume ||
                !float.IsFinite(volume) ||
                volume is < 0f or > 1f)
                return "ErrInvalidValue";
        }
        else if (proposal.RequestedMuted is null)
        {
            return "ErrInvalidValue";
        }

        return null;
    }

    private static OperationResult NormalizeOperationResult(
        AudioSessionControlProposal proposal,
        OperationResult? result,
        DateTimeOffset now)
    {
        if (result is null)
        {
            return new OperationResult(
                OperationOutcome.ReadbackFailed,
                proposal.ActionCode,
                proposal.TargetId,
                now,
                "ErrReadbackUnverified",
                "operation_result_missing",
                "unverified")
            {
                SystemMayHaveChanged = true,
            };
        }

        if (string.Equals(result.ActionCode, proposal.ActionCode, StringComparison.Ordinal) &&
            string.Equals(result.TargetId, proposal.TargetId, StringComparison.Ordinal) &&
            (result.Outcome != OperationOutcome.Confirmed || IsExactConfirmation(proposal, result)))
            return result;

        return new OperationResult(
            OperationOutcome.ReadbackFailed,
            proposal.ActionCode,
            proposal.TargetId,
            result.Timestamp,
            "ErrReadbackUnverified",
            "operation_result_mismatch",
            "unverified")
        {
            SystemMayHaveChanged = true,
        };
    }

    private static bool IsExactConfirmation(AudioSessionControlProposal proposal, OperationResult result)
    {
        if (!string.Equals(result.ActionCode, proposal.ActionCode, StringComparison.Ordinal) ||
            !string.Equals(result.TargetId, proposal.TargetId, StringComparison.Ordinal))
            return false;

        if (proposal.Kind == AudioSessionControlKind.Volume)
        {
            if (proposal.RequestedVolume is not float requested ||
                !float.TryParse(
                    result.ReadbackSummary,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var actual) ||
                !float.IsFinite(actual) ||
                actual is < 0f or > 1f)
                return false;
            return Math.Abs(actual - requested) <= 0.01f;
        }

        return proposal.RequestedMuted is bool requestedMuted &&
            bool.TryParse(result.ReadbackSummary, out var actualMuted) &&
            actualMuted == requestedMuted;
    }

    private static EndpointResolution ResolveEndpoint(
        AudioSnapshot? snapshot,
        AudioEndpointRecord? selection,
        DateTimeOffset now)
    {
        if (snapshot is null || selection is null)
            return new EndpointResolution(null, "ErrStaleData");
        if (snapshot.Endpoints is null || snapshot.Endpoints.Any(candidate => candidate?.Identity is null))
            return new EndpointResolution(null, "ErrEnumerationIncomplete");
        if (selection.Identity is null)
            return new EndpointResolution(null, "ErrIdentityIncomplete");

        var snapshotDenial = EvaluateSnapshot(snapshot, now);
        var endpointId = selection.Identity.StableId;
        if (string.IsNullOrWhiteSpace(endpointId))
            return new EndpointResolution(null, "ErrIdentityIncomplete");

        var matches = snapshot.Endpoints
            .Where(candidate => string.Equals(candidate.Identity.StableId, endpointId, StringComparison.Ordinal))
            .ToArray();
        if (matches.Length == 0)
            return new EndpointResolution(null, "ErrIdentityMismatch");
        if (matches.Length > 1)
            return new EndpointResolution(null, "ErrAmbiguousIdentity");

        var endpoint = matches[0];
        if (selection.Identity != endpoint.Identity ||
            !string.Equals(selection.Source, endpoint.Source, StringComparison.Ordinal) ||
            !string.Equals(selection.IdentityFingerprint, endpoint.IdentityFingerprint, StringComparison.Ordinal) ||
            selection.MeasuredAt != endpoint.MeasuredAt ||
            selection.Kind != endpoint.Kind ||
            selection.EndpointState != endpoint.EndpointState ||
            selection.Status != endpoint.Status ||
            selection.SupportsSessionMixer != endpoint.SupportsSessionMixer ||
            selection.SessionEnumerationCompleteness != endpoint.SessionEnumerationCompleteness)
            return new EndpointResolution(endpoint, "ErrIdentityMismatch");

        if (snapshotDenial is not null)
            return new EndpointResolution(endpoint, snapshotDenial);

        if (!string.Equals(endpoint.Identity.Kind, AudioEndpointIdentityKind, StringComparison.Ordinal))
            return new EndpointResolution(endpoint, "ErrIdentityMismatch");
        if (string.Equals(endpoint.Source, "simulated", StringComparison.OrdinalIgnoreCase))
            return new EndpointResolution(endpoint, "ErrSimulationBlocked");
        if (string.IsNullOrWhiteSpace(endpoint.Source) ||
            !string.Equals(endpoint.Source, snapshot.Source, StringComparison.OrdinalIgnoreCase) ||
            endpoint.MeasuredAt != snapshot.MeasuredAt)
            return new EndpointResolution(endpoint, "ErrStaleData");
        if (endpoint.Issues is null ||
            endpoint.Issues.Any(issue => issue is null || issue.IsBlocking || issue.Severity == IssueSeverity.Error))
            return new EndpointResolution(endpoint, "ErrEnumerationIncomplete");
        if (endpoint.Kind != AudioEndpointKind.Playback)
            return new EndpointResolution(endpoint, "ErrUnsupportedAction");
        if (endpoint.EndpointState != AudioEndpointState.Active || endpoint.Status == DeviceStatus.Unavailable)
            return new EndpointResolution(endpoint, "ErrDeviceDisconnected");
        if (endpoint.Status == DeviceStatus.Stale)
            return new EndpointResolution(endpoint, "ErrStaleData");
        if (!endpoint.SupportsSessionMixer || endpoint.Status != DeviceStatus.Available)
            return new EndpointResolution(endpoint, "ErrUnsupportedAction");
        if (!AudioSessionEvidence.HasCompleteSessionEvidence(endpoint))
            return new EndpointResolution(endpoint, "ErrEnumerationIncomplete");
        if (string.IsNullOrWhiteSpace(endpoint.IdentityFingerprint))
            return new EndpointResolution(endpoint, "ErrIdentityIncomplete");
        if (endpoint.Sessions is null || endpoint.Sessions.Any(session => session is null))
            return new EndpointResolution(null, "ErrEnumerationIncomplete");
        if (!string.Equals(endpoint.IdentityFingerprint, $"{endpointId}|{endpoint.DisplayName}", StringComparison.Ordinal))
            return new EndpointResolution(endpoint, "ErrIdentityMismatch");
        if (!IsFresh(endpoint.MeasuredAt, now))
            return new EndpointResolution(endpoint, "ErrStaleData");

        return new EndpointResolution(endpoint, null);
    }

    private static string? EvaluateSnapshot(AudioSnapshot snapshot, DateTimeOffset now)
    {
        if (string.Equals(snapshot.Source, "simulated", StringComparison.OrdinalIgnoreCase))
            return "ErrSimulationBlocked";
        if (string.IsNullOrWhiteSpace(snapshot.Source) ||
            !string.Equals(snapshot.Source, KnownLiveSnapshotSource, StringComparison.OrdinalIgnoreCase) ||
            !IsFresh(snapshot.MeasuredAt, now))
            return "ErrStaleData";
        if (!snapshot.EnumerationComplete)
            return "ErrEnumerationIncomplete";
        if (snapshot.ServiceStatus != AudioServiceStatus.Running)
            return "ErrProviderUnavailable";
        if (snapshot.Issues is null ||
            snapshot.Issues.Any(issue => issue is null || issue.IsBlocking || issue.Severity == IssueSeverity.Error))
            return "ErrEnumerationIncomplete";
        return null;
    }

    private static IReadOnlyList<AudioSessionControlRow> BuildRows(
        AudioEndpointRecord? endpoint,
        string? endpointDenial)
    {
        if (endpoint?.Sessions is null || endpoint.Sessions.Any(session => session is null))
            return Array.Empty<AudioSessionControlRow>();

        var sessions = endpoint.Sessions;
        var instanceCounts = CountNonBlank(sessions.Select(session => session.SessionInstanceId));
        var fingerprintCounts = CountNonBlank(sessions.Select(session => session.IdentityFingerprint));
        var rows = new List<AudioSessionControlRow>(sessions.Count);
        foreach (var session in sessions)
        {
            var denial = endpointDenial ?? EvaluateSessionDenial(endpoint, session, instanceCounts, fingerprintCounts);
            var label = SessionLabel(session);
            rows.Add(new AudioSessionControlRow(
                endpoint.Identity.StableId,
                session.SessionInstanceId,
                session.IdentityFingerprint,
                label,
                label.Length == 0 ? (session.IsSystemSounds ? "AudioSessionSystem" : "AudioSessionApp") : null,
                session.Volume,
                session.Muted,
                session.State,
                StateKey(session.State),
                denial is null,
                denial));
        }
        return rows;
    }

    private static string? EvaluateSessionDenial(
        AudioEndpointRecord endpoint,
        AudioSessionRecord session,
        IReadOnlyDictionary<string, int> instanceCounts,
        IReadOnlyDictionary<string, int> fingerprintCounts)
    {
        if (string.IsNullOrWhiteSpace(session.SessionInstanceId) || session.ProcessId < 0)
            return "ErrIdentityIncomplete";

        var fingerprint = session.IdentityFingerprint;
        if (string.IsNullOrWhiteSpace(fingerprint))
            return "ErrIdentityIncomplete";

        var computed = AudioSessionIdentity.ComputeFingerprint(
            endpoint.Identity.StableId,
            session.SessionInstanceId,
            session.ProcessId);
        if (string.IsNullOrWhiteSpace(computed) ||
            !string.Equals(computed, fingerprint, StringComparison.Ordinal))
            return "ErrIdentityMismatch";

        if (instanceCounts.TryGetValue(session.SessionInstanceId, out var instanceCount) && instanceCount > 1)
            return "ErrAmbiguousIdentity";
        if (fingerprintCounts.TryGetValue(fingerprint, out var fingerprintCount) && fingerprintCount > 1)
            return "ErrAmbiguousIdentity";

        if (session.State == AudioSessionState.Expired)
            return "AudioSessionExpired";
        if (session.State is not (AudioSessionState.Active or AudioSessionState.Inactive))
            return "IssueAudioSessionUnavailable";

        if (!string.IsNullOrWhiteSpace(session.LimitationCode) ||
            session.Volume is not float volume ||
            !float.IsFinite(volume) ||
            volume is < 0f or > 1f ||
            session.Muted is null)
            return "IssueAudioSessionUnavailable";

        return null;
    }

    private static Dictionary<string, int> CountNonBlank(IEnumerable<string?> values)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value))
                continue;
            counts[value] = counts.TryGetValue(value, out var count) ? count + 1 : 1;
        }
        return counts;
    }

    private static string SessionLabel(AudioSessionRecord session)
    {
        if (!string.IsNullOrWhiteSpace(session.DisplayName))
            return session.DisplayName.Trim();
        if (!string.IsNullOrWhiteSpace(session.ProcessName))
            return session.ProcessName.Trim();
        return string.Empty;
    }

    private static string? StateKey(AudioSessionState state) => state switch
    {
        AudioSessionState.Inactive => "AudioSessionInactive",
        AudioSessionState.Expired => "AudioSessionExpired",
        AudioSessionState.Active => null,
        _ => "CommonUnknown",
    };

    private static bool IsFresh(DateTimeOffset sample, DateTimeOffset now) =>
        sample != default && sample <= now && now - sample <= FreshnessWindow;

    private static OperationOutcome OutcomeForDenial(string denialCode) => denialCode switch
    {
        "ErrStaleData" or "ErrIdentityMismatch" => OperationOutcome.StaleIdentity,
        "ErrSimulationBlocked" => OperationOutcome.SimulationBlocked,
        _ => OperationOutcome.Rejected,
    };

    private OperationResult Result(
        AudioSessionControlProposal proposal,
        OperationOutcome outcome,
        string messageCode,
        string? detail = null,
        bool systemMayHaveChanged = false) =>
        new(outcome, proposal.ActionCode, proposal.TargetId, _clock.GetUtcNow(), messageCode, detail)
        {
            SystemMayHaveChanged = systemMayHaveChanged,
        };

    private sealed record EndpointResolution(AudioEndpointRecord? Endpoint, string? DenialCode);
}
