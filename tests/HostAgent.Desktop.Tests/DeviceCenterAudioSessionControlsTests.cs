using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HostAgent.DeviceControlCenter.Models;
using HostAgent.Desktop;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class DeviceCenterAudioSessionControlsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Present_shows_distinct_session_rows_with_existing_labels_and_current_values()
    {
        var endpoint = Endpoint(sessions:
        [
            Session(sessionInstanceId: "music-1", displayName: "Music", processName: "music.exe", volume: 0.35f, muted: false),
            Session(sessionInstanceId: "music-2", displayName: "Music", processName: "music.exe", volume: 0.8f, muted: true, state: AudioSessionState.Inactive),
            Session(sessionInstanceId: "discord", displayName: null, processName: "Discord.exe", volume: 0.6f, muted: false),
            Session(sessionInstanceId: "system", displayName: null, processName: null, volume: 0.2f, muted: false, isSystemSounds: true),
            Session(sessionInstanceId: "app", displayName: " ", processName: " ", volume: 0.4f, muted: true, isSystemSounds: false),
        ]);
        var snapshot = Snapshot(endpoint);
        var actions = new FakeAudioActions();
        using var controls = CreateControls(actions);

        var presentation = controls.Present(snapshot, endpoint);

        Assert.True(presentation.IsEndpointEligible);
        Assert.Null(presentation.EndpointDenialCode);
        Assert.Equal("out-1", presentation.EndpointId);
        Assert.Equal(5, presentation.Sessions.Count);
        Assert.NotEqual(presentation.Sessions[0].SessionInstanceId, presentation.Sessions[1].SessionInstanceId);

        var first = presentation.Sessions[0];
        Assert.Equal("out-1", first.EndpointId);
        Assert.Equal("music-1", first.SessionInstanceId);
        Assert.Equal(AudioSessionIdentity.ComputeFingerprint("out-1", "music-1", 100), first.IdentityFingerprint);
        Assert.Equal("Music", first.DisplayLabel);
        Assert.Null(first.LabelKey);
        Assert.Equal<float>(0.35f, first.Volume!.Value);
        Assert.False(first.Muted!.Value);
        Assert.Equal(AudioSessionState.Active, first.State);
        Assert.Null(first.StateKey);
        Assert.True(first.IsEligible);
        Assert.Null(first.DenialCode);

        var second = presentation.Sessions[1];
        Assert.Equal("Music", second.DisplayLabel);
        Assert.Equal<float>(0.8f, second.Volume!.Value);
        Assert.True(second.Muted!.Value);
        Assert.Equal(AudioSessionState.Inactive, second.State);
        Assert.Equal("AudioSessionInactive", second.StateKey);
        Assert.True(second.IsEligible);

        Assert.Equal("Discord.exe", presentation.Sessions[2].DisplayLabel);
        Assert.Null(presentation.Sessions[2].LabelKey);
        Assert.Equal(string.Empty, presentation.Sessions[3].DisplayLabel);
        Assert.Equal("AudioSessionSystem", presentation.Sessions[3].LabelKey);
        Assert.Equal(string.Empty, presentation.Sessions[4].DisplayLabel);
        Assert.Equal("AudioSessionApp", presentation.Sessions[4].LabelKey);
        Assert.Empty(actions.VolumeCalls);
        Assert.Empty(actions.MuteCalls);
    }

    [Fact]
    public void Present_denies_expired_unknown_invalid_foreign_duplicate_and_incomplete_sessions()
    {
        AssertSessionDenied(Session(state: AudioSessionState.Expired), "AudioSessionExpired");
        AssertSessionDenied(Session(state: AudioSessionState.Unknown), "IssueAudioSessionUnavailable");
        AssertSessionDenied(Session(state: (AudioSessionState)99), "IssueAudioSessionUnavailable");
        AssertSessionDenied(Session(volume: null), "IssueAudioSessionUnavailable");
        AssertSessionDenied(Session(volume: float.NaN), "IssueAudioSessionUnavailable");
        AssertSessionDenied(Session(volume: 1.5f), "IssueAudioSessionUnavailable");
        AssertSessionDenied(Session(muted: null), "IssueAudioSessionUnavailable");
        AssertSessionDenied(Session() with { LimitationCode = "session_control_unavailable" }, "IssueAudioSessionUnavailable");
        AssertSessionDenied(Session(sessionInstanceId: " "), "ErrIdentityIncomplete");
        AssertSessionDenied(Session(processId: -1), "ErrIdentityIncomplete");
        AssertSessionDenied(Session(computeFingerprint: false, fingerprint: " "), "ErrIdentityIncomplete");
        AssertSessionDenied(Session(computeFingerprint: false, fingerprint: AudioSessionIdentity.ComputeFingerprint("out-1", "session-1", 200)), "ErrIdentityMismatch");
        AssertSessionDenied(Session(computeFingerprint: false, fingerprint: AudioSessionIdentity.ComputeFingerprint("out-2", "session-1", 100)), "ErrIdentityMismatch");

        var duplicateEndpoint = Endpoint(sessions:
        [
            Session(sessionInstanceId: "shared", processId: 100),
            Session(sessionInstanceId: "shared", processId: 200),
        ]);
        var duplicateSnapshot = Snapshot(duplicateEndpoint);
        var actions = new FakeAudioActions();
        using var controls = CreateControls(actions);

        var presentation = controls.Present(duplicateSnapshot, duplicateEndpoint);
        Assert.False(presentation.IsEndpointEligible);
        Assert.Equal("ErrEnumerationIncomplete", presentation.EndpointDenialCode);
        Assert.All(presentation.Sessions, row =>
        {
            Assert.False(row.IsEligible);
            Assert.Equal("ErrEnumerationIncomplete", row.DenialCode);
        });
        var duplicateProposal = controls.CreateVolumeProposal(duplicateSnapshot, duplicateEndpoint, "shared", 0.5f);
        Assert.Null(duplicateProposal.Proposal);
        Assert.Equal("ErrEnumerationIncomplete", duplicateProposal.DenialCode);
        Assert.Empty(actions.VolumeCalls);
        Assert.Empty(actions.MuteCalls);
    }
    [Fact]
    public void Present_denies_simulated_stale_future_default_blank_source_partial_and_unavailable_snapshots()
    {
        var endpoint = Endpoint();

        AssertPresentationDenied(null, endpoint, "ErrStaleData");
        AssertPresentationDenied(Snapshot(endpoint), null, "ErrStaleData");
        AssertPresentationDenied(Snapshot(endpoint) with { Source = " " }, endpoint, "ErrStaleData");
        AssertPresentationDenied(Snapshot(endpoint) with { Source = "unknown-audio" }, endpoint, "ErrStaleData");
        AssertPresentationDenied(Snapshot(endpoint) with { Source = "simulated" }, endpoint, "ErrSimulationBlocked");
        AssertPresentationDenied(Snapshot(endpoint) with { MeasuredAt = Now.AddSeconds(-31) }, endpoint, "ErrStaleData");
        AssertPresentationDenied(Snapshot(endpoint) with { MeasuredAt = Now.AddSeconds(1) }, endpoint, "ErrStaleData");
        AssertPresentationDenied(Snapshot(endpoint) with { MeasuredAt = default }, endpoint, "ErrStaleData");
        AssertPresentationDenied(Snapshot(endpoint) with { PlaybackEndpointsComplete = false }, endpoint, "ErrEnumerationIncomplete");
        AssertPresentationDenied(Snapshot(endpoint) with { CaptureEndpointsComplete = false }, endpoint, "ErrEnumerationIncomplete");
        AssertPresentationDenied(Snapshot(endpoint) with { ServiceStatus = AudioServiceStatus.Stopped }, endpoint, "ErrProviderUnavailable");
        AssertPresentationDenied(Snapshot(endpoint) with { ServiceStatus = AudioServiceStatus.Unknown }, endpoint, "ErrProviderUnavailable");
        AssertPresentationDenied(Snapshot(endpoint) with { ServiceStatus = AudioServiceStatus.AccessDenied }, endpoint, "ErrProviderUnavailable");
        AssertPresentationDenied(
            Snapshot(endpoint) with { Issues = [new DeviceIssue("IssueProviderFailed", IssueSeverity.Error, null, true)] },
            endpoint,
            "ErrEnumerationIncomplete");
    }

    [Fact]
    public void Present_denies_foreign_duplicate_or_unsupported_endpoint_selection()
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);

        AssertPresentationDenied(snapshot, endpoint with { Identity = new DeviceIdentity("audio-endpoint", "out-2") }, "ErrIdentityMismatch");
        AssertPresentationDenied(snapshot, endpoint with { Identity = new DeviceIdentity("audio-endpoint", " ") }, "ErrIdentityIncomplete");
        AssertPresentationDenied(snapshot, endpoint with { Identity = new DeviceIdentity("foreign-endpoint", "out-1") }, "ErrIdentityMismatch");
        AssertPresentationDenied(snapshot, endpoint with { Source = "foreign-source" }, "ErrIdentityMismatch");
        AssertPresentationDenied(snapshot, endpoint with { IdentityFingerprint = "foreign" }, "ErrIdentityMismatch");
        AssertPresentationDenied(snapshot, endpoint with { MeasuredAt = Now.AddSeconds(-1) }, "ErrIdentityMismatch");
        AssertPresentationDenied(snapshot, endpoint with { Kind = AudioEndpointKind.Capture }, "ErrIdentityMismatch");
        AssertPresentationDenied(snapshot, endpoint with { SupportsSessionMixer = false }, "ErrIdentityMismatch");
        AssertPresentationDenied(snapshot, endpoint with { Status = DeviceStatus.Partial }, "ErrIdentityMismatch");

        var captureEndpoint = Endpoint(kind: AudioEndpointKind.Capture, supportsSessionMixer: false, sessions: []);
        AssertPresentationDenied(Snapshot(captureEndpoint), captureEndpoint, "ErrUnsupportedAction");

        var disabledEndpoint = Endpoint(endpointState: AudioEndpointState.Disabled);
        AssertPresentationDenied(Snapshot(disabledEndpoint), disabledEndpoint, "ErrDeviceDisconnected");

        var unavailableEndpoint = Endpoint(status: DeviceStatus.Unavailable);
        AssertPresentationDenied(Snapshot(unavailableEndpoint), unavailableEndpoint, "ErrDeviceDisconnected");

        var staleEndpoint = Endpoint(status: DeviceStatus.Stale);
        AssertPresentationDenied(Snapshot(staleEndpoint), staleEndpoint, "ErrStaleData");

        var partialEndpoint = Endpoint(status: DeviceStatus.Partial);
        AssertPresentationDenied(Snapshot(partialEndpoint), partialEndpoint, "ErrUnsupportedAction");

        var noMixerEndpoint = Endpoint(supportsSessionMixer: false);
        AssertPresentationDenied(Snapshot(noMixerEndpoint), noMixerEndpoint, "ErrUnsupportedAction");

        var noFingerprintEndpoint = Endpoint(fingerprint: " ");
        AssertPresentationDenied(Snapshot(noFingerprintEndpoint), noFingerprintEndpoint, "ErrIdentityIncomplete");

        var staleMeasuredEndpoint = Endpoint(measuredAt: Now.AddSeconds(-31));
        AssertPresentationDenied(Snapshot(staleMeasuredEndpoint), staleMeasuredEndpoint, "ErrStaleData");

        var futureMeasuredEndpoint = Endpoint(measuredAt: Now.AddSeconds(1));
        AssertPresentationDenied(Snapshot(futureMeasuredEndpoint), futureMeasuredEndpoint, "ErrStaleData");

        var inconsistentMeasuredEndpoint = Endpoint(measuredAt: Now.AddSeconds(-5));
        AssertPresentationDenied(Snapshot(inconsistentMeasuredEndpoint), inconsistentMeasuredEndpoint, "ErrStaleData");

        var simulatedEndpoint = Endpoint(source: "simulated");
        AssertPresentationDenied(Snapshot(simulatedEndpoint), simulatedEndpoint, "ErrSimulationBlocked");

        var foreignSourceEndpoint = Endpoint(source: "foreign-source");
        AssertPresentationDenied(Snapshot(foreignSourceEndpoint), foreignSourceEndpoint, "ErrStaleData");

        var foreignKindEndpoint = Endpoint(identityKind: "foreign-endpoint");
        AssertPresentationDenied(Snapshot(foreignKindEndpoint), foreignKindEndpoint, "ErrIdentityMismatch");

        var blockedEndpoint = Endpoint(issues: [new DeviceIssue("IssueProviderFailed", IssueSeverity.Error, null, true)]);
        AssertPresentationDenied(Snapshot(blockedEndpoint), blockedEndpoint, "ErrEnumerationIncomplete");

        var duplicateSnapshot = Snapshot(endpoints: [endpoint, Endpoint(displayName: "Duplicate")]);
        AssertPresentationDenied(duplicateSnapshot, endpoint, "ErrAmbiguousIdentity");
    }

    [Fact]
    public void CreateVolumeProposal_binds_exact_selection_session_fingerprint_and_confirmation_key()
    {
        var session = Session(sessionInstanceId: "session-1", displayName: "Music", processName: "music.exe", volume: 0.5f, muted: false);
        var endpoint = Endpoint(sessions: [session]);
        var snapshot = Snapshot(endpoint);
        var actions = new FakeAudioActions();
        using var controls = CreateControls(actions);

        var proposalResult = controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.75f);

        Assert.True(proposalResult.IsSuccess);
        Assert.Null(proposalResult.DenialCode);
        var proposal = Assert.IsType<AudioSessionControlProposal>(proposalResult.Proposal);
        Assert.Equal(AudioSessionControlKind.Volume, proposal.Kind);
        Assert.Equal("out-1", proposal.EndpointId);
        Assert.Equal("out-1|Speakers", proposal.EndpointFingerprint);
        Assert.Equal(Now, proposal.EndpointMeasuredAt);
        Assert.Equal("session-1", proposal.SessionInstanceId);
        Assert.Equal(AudioSessionIdentity.ComputeFingerprint("out-1", "session-1", 100), proposal.SessionFingerprint);
        Assert.Equal(Now, proposal.SnapshotMeasuredAt);
        Assert.Equal<float>(0.5f, proposal.ExpectedVolume!.Value);
        Assert.False(proposal.ExpectedMuted!.Value);
        Assert.Equal<float>(0.75f, proposal.RequestedVolume!.Value);
        Assert.Null(proposal.RequestedMuted);
        Assert.Equal(DeviceCenterAudioSessionControls.VolumeActionCode, proposal.ActionCode);
        Assert.Equal("out-1#session-1", proposal.TargetId);
        Assert.Equal("AudioSessionConfirmVolume", proposal.ConfirmationKey);
        Assert.Equal("Music", proposal.DisplayLabel);
        Assert.Null(proposal.DisplayLabelKey);
        Assert.Empty(actions.VolumeCalls);
        Assert.Empty(actions.MuteCalls);
    }

    [Fact]
    public void CreateMuteProposal_uses_existing_mute_and_unmute_confirmation_keys()
    {
        var endpoint = Endpoint(sessions: [Session(muted: false)]);
        var snapshot = Snapshot(endpoint);
        using var controls = CreateControls(new FakeAudioActions());

        var muteProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateMuteProposal(snapshot, endpoint, "session-1", true).Proposal);
        Assert.Equal(AudioSessionControlKind.Mute, muteProposal.Kind);
        Assert.Null(muteProposal.RequestedVolume);
        Assert.True(muteProposal.RequestedMuted!.Value);
        Assert.Equal<float>(0.5f, muteProposal.ExpectedVolume!.Value);
        Assert.False(muteProposal.ExpectedMuted!.Value);
        Assert.Equal(DeviceCenterAudioSessionControls.MuteActionCode, muteProposal.ActionCode);
        Assert.Equal("out-1#session-1", muteProposal.TargetId);
        Assert.Equal("AudioSessionConfirmMute", muteProposal.ConfirmationKey);

        var unmuteProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateMuteProposal(snapshot, endpoint, "session-1", false).Proposal);
        Assert.Equal(AudioSessionControlKind.Mute, unmuteProposal.Kind);
        Assert.False(unmuteProposal.RequestedMuted!.Value);
        Assert.Equal(DeviceCenterAudioSessionControls.MuteActionCode, unmuteProposal.ActionCode);
        Assert.Equal("AudioSessionConfirmUnmute", unmuteProposal.ConfirmationKey);
    }

    [Fact]
    public void CreateProposal_uses_existing_system_and_application_label_keys_when_labels_are_absent()
    {
        var endpoint = Endpoint(sessions:
        [
            Session(sessionInstanceId: "system", displayName: null, processName: null, isSystemSounds: true),
            Session(sessionInstanceId: "app", displayName: " ", processName: " ", isSystemSounds: false),
        ]);
        var snapshot = Snapshot(endpoint);
        using var controls = CreateControls(new FakeAudioActions());

        var systemProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateMuteProposal(snapshot, endpoint, "system", true).Proposal);
        var appProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "app", 0.25f).Proposal);

        Assert.Equal(string.Empty, systemProposal.DisplayLabel);
        Assert.Equal("AudioSessionSystem", systemProposal.DisplayLabelKey);
        Assert.Equal(string.Empty, appProposal.DisplayLabel);
        Assert.Equal("AudioSessionApp", appProposal.DisplayLabelKey);
    }
    [Fact]
    public void CreateVolumeProposal_denies_invalid_values_missing_session_and_ineligible_snapshot()
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);
        var actions = new FakeAudioActions();
        using var controls = CreateControls(actions);

        foreach (var invalidVolume in new[] { -0.01f, 1.01f, float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            var deniedVolume = controls.CreateVolumeProposal(snapshot, endpoint, "session-1", invalidVolume);
            Assert.Null(deniedVolume.Proposal);
            Assert.Equal("ErrInvalidValue", deniedVolume.DenialCode);
        }

        var missingSession = controls.CreateVolumeProposal(snapshot, endpoint, "missing", 0.5f);
        Assert.Null(missingSession.Proposal);
        Assert.Equal("ErrIdentityMismatch", missingSession.DenialCode);

        var missingSnapshot = controls.CreateVolumeProposal(null, endpoint, "session-1", 0.5f);
        Assert.Null(missingSnapshot.Proposal);
        Assert.Equal("ErrStaleData", missingSnapshot.DenialCode);

        var partialSnapshot = controls.CreateVolumeProposal(
            snapshot with { PlaybackEndpointsComplete = false }, endpoint, "session-1", 0.5f);
        Assert.Null(partialSnapshot.Proposal);
        Assert.Equal("ErrEnumerationIncomplete", partialSnapshot.DenialCode);

        var foreignSelection = controls.CreateVolumeProposal(
            snapshot, endpoint with { IdentityFingerprint = "foreign" }, "session-1", 0.5f);
        Assert.Null(foreignSelection.Proposal);
        Assert.Equal("ErrIdentityMismatch", foreignSelection.DenialCode);

        var unsupportedEndpoint = Endpoint(supportsSessionMixer: false);
        var unsupported = controls.CreateVolumeProposal(
            Snapshot(unsupportedEndpoint), unsupportedEndpoint, "session-1", 0.5f);
        Assert.Null(unsupported.Proposal);
        Assert.Equal("ErrUnsupportedAction", unsupported.DenialCode);

        Assert.Empty(actions.VolumeCalls);
        Assert.Empty(actions.MuteCalls);
    }

    [Fact]
    public void CreateProposal_denies_expired_unknown_invalid_foreign_or_incomplete_sessions()
    {
        AssertSessionDenied(Session(state: AudioSessionState.Expired), "AudioSessionExpired");
        AssertSessionDenied(Session(state: AudioSessionState.Unknown), "IssueAudioSessionUnavailable");
        AssertSessionDenied(Session(volume: null), "IssueAudioSessionUnavailable");
        AssertSessionDenied(Session(volume: float.NaN), "IssueAudioSessionUnavailable");
        AssertSessionDenied(Session(volume: -0.1f), "IssueAudioSessionUnavailable");
        AssertSessionDenied(Session(muted: null), "IssueAudioSessionUnavailable");
        AssertSessionDenied(Session(computeFingerprint: false, fingerprint: " "), "ErrIdentityIncomplete");
        AssertSessionDenied(Session(computeFingerprint: false, fingerprint: AudioSessionIdentity.ComputeFingerprint("out-2", "session-1", 100)), "ErrIdentityMismatch");
    }

    [Fact]
    public async Task Dispatch_requires_explicit_confirmation_before_calling_typed_delegate()
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);
        var actions = new FakeAudioActions();
        using var controls = CreateControls(actions);
        var proposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.25f).Proposal);

        var unconfirmed = await controls.DispatchAsync(
            proposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: false, CancellationToken.None);

        Assert.Equal(OperationOutcome.ConfirmationRequired, unconfirmed.Outcome);
        Assert.Equal("ErrConfirmationRequired", unconfirmed.MessageCode);
        Assert.Equal(proposal.ActionCode, unconfirmed.ActionCode);
        Assert.Equal(proposal.TargetId, unconfirmed.TargetId);
        Assert.Equal(Now, unconfirmed.Timestamp);
        Assert.False(unconfirmed.SystemMayHaveChanged);
        Assert.Empty(actions.VolumeCalls);
        Assert.Empty(actions.MuteCalls);

        var accepted = await controls.DispatchAsync(
            proposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);

        Assert.Equal(OperationOutcome.Accepted, accepted.Outcome);
        Assert.Equal(proposal.ActionCode, accepted.ActionCode);
        Assert.Equal(proposal.TargetId, accepted.TargetId);
        var call = Assert.Single(actions.VolumeCalls);
        Assert.Equal("out-1", call.EndpointId);
        Assert.Equal("session-1", call.SessionInstanceId);
        Assert.Equal(proposal.SessionFingerprint, call.ExpectedFingerprint);
        Assert.Equal<float>(0.25f, call.Volume);
        Assert.False(call.CancellationToken.IsCancellationRequested);
        Assert.Empty(actions.MuteCalls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(30)]
    public async Task Dispatch_accepts_monotonic_zero_and_fresh_elapsed_evidence(int elapsedSeconds)
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);
        var clock = new FixedClock(Now);
        var actions = new FakeAudioActions();
        using var controls = CreateControls(actions, clock);
        var proposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.25f).Proposal);
        Assert.Equal(0L, proposal.ProposalTimestamp);
        clock.UtcNow = Now.AddSeconds(elapsedSeconds);
        clock.Elapsed = TimeSpan.FromSeconds(elapsedSeconds);
        var result = await controls.DispatchAsync(proposal, snapshot, endpoint, "session-1", true, default);
        Assert.Equal(OperationOutcome.Accepted, result.Outcome);
        Assert.Single(actions.VolumeCalls);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(31)]
    public async Task Dispatch_rejects_negative_or_expired_monotonic_elapsed_even_when_utc_looks_fresh(int elapsedSeconds)
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);
        var clock = new FixedClock(Now);
        var result = await DispatchDeniedAsync(snapshot, endpoint, snapshot, endpoint, clock,
            () => clock.Elapsed = TimeSpan.FromSeconds(elapsedSeconds));
        Assert.Equal(OperationOutcome.StaleIdentity, result.Outcome);
        Assert.Equal("ErrStaleData", result.MessageCode);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(31)]
    public async Task Dispatch_rejects_utc_rollback_inside_or_after_monotonic_window_even_if_snapshot_is_fresh(int elapsedSeconds)
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);
        var clock = new FixedClock(Now.AddSeconds(10));
        var result = await DispatchDeniedAsync(snapshot, endpoint, snapshot, endpoint, clock, () =>
        {
            clock.UtcNow = Now.AddSeconds(5);
            clock.Elapsed = TimeSpan.FromSeconds(elapsedSeconds);
        });
        Assert.Equal(OperationOutcome.StaleIdentity, result.Outcome);
        Assert.Equal("ErrStaleData", result.MessageCode);
    }

    [Fact]
    public async Task Observed_utc_rollback_cannot_revive_outstanding_proposal_after_clock_recovers()
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);
        var clock = new FixedClock(Now);
        var actions = new FakeAudioActions();
        using var controls = CreateControls(actions, clock);
        var proposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.25f).Proposal);
        clock.UtcNow = Now.AddSeconds(10);
        clock.Elapsed = TimeSpan.FromSeconds(10);
        Assert.True(controls.Present(snapshot, endpoint).IsEndpointEligible);
        clock.UtcNow = Now.AddSeconds(5);
        clock.Elapsed = TimeSpan.FromSeconds(11);
        var presentation = controls.Present(snapshot, endpoint);
        Assert.False(presentation.IsEndpointEligible);
        Assert.Equal("ErrStaleData", presentation.EndpointDenialCode);
        Assert.All(presentation.Sessions, row => Assert.False(row.IsEligible));
        clock.UtcNow = Now.AddSeconds(10);
        clock.Elapsed = TimeSpan.FromSeconds(12);
        var result = await controls.DispatchAsync(proposal, snapshot, endpoint, "session-1", true, default);
        Assert.Equal(OperationOutcome.StaleIdentity, result.Outcome);
        Assert.Equal("ErrStaleData", result.MessageCode);
        Assert.Empty(actions.VolumeCalls);
        Assert.False(result.SystemMayHaveChanged);
    }

    [Fact]
    public async Task Final_dispatch_check_rejects_utc_rollback_after_revalidation()
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);
        var clock = new FixedClock(Now);
        var result = await DispatchDeniedAsync(snapshot, endpoint, snapshot, endpoint, clock, () =>
        {
            clock.Elapsed = TimeSpan.FromSeconds(11);
            clock.UtcReads.Enqueue(Now.AddSeconds(10));
            clock.UtcReads.Enqueue(Now.AddSeconds(5));
        });
        Assert.Equal(OperationOutcome.StaleIdentity, result.Outcome);
        Assert.Equal("ErrStaleData", result.MessageCode);
    }

    [Fact]
    public async Task Final_dispatch_check_rejects_monotonic_expiry_after_revalidation()
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);
        var clock = new FixedClock(Now);
        var result = await DispatchDeniedAsync(snapshot, endpoint, snapshot, endpoint, clock, () =>
        {
            clock.TimestampReads.Enqueue(TimeSpan.FromSeconds(20).Ticks);
            clock.TimestampReads.Enqueue(TimeSpan.FromSeconds(31).Ticks);
        });
        Assert.Equal(OperationOutcome.StaleIdentity, result.Outcome);
        Assert.Equal("ErrStaleData", result.MessageCode);
    }

    [Fact]
    public async Task Dispatch_revalidates_current_snapshot_clock_and_selection_before_delegate()
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);

        var changedSnapshot = await DispatchDeniedAsync(
            snapshot, endpoint, snapshot with { MeasuredAt = Now.AddSeconds(1) }, endpoint);
        Assert.Equal(OperationOutcome.StaleIdentity, changedSnapshot.Outcome);
        Assert.Equal("ErrStaleData", changedSnapshot.MessageCode);

        var staleClock = new FixedClock(Now);
        var staleByClock = await DispatchDeniedAsync(
            snapshot, endpoint, snapshot, endpoint, staleClock, () => staleClock.UtcNow = Now.AddSeconds(31));
        Assert.Equal(OperationOutcome.StaleIdentity, staleByClock.Outcome);
        Assert.Equal("ErrStaleData", staleByClock.MessageCode);

        var simulatedSnapshot = await DispatchDeniedAsync(
            snapshot, endpoint, snapshot with { Source = "simulated" }, endpoint);
        Assert.Equal(OperationOutcome.SimulationBlocked, simulatedSnapshot.Outcome);
        Assert.Equal("ErrSimulationBlocked", simulatedSnapshot.MessageCode);

        var foreignSelection = await DispatchDeniedAsync(
            snapshot, endpoint, snapshot, endpoint with { IdentityFingerprint = "foreign" });
        Assert.Equal(OperationOutcome.StaleIdentity, foreignSelection.Outcome);
        Assert.Equal("ErrIdentityMismatch", foreignSelection.MessageCode);

        var missingSnapshot = await DispatchDeniedAsync(snapshot, endpoint, null, endpoint);
        Assert.Equal(OperationOutcome.StaleIdentity, missingSnapshot.Outcome);
        Assert.Equal("ErrStaleData", missingSnapshot.MessageCode);

        var missingSelection = await DispatchDeniedAsync(snapshot, endpoint, snapshot, null);
        Assert.Equal(OperationOutcome.StaleIdentity, missingSelection.Outcome);
        Assert.Equal("ErrStaleData", missingSelection.MessageCode);
    }

    [Fact]
    public async Task Dispatch_revalidates_changed_session_state_and_values_before_delegate()
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);

        async Task<OperationResult> DispatchWithCurrentAsync(
            AudioEndpointRecord currentEndpoint, OperationOutcome expectedOutcome, string expectedCode)
        {
            var actions = new FakeAudioActions();
            using var controls = CreateControls(actions);
            var proposal = Assert.IsType<AudioSessionControlProposal>(
                controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.25f).Proposal);
            var currentSnapshot = Snapshot(currentEndpoint);
            var result = await controls.DispatchAsync(
                proposal, currentSnapshot, currentEndpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
            Assert.Equal(expectedOutcome, result.Outcome);
            Assert.Equal(expectedCode, result.MessageCode);
            Assert.Equal(proposal.ActionCode, result.ActionCode);
            Assert.Equal(proposal.TargetId, result.TargetId);
            Assert.False(result.SystemMayHaveChanged);
            Assert.Empty(actions.VolumeCalls);
            Assert.Empty(actions.MuteCalls);
            return result;
        }

        await DispatchWithCurrentAsync(
            Endpoint(sessions: [Session(volume: 0.9f)]), OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        await DispatchWithCurrentAsync(
            Endpoint(sessions: [Session(muted: true)]), OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        await DispatchWithCurrentAsync(
            Endpoint(sessions: [Session(computeFingerprint: false, fingerprint: AudioSessionIdentity.ComputeFingerprint("out-2", "session-1", 100))]),
            OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        await DispatchWithCurrentAsync(
            Endpoint(sessions: [Session(processId: 200)]), OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        await DispatchWithCurrentAsync(
            Endpoint(sessions: [Session(state: AudioSessionState.Inactive)]), OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        await DispatchWithCurrentAsync(
            Endpoint(sessions: [Session(state: AudioSessionState.Expired)]), OperationOutcome.Rejected, "AudioSessionExpired");
        await DispatchWithCurrentAsync(
            Endpoint(sessions: [Session(state: AudioSessionState.Unknown)]), OperationOutcome.Rejected, "ErrEnumerationIncomplete");
        await DispatchWithCurrentAsync(
            Endpoint(sessions: [Session(volume: null)]), OperationOutcome.Rejected, "IssueAudioSessionUnavailable");
        await DispatchWithCurrentAsync(
            Endpoint(sessions: []), OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        await DispatchWithCurrentAsync(
            Endpoint(sessions:
            [
                Session(sessionInstanceId: "session-1", processId: 100),
                Session(sessionInstanceId: "session-1", processId: 200),
            ]),
            OperationOutcome.Rejected, "ErrEnumerationIncomplete");
    }

    [Theory]
    [InlineData(AudioSessionEnumerationCompleteness.Partial)]
    [InlineData(AudioSessionEnumerationCompleteness.NotAttempted)]
    public async Task Dispatch_rejects_incomplete_session_enumeration_before_delegate(
        AudioSessionEnumerationCompleteness completeness)
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);
        var actions = new FakeAudioActions();
        using var controls = CreateControls(actions);
        var proposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.25f).Proposal);

        var incompleteEndpoint = endpoint with { SessionEnumerationCompleteness = completeness };
        var result = await controls.DispatchAsync(
            proposal, Snapshot(incompleteEndpoint), incompleteEndpoint,
            selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);

        Assert.Equal(OperationOutcome.Rejected, result.Outcome);
        Assert.Equal("ErrEnumerationIncomplete", result.MessageCode);
        Assert.False(result.SystemMayHaveChanged);
        Assert.Empty(actions.VolumeCalls);
        Assert.Empty(actions.MuteCalls);
    }

    [Fact]
    public async Task Dispatch_rejects_selected_completeness_that_differs_from_current_snapshot()
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);
        var actions = new FakeAudioActions();
        using var controls = CreateControls(actions);
        var proposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.25f).Proposal);

        var staleSelection = endpoint with { SessionEnumerationCompleteness = AudioSessionEnumerationCompleteness.Partial };
        var result = await controls.DispatchAsync(
            proposal, snapshot, staleSelection,
            selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);

        Assert.Equal(OperationOutcome.StaleIdentity, result.Outcome);
        Assert.Equal("ErrIdentityMismatch", result.MessageCode);
        Assert.False(result.SystemMayHaveChanged);
        Assert.Empty(actions.VolumeCalls);
        Assert.Empty(actions.MuteCalls);
    }

    [Fact]
    public async Task Dispatch_calls_only_matching_typed_delegate_once_with_exact_binding()
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);
        var actions = new FakeAudioActions();
        using var controls = CreateControls(actions);

        var volumeProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.25f).Proposal);
        var volumeResult = await controls.DispatchAsync(
            volumeProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Equal(OperationOutcome.Accepted, volumeResult.Outcome);
        Assert.Equal(DeviceCenterAudioSessionControls.VolumeActionCode, volumeResult.ActionCode);
        Assert.Equal("out-1#session-1", volumeResult.TargetId);

        var volumeCall = Assert.Single(actions.VolumeCalls);
        Assert.Equal("out-1", volumeCall.EndpointId);
        Assert.Equal("session-1", volumeCall.SessionInstanceId);
        Assert.Equal(volumeProposal.SessionFingerprint, volumeCall.ExpectedFingerprint);
        Assert.Equal<float>(0.25f, volumeCall.Volume);
        Assert.False(volumeCall.CancellationToken.IsCancellationRequested);
        Assert.Empty(actions.MuteCalls);

        var muteProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateMuteProposal(snapshot, endpoint, "session-1", true).Proposal);
        var muteResult = await controls.DispatchAsync(
            muteProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Equal(OperationOutcome.Accepted, muteResult.Outcome);
        Assert.Equal(DeviceCenterAudioSessionControls.MuteActionCode, muteResult.ActionCode);
        Assert.Equal("out-1#session-1", muteResult.TargetId);

        var muteCall = Assert.Single(actions.MuteCalls);
        Assert.Equal("out-1", muteCall.EndpointId);
        Assert.Equal("session-1", muteCall.SessionInstanceId);
        Assert.Equal(muteProposal.SessionFingerprint, muteCall.ExpectedFingerprint);
        Assert.True(muteCall.Muted);
        Assert.False(muteCall.CancellationToken.IsCancellationRequested);
        Assert.Single(actions.VolumeCalls);
    }

    [Fact]
    public async Task Dispatch_preserves_accepted_rejected_and_uncertain_results_without_rewriting()
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);
        var actions = new FakeAudioActions();
        using var controls = CreateControls(actions);

        var accepted = new OperationResult(
            OperationOutcome.Accepted,
            DeviceCenterAudioSessionControls.VolumeActionCode,
            "out-1#session-1",
            Now,
            "OpInProgress",
            "accepted",
            null)
        {
            SystemMayHaveChanged = true,
        };
        actions.VolumeHandler = (_, _, _, _, _) => Task.FromResult(accepted);
        var acceptedProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.25f).Proposal);
        var acceptedResult = await controls.DispatchAsync(
            acceptedProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Same(accepted, acceptedResult);

        var rejected = new OperationResult(
            OperationOutcome.Rejected,
            DeviceCenterAudioSessionControls.VolumeActionCode,
            "out-1#session-1",
            Now,
            "ErrDeviceDisconnected");
        actions.VolumeHandler = (_, _, _, _, _) => Task.FromResult(rejected);
        var rejectedProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.5f).Proposal);
        var rejectedResult = await controls.DispatchAsync(
            rejectedProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Same(rejected, rejectedResult);

        var uncertain = new OperationResult(
            OperationOutcome.ReadbackFailed,
            DeviceCenterAudioSessionControls.VolumeActionCode,
            "out-1#session-1",
            Now,
            "ErrReadbackUnverified",
            "uncertain",
            "unverified")
        {
            SystemMayHaveChanged = true,
        };
        actions.VolumeHandler = (_, _, _, _, _) => Task.FromResult(uncertain);
        var uncertainProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.75f).Proposal);
        var uncertainResult = await controls.DispatchAsync(
            uncertainProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Same(uncertain, uncertainResult);
        Assert.Equal(3, actions.VolumeCalls.Count);
    }

    [Fact]
    public async Task Dispatch_preserves_exact_confirmed_readback_for_volume_and_mute()
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);
        var actions = new FakeAudioActions();
        using var controls = CreateControls(actions);

        var volumeProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.75f).Proposal);
        var volumeConfirmed = new OperationResult(
            OperationOutcome.Confirmed,
            volumeProposal.ActionCode,
            volumeProposal.TargetId,
            Now,
            ReadbackSummary: "0.750");
        actions.VolumeHandler = (_, _, _, _, _) => Task.FromResult(volumeConfirmed);
        var volumeResult = await controls.DispatchAsync(
            volumeProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Same(volumeConfirmed, volumeResult);

        var muteProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateMuteProposal(snapshot, endpoint, "session-1", true).Proposal);
        var muteConfirmed = new OperationResult(
            OperationOutcome.Confirmed,
            muteProposal.ActionCode,
            muteProposal.TargetId,
            Now,
            ReadbackSummary: "True");
        actions.MuteHandler = (_, _, _, _, _) => Task.FromResult(muteConfirmed);
        var muteResult = await controls.DispatchAsync(
            muteProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Same(muteConfirmed, muteResult);
    }

    [Fact]
    public async Task Dispatch_reports_mismatched_missing_or_wrong_target_confirmed_readback_as_unverified()
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);
        var actions = new FakeAudioActions();
        using var controls = CreateControls(actions);

        var mismatchProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.75f).Proposal);
        var mismatchConfirmed = new OperationResult(
            OperationOutcome.Confirmed,
            mismatchProposal.ActionCode,
            mismatchProposal.TargetId,
            Now.AddSeconds(2),
            ReadbackSummary: "0.50");
        actions.VolumeHandler = (_, _, _, _, _) => Task.FromResult(mismatchConfirmed);
        var mismatch = await controls.DispatchAsync(
            mismatchProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Equal(OperationOutcome.ReadbackFailed, mismatch.Outcome);
        Assert.Equal(mismatchProposal.ActionCode, mismatch.ActionCode);
        Assert.Equal(mismatchProposal.TargetId, mismatch.TargetId);
        Assert.Equal(mismatchConfirmed.Timestamp, mismatch.Timestamp);
        Assert.Equal("ErrReadbackUnverified", mismatch.MessageCode);
        Assert.Equal("operation_result_mismatch", mismatch.Detail);
        Assert.Equal("unverified", mismatch.ReadbackSummary);
        Assert.True(mismatch.SystemMayHaveChanged);
        Assert.NotSame(mismatchConfirmed, mismatch);

        var wrongTargetProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.75f).Proposal);
        var wrongTarget = new OperationResult(
            OperationOutcome.Confirmed,
            wrongTargetProposal.ActionCode,
            "out-1#session-other",
            Now,
            ReadbackSummary: "0.75");
        actions.VolumeHandler = (_, _, _, _, _) => Task.FromResult(wrongTarget);
        var wrongTargetResult = await controls.DispatchAsync(
            wrongTargetProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Equal(OperationOutcome.ReadbackFailed, wrongTargetResult.Outcome);
        Assert.Equal("operation_result_mismatch", wrongTargetResult.Detail);

        var missingProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.75f).Proposal);
        actions.VolumeHandler = (_, _, _, _, _) => Task.FromResult<OperationResult>(null!);
        var missing = await controls.DispatchAsync(
            missingProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Equal(OperationOutcome.ReadbackFailed, missing.Outcome);
        Assert.Equal(missingProposal.ActionCode, missing.ActionCode);
        Assert.Equal(missingProposal.TargetId, missing.TargetId);
        Assert.Equal(Now, missing.Timestamp);
        Assert.Equal("ErrReadbackUnverified", missing.MessageCode);
        Assert.Equal("operation_result_missing", missing.Detail);
        Assert.Equal("unverified", missing.ReadbackSummary);
        Assert.True(missing.SystemMayHaveChanged);

        var muteProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateMuteProposal(snapshot, endpoint, "session-1", true).Proposal);
        var muteMismatch = new OperationResult(
            OperationOutcome.Confirmed,
            muteProposal.ActionCode,
            muteProposal.TargetId,
            Now,
            ReadbackSummary: "False");
        actions.MuteHandler = (_, _, _, _, _) => Task.FromResult(muteMismatch);
        var muteResult = await controls.DispatchAsync(
            muteProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Equal(OperationOutcome.ReadbackFailed, muteResult.Outcome);
        Assert.Equal("operation_result_mismatch", muteResult.Detail);
        Assert.True(muteResult.SystemMayHaveChanged);
    }
    [Fact]
    public async Task Dispatch_handles_delegate_exception_and_cancellation_as_uncertain_without_retry()
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);
        var actions = new FakeAudioActions();
        using var controls = CreateControls(actions);

        var exceptionProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.25f).Proposal);
        actions.VolumeHandler = (_, _, _, _, _) =>
            Task.FromException<OperationResult>(new InvalidOperationException("synthetic"));
        var exceptionResult = await controls.DispatchAsync(
            exceptionProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Equal(OperationOutcome.Failed, exceptionResult.Outcome);
        Assert.Equal(exceptionProposal.ActionCode, exceptionResult.ActionCode);
        Assert.Equal(exceptionProposal.TargetId, exceptionResult.TargetId);
        Assert.Equal("ErrApiFailure", exceptionResult.MessageCode);
        Assert.Equal(nameof(InvalidOperationException), exceptionResult.Detail);
        Assert.True(exceptionResult.SystemMayHaveChanged);
        Assert.Single(actions.VolumeCalls);

        var replay = await controls.DispatchAsync(
            exceptionProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Equal(OperationOutcome.StaleIdentity, replay.Outcome);
        Assert.Equal("ErrIdentityMismatch", replay.MessageCode);
        Assert.Single(actions.VolumeCalls);

        var cancelledProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.5f).Proposal);
        actions.VolumeHandler = (_, _, _, _, _) =>
            Task.FromException<OperationResult>(new OperationCanceledException());
        var cancelledResult = await controls.DispatchAsync(
            cancelledProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Equal(OperationOutcome.Cancelled, cancelledResult.Outcome);
        Assert.Equal("OpCancelled", cancelledResult.MessageCode);
        Assert.Equal("write_cancelled_uncertain", cancelledResult.Detail);
        Assert.True(cancelledResult.SystemMayHaveChanged);
        Assert.Equal(2, actions.VolumeCalls.Count);

        var preCancelledProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.75f).Proposal);
        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        var preCancelledResult = await controls.DispatchAsync(
            preCancelledProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, preCancelled.Token);
        Assert.Equal(OperationOutcome.Cancelled, preCancelledResult.Outcome);
        Assert.Equal("OpCancelled", preCancelledResult.MessageCode);
        Assert.Null(preCancelledResult.Detail);
        Assert.False(preCancelledResult.SystemMayHaveChanged);
        Assert.Equal(2, actions.VolumeCalls.Count);
    }

    [Fact]
    public async Task Dispatch_rejects_null_unissued_replayed_and_closed_proposals()
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);
        var actions = new FakeAudioActions();
        using var controls = CreateControls(actions);

        var nullResult = await controls.DispatchAsync(
            null, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Equal(OperationOutcome.Rejected, nullResult.Outcome);
        Assert.Equal("ActionAudioSessionControl", nullResult.ActionCode);
        Assert.Null(nullResult.TargetId);
        Assert.Equal(Now, nullResult.Timestamp);
        Assert.Equal("ErrIdentityMismatch", nullResult.MessageCode);
        Assert.Empty(actions.VolumeCalls);

        var proposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.25f).Proposal);
        var unissued = proposal with { ProposalId = proposal.ProposalId + 1000 };
        var unissuedResult = await controls.DispatchAsync(
            unissued, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Equal(OperationOutcome.StaleIdentity, unissuedResult.Outcome);
        Assert.Equal("ErrIdentityMismatch", unissuedResult.MessageCode);
        Assert.Empty(actions.VolumeCalls);

        var acceptedResult = await controls.DispatchAsync(
            proposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Equal(OperationOutcome.Accepted, acceptedResult.Outcome);
        Assert.Single(actions.VolumeCalls);

        var replayResult = await controls.DispatchAsync(
            proposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Equal(OperationOutcome.StaleIdentity, replayResult.Outcome);
        Assert.Equal("ErrIdentityMismatch", replayResult.MessageCode);
        Assert.Single(actions.VolumeCalls);

        var closedProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.5f).Proposal);
        controls.Close();
        var closedResult = await controls.DispatchAsync(
            closedProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Equal(OperationOutcome.Cancelled, closedResult.Outcome);
        Assert.Equal("OpCancelled", closedResult.MessageCode);
        Assert.Single(actions.VolumeCalls);

        var closedCreate = controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.5f);
        Assert.Null(closedCreate.Proposal);
        Assert.Equal("OpCancelled", closedCreate.DenialCode);
    }

    [Fact]
    public async Task Dispatch_rejects_rebound_proposal_without_consuming_the_issued_binding()
    {
        var endpoint = Endpoint(sessions:
        [
            Session(sessionInstanceId: "session-1", volume: 0.5f, muted: false),
            Session(sessionInstanceId: "session-2", volume: 0.5f, muted: false),
        ]);
        var snapshot = Snapshot(endpoint);
        var actions = new FakeAudioActions();
        using var controls = CreateControls(actions);
        var proposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.25f).Proposal);
        var rebound = proposal with { SessionInstanceId = "session-2" };

        var denied = await controls.DispatchAsync(
            rebound, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Equal(OperationOutcome.StaleIdentity, denied.Outcome);
        Assert.Equal("ErrIdentityMismatch", denied.MessageCode);
        Assert.Equal(proposal.ActionCode, denied.ActionCode);
        Assert.Empty(actions.VolumeCalls);

        var accepted = await controls.DispatchAsync(
            proposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Equal(OperationOutcome.Accepted, accepted.Outcome);
        var call = Assert.Single(actions.VolumeCalls);
        Assert.Equal("session-1", call.SessionInstanceId);
        Assert.Equal(proposal.SessionFingerprint, call.ExpectedFingerprint);
    }

    [Fact]
    public async Task Dispatch_allows_only_one_operation_in_flight_until_settled()
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);
        var actions = new FakeAudioActions();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<OperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        actions.VolumeHandler = (_, _, _, _, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                started.TrySetResult(true);
                return release.Task;
            }
            return Task.FromResult(Accepted(DeviceCenterAudioSessionControls.VolumeActionCode, "out-1#session-1"));
        };
        using var controls = CreateControls(actions);
        var firstProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.25f).Proposal);
        var firstTask = controls.DispatchAsync(
            firstProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        await started.Task;

        var blockedProposal = controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.75f);
        Assert.Null(blockedProposal.Proposal);
        Assert.Equal("ErrOperationPending", blockedProposal.DenialCode);
        var blocked = await controls.DispatchAsync(
            firstProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Equal(OperationOutcome.Rejected, blocked.Outcome);
        Assert.Equal("ErrOperationPending", blocked.MessageCode);
        Assert.Equal(firstProposal.ActionCode, blocked.ActionCode);
        Assert.Equal(firstProposal.TargetId, blocked.TargetId);
        Assert.Single(actions.VolumeCalls);

        release.SetResult(Accepted(DeviceCenterAudioSessionControls.VolumeActionCode, "out-1#session-1"));
        var firstResult = await firstTask;
        Assert.Equal(OperationOutcome.Accepted, firstResult.Outcome);

        var secondProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.75f).Proposal);
        var secondResult = await controls.DispatchAsync(
            secondProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Equal(OperationOutcome.Accepted, secondResult.Outcome);
        Assert.Equal(2, actions.VolumeCalls.Count);
    }

    [Fact]
    public async Task Close_cancels_inflight_operation_and_blocks_future_proposals_and_dispatch()
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);
        var actions = new FakeAudioActions();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        actions.VolumeHandler = async (_, _, _, _, cancellationToken) =>
        {
            started.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return Accepted(DeviceCenterAudioSessionControls.VolumeActionCode, "out-1#session-1");
        };
        using var controls = CreateControls(actions);
        var pendingProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.25f).Proposal);
        var pendingTask = controls.DispatchAsync(
            pendingProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        await started.Task;
        controls.Close();

        var pendingResult = await pendingTask;
        Assert.Equal(OperationOutcome.Cancelled, pendingResult.Outcome);
        Assert.Equal("OpCancelled", pendingResult.MessageCode);
        Assert.Equal("write_cancelled_uncertain", pendingResult.Detail);
        Assert.True(pendingResult.SystemMayHaveChanged);

        var afterCloseDispatch = await controls.DispatchAsync(
            pendingProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Equal(OperationOutcome.Cancelled, afterCloseDispatch.Outcome);
        Assert.Equal("OpCancelled", afterCloseDispatch.MessageCode);
        Assert.Empty(actions.MuteCalls);

        var afterCloseCreate = controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.5f);
        Assert.Null(afterCloseCreate.Proposal);
        Assert.Equal("OpCancelled", afterCloseCreate.DenialCode);
        Assert.Single(actions.VolumeCalls);
    }

    [Fact]
    public async Task Caller_cancellation_during_inflight_operation_is_uncertain_and_releases_adapter()
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);
        var actions = new FakeAudioActions();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        actions.VolumeHandler = async (_, _, _, _, cancellationToken) =>
        {
            started.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return Accepted(DeviceCenterAudioSessionControls.VolumeActionCode, "out-1#session-1");
        };
        using var controls = CreateControls(actions);
        using var cancellation = new CancellationTokenSource();
        var proposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.25f).Proposal);

        var pendingTask = controls.DispatchAsync(
            proposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, cancellation.Token);
        await started.Task;
        cancellation.Cancel();

        var result = await pendingTask;
        Assert.Equal(OperationOutcome.Cancelled, result.Outcome);
        Assert.Equal("OpCancelled", result.MessageCode);
        Assert.Equal("write_cancelled_uncertain", result.Detail);
        Assert.True(result.SystemMayHaveChanged);

        actions.VolumeHandler = null;
        var nextProposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.5f).Proposal);
        var nextResult = await controls.DispatchAsync(
            nextProposal, snapshot, endpoint, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Equal(OperationOutcome.Accepted, nextResult.Outcome);
    }
    [Fact]
    public async Task Dispatch_denies_changed_row_selection_superseded_and_foreign_clone_proposals()
    {
        var endpoint = Endpoint(sessions: [Session(), Session(sessionInstanceId: "session-2")]);
        var snapshot = Snapshot(endpoint);
        var actions = new FakeAudioActions();
        using var controls = CreateControls(actions);
        using var other = CreateControls(new FakeAudioActions());
        var first = Assert.IsType<AudioSessionControlProposal>(controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.25f).Proposal);
        var foreign = Assert.IsType<AudioSessionControlProposal>(other.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.25f).Proposal);
        Assert.Equal(first, foreign); // equality is not issuance by this adapter
        Assert.Equal(OperationOutcome.StaleIdentity, (await controls.DispatchAsync(foreign, snapshot, endpoint, "session-1", true, CancellationToken.None)).Outcome);
        var newer = Assert.IsType<AudioSessionControlProposal>(controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.75f).Proposal);
        Assert.Equal(OperationOutcome.StaleIdentity, (await controls.DispatchAsync(first, snapshot, endpoint, "session-1", true, CancellationToken.None)).Outcome);
        Assert.Equal(OperationOutcome.StaleIdentity, (await controls.DispatchAsync(newer, snapshot, endpoint, "session-2", true, CancellationToken.None)).Outcome);
        Assert.Empty(actions.VolumeCalls);
        Assert.Equal(OperationOutcome.StaleIdentity, (await controls.DispatchAsync(newer, snapshot, endpoint, "session-1", true, CancellationToken.None)).Outcome);
        Assert.Empty(actions.VolumeCalls);
    }

    [Fact]
    public async Task Dispatch_does_not_report_wrong_target_accepted_as_success()
    {
        var endpoint = Endpoint();
        var snapshot = Snapshot(endpoint);
        var actions = new FakeAudioActions { VolumeHandler = (_, _, _, _, _) => Task.FromResult(Accepted(DeviceCenterAudioSessionControls.VolumeActionCode, "foreign-target")) };
        using var controls = CreateControls(actions);
        var proposal = Assert.IsType<AudioSessionControlProposal>(controls.CreateVolumeProposal(snapshot, endpoint, "session-1", 0.5f).Proposal);
        var result = await controls.DispatchAsync(proposal, snapshot, endpoint, "session-1", true, CancellationToken.None);
        Assert.Equal(OperationOutcome.ReadbackFailed, result.Outcome);
        Assert.True(result.SystemMayHaveChanged);
        Assert.Equal(proposal.TargetId, result.TargetId);
    }

    private static void AssertPresentationDenied(
        AudioSnapshot? snapshot, AudioEndpointRecord? selection, string expectedDenial)
    {
        var actions = new FakeAudioActions();
        using var controls = CreateControls(actions);
        var presentation = controls.Present(snapshot, selection);
        Assert.False(presentation.IsEndpointEligible);
        Assert.Equal(expectedDenial, presentation.EndpointDenialCode);
        Assert.All(presentation.Sessions, row =>
        {
            Assert.False(row.IsEligible);
            Assert.Equal(expectedDenial, row.DenialCode);
        });
        Assert.Empty(actions.VolumeCalls);
        Assert.Empty(actions.MuteCalls);
    }

    private static void AssertSessionDenied(AudioSessionRecord session, string expectedDenial)
    {
        var endpoint = Endpoint(sessions: [session]);
        var snapshot = Snapshot(endpoint);
        var actions = new FakeAudioActions();
        using var controls = CreateControls(actions);
        var presentation = controls.Present(snapshot, endpoint);
        var completeEvidence = AudioSessionEvidence.HasCompleteSessionEvidence(endpoint);
        Assert.Equal(completeEvidence, presentation.IsEndpointEligible);
        Assert.Equal(completeEvidence ? null : "ErrEnumerationIncomplete", presentation.EndpointDenialCode);
        var row = Assert.Single(presentation.Sessions);
        Assert.False(row.IsEligible);
        Assert.Equal(completeEvidence ? expectedDenial : "ErrEnumerationIncomplete", row.DenialCode);

        var proposal = controls.CreateVolumeProposal(snapshot, endpoint, session.SessionInstanceId, 0.25f);
        Assert.Null(proposal.Proposal);
        var proposalDenial = string.IsNullOrWhiteSpace(session.SessionInstanceId)
            ? expectedDenial
            : completeEvidence ? expectedDenial : "ErrEnumerationIncomplete";
        Assert.Equal(proposalDenial, proposal.DenialCode);
        Assert.Empty(actions.VolumeCalls);
        Assert.Empty(actions.MuteCalls);
    }

    private static async Task<OperationResult> DispatchDeniedAsync(
        AudioSnapshot baseSnapshot,
        AudioEndpointRecord baseEndpoint,
        AudioSnapshot? currentSnapshot,
        AudioEndpointRecord? currentSelection,
        TimeProvider? clock = null,
        Action? beforeDispatch = null)
    {
        var actions = new FakeAudioActions();
        using var controls = CreateControls(actions, clock);
        var proposal = Assert.IsType<AudioSessionControlProposal>(
            controls.CreateVolumeProposal(baseSnapshot, baseEndpoint, "session-1", 0.25f).Proposal);
        beforeDispatch?.Invoke();
        var result = await controls.DispatchAsync(
            proposal, currentSnapshot, currentSelection, selectedSessionInstanceId: "session-1", confirmed: true, CancellationToken.None);
        Assert.Equal(proposal.ActionCode, result.ActionCode);
        Assert.Equal(proposal.TargetId, result.TargetId);
        Assert.False(result.SystemMayHaveChanged);
        Assert.Empty(actions.VolumeCalls);
        Assert.Empty(actions.MuteCalls);
        return result;
    }

    private static DeviceCenterAudioSessionControls CreateControls(FakeAudioActions actions, TimeProvider? clock = null) =>
        new(actions.SetVolumeAsync, actions.SetMuteAsync, clock ?? new FixedClock(Now));

    private static OperationResult Accepted(string actionCode, string targetId, bool systemMayHaveChanged = false) =>
        new(OperationOutcome.Accepted, actionCode, targetId, Now)
        {
            SystemMayHaveChanged = systemMayHaveChanged,
        };

    private static AudioSnapshot Snapshot(
        AudioEndpointRecord? endpoint = null,
        DateTimeOffset? measuredAt = null,
        string source = "windows-wasapi",
        AudioServiceStatus serviceStatus = AudioServiceStatus.Running,
        bool playbackComplete = true,
        bool captureComplete = true,
        IReadOnlyList<AudioEndpointRecord>? endpoints = null) => new()
    {
        MeasuredAt = measuredAt ?? Now,
        Source = source,
        ServiceStatus = serviceStatus,
        Endpoints = endpoints ?? [endpoint ?? Endpoint()],
        PlaybackEndpointsComplete = playbackComplete,
        CaptureEndpointsComplete = captureComplete,
    };

    private static AudioEndpointRecord Endpoint(
        string id = "out-1",
        string? fingerprint = null,
        DateTimeOffset? measuredAt = null,
        AudioEndpointKind kind = AudioEndpointKind.Playback,
        AudioEndpointState endpointState = AudioEndpointState.Active,
        DeviceStatus status = DeviceStatus.Available,
        bool supportsSessionMixer = true,
        IReadOnlyList<AudioSessionRecord>? sessions = null,
        string source = "windows-wasapi",
        string displayName = "Speakers",
        string identityKind = "audio-endpoint",
        IReadOnlyList<DeviceIssue>? issues = null) => new()
    {
        Identity = new DeviceIdentity(identityKind, id),
        IdentityFingerprint = fingerprint ?? $"{id}|{displayName}",
        DisplayName = displayName,
        Status = status,
        MeasuredAt = measuredAt ?? Now,
        Source = source,
        Kind = kind,
        EndpointState = endpointState,
        SupportsSessionMixer = supportsSessionMixer,
        SessionEnumerationCompleteness = AudioSessionEnumerationCompleteness.Complete,
        Sessions = sessions ?? [Session(endpointId: id)],
        Issues = issues ?? [],
    };

    private static AudioSessionRecord Session(
        string endpointId = "out-1",
        string sessionInstanceId = "session-1",
        int processId = 100,
        string? displayName = "Music",
        string? processName = "music.exe",
        float? volume = 0.5f,
        bool? muted = false,
        AudioSessionState state = AudioSessionState.Active,
        string? fingerprint = null,
        bool computeFingerprint = true,
        bool isSystemSounds = false) => new()
    {
        SessionId = $"session-{sessionInstanceId}",
        SessionInstanceId = sessionInstanceId,
        IdentityFingerprint = computeFingerprint
            ? AudioSessionIdentity.ComputeFingerprint(endpointId, sessionInstanceId, processId)
            : fingerprint,
        ProcessId = processId,
        ProcessName = processName,
        DisplayName = displayName,
        Volume = volume,
        Muted = muted,
        State = state,
        IsSystemSounds = isSystemSounds,
    };

    private sealed class FixedClock(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;
        public TimeSpan Elapsed { get; set; }
        public Queue<DateTimeOffset> UtcReads { get; } = new();
        public Queue<long> TimestampReads { get; } = new();

        public override DateTimeOffset GetUtcNow() => UtcReads.TryDequeue(out var now) ? now : UtcNow;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => TimestampReads.TryDequeue(out var ticks) ? ticks : Elapsed.Ticks;
    }

    private sealed class FakeAudioActions
    {
        public List<VolumeCall> VolumeCalls { get; } = [];
        public List<MuteCall> MuteCalls { get; } = [];

        public Func<string, string, string?, float, CancellationToken, Task<OperationResult>>? VolumeHandler { get; set; }

        public Func<string, string, string?, bool, CancellationToken, Task<OperationResult>>? MuteHandler { get; set; }

        public Task<OperationResult> SetVolumeAsync(
            string endpointId,
            string sessionInstanceId,
            string? expectedFingerprint,
            float volume,
            CancellationToken cancellationToken)
        {
            VolumeCalls.Add(new VolumeCall(endpointId, sessionInstanceId, expectedFingerprint, volume, cancellationToken));
            return VolumeHandler is null
                ? Task.FromResult(Accepted(DeviceCenterAudioSessionControls.VolumeActionCode, $"{endpointId}#{sessionInstanceId}"))
                : VolumeHandler(endpointId, sessionInstanceId, expectedFingerprint, volume, cancellationToken);
        }

        public Task<OperationResult> SetMuteAsync(
            string endpointId,
            string sessionInstanceId,
            string? expectedFingerprint,
            bool muted,
            CancellationToken cancellationToken)
        {
            MuteCalls.Add(new MuteCall(endpointId, sessionInstanceId, expectedFingerprint, muted, cancellationToken));
            return MuteHandler is null
                ? Task.FromResult(Accepted(DeviceCenterAudioSessionControls.MuteActionCode, $"{endpointId}#{sessionInstanceId}"))
                : MuteHandler(endpointId, sessionInstanceId, expectedFingerprint, muted, cancellationToken);
        }
    }

    private sealed record VolumeCall(
        string EndpointId,
        string SessionInstanceId,
        string? ExpectedFingerprint,
        float Volume,
        CancellationToken CancellationToken);

    private sealed record MuteCall(
        string EndpointId,
        string SessionInstanceId,
        string? ExpectedFingerprint,
        bool Muted,
        CancellationToken CancellationToken);
}
