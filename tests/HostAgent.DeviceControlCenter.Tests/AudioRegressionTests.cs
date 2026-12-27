using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Providers.Live;
using HostAgent.DeviceControlCenter.Providers.Simulated;
using HostAgent.DeviceControlCenter.Services;
using Xunit;

namespace HostAgent.DeviceControlCenter.Tests;

public sealed class AudioRegressionTests
{
    private static AudioSessionRecord Session(
        string sessionId,
        string instanceId,
        int processId,
        string endpointId = "ep-1",
        float volume = 0.5f,
        AudioSessionState state = AudioSessionState.Active,
        string? fingerprint = null) => new()
    {
        SessionId = sessionId,
        SessionInstanceId = instanceId,
        IdentityFingerprint = fingerprint ?? AudioSessionIdentity.ComputeFingerprint(endpointId, instanceId, processId),
        ProcessId = processId,
        ProcessName = "Player",
        DisplayName = "Player",
        Volume = volume,
        Muted = false,
        State = state,
        IsShared = true,
    };

    [Fact]
    public void VerifyEndpointMute_RequiresExactlyOneActiveMatchingIdentity()
    {
        var endpoint = TestSnapshots.Playback("ep-1", muted: true);
        var fingerprint = endpoint.IdentityFingerprint;

        var exact = WindowsAudioProvider.VerifyEndpointMute(TestSnapshots.Audio(endpoint), "ep-1", fingerprint, true);
        var duplicate = WindowsAudioProvider.VerifyEndpointMute(
            TestSnapshots.Audio(endpoint, endpoint with { IdentityFingerprint = "different-fingerprint" }),
            "ep-1", fingerprint, true);
        var unknownState = WindowsAudioProvider.VerifyEndpointMute(
            TestSnapshots.Audio(endpoint with { Muted = null }), "ep-1", fingerprint, true);
        var partialWithMatchingEndpoint = WindowsAudioProvider.VerifyEndpointMute(
            TestSnapshots.Audio(endpoint) with { PlaybackEndpointsComplete = false }, "ep-1", fingerprint, true);
        var partialLocate = WindowsAudioProvider.LocateActivePlaybackEndpoint(
            TestSnapshots.Audio(endpoint) with { PlaybackEndpointsComplete = false }, "ep-1");
        var captureLocate = WindowsAudioProvider.LocateActivePlaybackEndpoint(
            TestSnapshots.Audio(TestSnapshots.Capture("capture-1")), "capture-1");
        var stoppedLocate = WindowsAudioProvider.LocateActivePlaybackEndpoint(
            TestSnapshots.Audio(endpoint) with { ServiceStatus = AudioServiceStatus.Stopped }, "ep-1");

        Assert.True(exact.TargetFound);
        Assert.True(exact.Matches);
        Assert.False(duplicate.TargetFound);
        Assert.False(duplicate.Matches);
        Assert.Equal("ErrAmbiguousIdentity", duplicate.MessageCode);
        Assert.False(unknownState.Matches);
        Assert.False(partialWithMatchingEndpoint.TargetFound);
        Assert.False(partialWithMatchingEndpoint.Matches);
        Assert.Equal("ErrEnumerationIncomplete", partialWithMatchingEndpoint.MessageCode);
        Assert.False(partialLocate.Found);
        Assert.Equal("ErrEnumerationIncomplete", partialLocate.FailureMessageCode);
        Assert.False(captureLocate.Found);
        Assert.Equal("ErrUnsupportedAction", captureLocate.FailureMessageCode);
        Assert.False(stoppedLocate.Found);
        Assert.Equal("ErrProviderUnavailable", stoppedLocate.FailureMessageCode);
    }

    [Fact]
    public void VerifyEndpointVolume_RequiresCompleteFreshUniquePlaybackIdentityAndExactValue()
    {
        var endpoint = TestSnapshots.Playback("ep-1") with { Volume = 0.73f };
        var snapshot = TestSnapshots.Audio(endpoint);
        var now = TestSnapshots.MeasuredAt;
        var exact = WindowsAudioProvider.VerifyEndpointVolume(snapshot, "ep-1", endpoint.IdentityFingerprint, 0.73f, now);
        var mismatch = WindowsAudioProvider.VerifyEndpointVolume(snapshot, "ep-1", endpoint.IdentityFingerprint, 0.52f, now);
        var duplicate = WindowsAudioProvider.VerifyEndpointVolume(
            TestSnapshots.Audio(endpoint, endpoint with { IdentityFingerprint = "other" }), "ep-1", endpoint.IdentityFingerprint, 0.73f, now);
        var partial = WindowsAudioProvider.VerifyEndpointVolume(
            snapshot with { PlaybackEndpointsComplete = false }, "ep-1", endpoint.IdentityFingerprint, 0.73f, now);
        var stale = WindowsAudioProvider.VerifyEndpointVolume(
            snapshot, "ep-1", endpoint.IdentityFingerprint, 0.73f, now.AddSeconds(31));
        var providerUnavailable = WindowsAudioProvider.VerifyEndpointVolume(
            snapshot with { ServiceStatus = AudioServiceStatus.Stopped }, "ep-1", endpoint.IdentityFingerprint, 0.73f, now);

        Assert.True(exact.TargetFound);
        Assert.True(exact.Matches);
        Assert.False(mismatch.Matches);
        Assert.Equal("ErrReadbackMismatch", mismatch.MessageCode);
        Assert.False(duplicate.TargetFound);
        Assert.Equal("ErrAmbiguousIdentity", duplicate.MessageCode);
        Assert.False(partial.TargetFound);
        Assert.Equal("ErrEnumerationIncomplete", partial.MessageCode);
        Assert.False(stale.Matches);
        Assert.Equal("ErrStaleData", stale.MessageCode);
        Assert.False(providerUnavailable.TargetFound);
        Assert.Equal("ErrProviderUnavailable", providerUnavailable.MessageCode);
    }

    [Fact]
    public void SessionFingerprint_IsDerivedFromEndpointInstanceAndProcess()
    {
        var baseline = AudioSessionIdentity.ComputeFingerprint("ep-1", "instance-1", 100);

        Assert.Equal("ep-1|instance-1|100", baseline);
        Assert.NotEqual(baseline, AudioSessionIdentity.ComputeFingerprint("ep-2", "instance-1", 100));
        Assert.NotEqual(baseline, AudioSessionIdentity.ComputeFingerprint("ep-1", "instance-2", 100));
        Assert.NotEqual(baseline, AudioSessionIdentity.ComputeFingerprint("ep-1", "instance-1", 101));
        Assert.Null(AudioSessionIdentity.ComputeFingerprint(null, "instance-1", 100));
        Assert.Null(AudioSessionIdentity.ComputeFingerprint("", "instance-1", 100));
        Assert.Null(AudioSessionIdentity.ComputeFingerprint("ep-1", null, 100));
        Assert.Null(AudioSessionIdentity.ComputeFingerprint("ep-1", " ", 100));
        Assert.Null(AudioSessionIdentity.ComputeFingerprint("ep-1", "instance-1", -1));
    }

    [Fact]
    public void LocateSession_UsesOnlyUniqueSessionInstanceId_NotSessionId()
    {
        var session = Session("shared-session-id", "instance-a", 200);
        var endpoint = new AudioEndpointRecord
        {
            Identity = new DeviceIdentity("audio-endpoint", "ep-1"),
            IdentityFingerprint = "ep-1|Speakers",
            DisplayName = "Speakers",
            Status = DeviceStatus.Available,
            MeasuredAt = TestSnapshots.MeasuredAt,
            Source = "test",
            Kind = AudioEndpointKind.Playback,
            EndpointState = AudioEndpointState.Active,
            Sessions = [session],
        };
        var snapshot = TestSnapshots.Audio(endpoint);

        var byInstance = WindowsAudioProvider.LocateSession(snapshot, "ep-1", "instance-a");
        var bySessionId = WindowsAudioProvider.LocateSession(snapshot, "ep-1", "shared-session-id");
        var byMissingInstance = WindowsAudioProvider.LocateSession(snapshot, "ep-1", "");

        Assert.True(byInstance.Found);
        Assert.Equal(session.IdentityFingerprint, byInstance.CurrentFingerprint);
        Assert.False(bySessionId.Found);
        Assert.False(byMissingInstance.Found);
    }

    [Fact]
    public void LocateSession_AllowsSameSessionIdOnDifferentInstances_ButRejectsDuplicateInstance()
    {
        var first = Session("same-session-id", "instance-1", 201, volume: 0.2f);
        var second = Session("same-session-id", "instance-2", 202, volume: 0.8f);
        var endpoint = TestSnapshots.Playback("ep-1", sessions: [first, second]);
        var snapshot = TestSnapshots.Audio(endpoint);

        var locatedFirst = WindowsAudioProvider.LocateSession(snapshot, "ep-1", "instance-1");
        var locatedSecond = WindowsAudioProvider.LocateSession(snapshot, "ep-1", "instance-2");
        var duplicateEndpoint = TestSnapshots.Playback("ep-1", sessions: [first, first with { ProcessId = 999 }]);
        var duplicate = WindowsAudioProvider.LocateSession(TestSnapshots.Audio(duplicateEndpoint), "ep-1", "instance-1");

        Assert.True(locatedFirst.Found);
        Assert.True(locatedSecond.Found);
        Assert.NotEqual(locatedFirst.CurrentFingerprint, locatedSecond.CurrentFingerprint);
        Assert.False(duplicate.Found);
        Assert.Equal(OperationOutcome.Rejected, duplicate.FailureOutcome);
        Assert.Equal("ErrAmbiguousIdentity", duplicate.FailureMessageCode);
    }

    [Fact]
    public void EndpointFingerprint_IsNeverAcceptedAsSessionFingerprint()
    {
        var session = Session("session-1", "instance-1", 300, volume: 0.4f);
        var endpoint = TestSnapshots.Playback("ep-1", sessions: [session]);
        var snapshot = TestSnapshots.Audio(endpoint);

        var readback = WindowsAudioProvider.VerifySessionVolume(
            snapshot,
            "ep-1",
            "instance-1",
            endpoint.IdentityFingerprint,
            0.4f);

        Assert.True(OperationRunner.FingerprintMismatch(endpoint.IdentityFingerprint, session.IdentityFingerprint));
        Assert.True(readback.TargetFound);
        Assert.False(readback.Matches);
        Assert.Equal("ErrIdentityMismatch", readback.MessageCode);
    }

    [Fact]
    public async Task MissingSessionFingerprint_IsRejectedBeforeWrite()
    {
        var session = Session("session-1", "instance-1", 300, volume: 0.4f, fingerprint: "placeholder") with
        {
            IdentityFingerprint = null,
            LimitationCode = "session_instance_identity_unavailable",
        };
        var endpoint = TestSnapshots.Playback("ep-1", sessions: [session]);
        var snapshot = TestSnapshots.Audio(endpoint);
        var writes = 0;
        var guard = TestSnapshots.Guard(fingerprint: "some-expected-fingerprint");

        var result = await OperationRunner.ExecuteAsync(
            guard,
            _ => Task.FromResult(snapshot),
            current => WindowsAudioProvider.LocateSession(current, "ep-1", "instance-1"),
            (_, _, _) =>
            {
                writes++;
                return Task.FromResult(new OperationWriteAttempt(OperationOutcome.Accepted));
            },
            (current, _) => WindowsAudioProvider.VerifySessionVolume(current, "ep-1", "instance-1", "some-expected-fingerprint", 0.9f),
            CancellationToken.None);

        Assert.Equal(0, writes);
        Assert.Equal(OperationOutcome.StaleIdentity, result.Outcome);
        Assert.Equal("ErrIdentityMismatch", result.MessageCode);
        Assert.False(result.SystemMayHaveChanged);
    }

    [Fact]
    public async Task SessionDisappearingAfterAcceptedWrite_IsReadbackFailedAndMayHaveChanged()
    {
        var beforeSession = Session("session-1", "instance-1", 300, volume: 0.4f);
        var before = TestSnapshots.Audio(TestSnapshots.Playback("ep-1", sessions: [beforeSession]));
        var after = TestSnapshots.Audio(TestSnapshots.Playback("ep-1", sessions: []));
        var expectedFingerprint = beforeSession.IdentityFingerprint;
        var guard = TestSnapshots.Guard(fingerprint: expectedFingerprint);

        var result = await OperationRunner.ExecuteAsync(
            guard,
            _ => Task.FromResult(before),
            current => WindowsAudioProvider.LocateSession(current, "ep-1", "instance-1"),
            (_, _, _) => Task.FromResult(new OperationWriteAttempt(OperationOutcome.Accepted)),
            (_, _) => WindowsAudioProvider.VerifySessionVolume(after, "ep-1", "instance-1", expectedFingerprint, 0.7f),
            CancellationToken.None);

        Assert.Equal(OperationOutcome.ReadbackFailed, result.Outcome);
        Assert.Equal("ErrDeviceDisconnected", result.MessageCode);
        Assert.True(result.SystemMayHaveChanged);
    }

    [Fact]
    public void VerifySessionReadback_DetectsExpiryRecycledIdentityAmbiguityAndDisconnect()
    {
        var fingerprint = AudioSessionIdentity.ComputeFingerprint("ep-1", "instance-1", 300);
        var expired = TestSnapshots.Playback("ep-1", sessions:
        [
            Session("session-1", "instance-1", 300, state: AudioSessionState.Expired, fingerprint: fingerprint),
        ]);
        var recycled = TestSnapshots.Playback("ep-1", sessions:
        [
            Session("session-1", "instance-1", 999, volume: 0.7f,
                fingerprint: AudioSessionIdentity.ComputeFingerprint("ep-1", "instance-1", 999)),
        ]);
        var duplicate = TestSnapshots.Playback("ep-1", sessions:
        [
            Session("session-1", "instance-1", 300, volume: 0.7f, fingerprint: fingerprint),
            Session("session-2", "instance-1", 300, volume: 0.7f, fingerprint: fingerprint),
        ]);
        var inactiveEndpoint = TestSnapshots.Playback("ep-1", state: AudioEndpointState.Unplugged, sessions: []);

        var expiredReadback = WindowsAudioProvider.VerifySessionVolume(TestSnapshots.Audio(expired), "ep-1", "instance-1", fingerprint, 0.7f);
        var recycledReadback = WindowsAudioProvider.VerifySessionVolume(TestSnapshots.Audio(recycled), "ep-1", "instance-1", fingerprint, 0.7f);
        var duplicateReadback = WindowsAudioProvider.VerifySessionMute(TestSnapshots.Audio(duplicate), "ep-1", "instance-1", fingerprint, true);
        var inactiveReadback = WindowsAudioProvider.VerifySessionVolume(TestSnapshots.Audio(inactiveEndpoint), "ep-1", "instance-1", fingerprint, 0.7f);

        Assert.Equal("ErrDeviceDisconnected", expiredReadback.MessageCode);
        Assert.False(expiredReadback.Matches);
        Assert.Equal("ErrIdentityMismatch", recycledReadback.MessageCode);
        Assert.False(recycledReadback.Matches);
        Assert.Equal("ErrAmbiguousIdentity", duplicateReadback.MessageCode);
        Assert.False(duplicateReadback.Matches);
        Assert.Equal("ErrDeviceDisconnected", inactiveReadback.MessageCode);
    }

    [Fact]
    public void LocateSession_SeparatesIdenticallyNamedEndpointsByStableIdAndFingerprint()
    {
        var endpointA = TestSnapshots.Playback("ep-a") with
        {
            DisplayName = "USB Headset",
            IdentityFingerprint = "ep-a|USB Headset",
            Sessions = [Session("session-1", "instance-1", 300, endpointId: "ep-a")],
        };
        var endpointB = TestSnapshots.Playback("ep-b") with
        {
            DisplayName = "USB Headset",
            IdentityFingerprint = "ep-b|USB Headset",
            Sessions = [Session("session-1", "instance-1", 300, endpointId: "ep-b")],
        };
        var snapshot = TestSnapshots.Audio(endpointA, endpointB);

        var locatedA = WindowsAudioProvider.LocateSession(snapshot, "ep-a", "instance-1");
        var locatedB = WindowsAudioProvider.LocateSession(snapshot, "ep-b", "instance-1");

        Assert.True(locatedA.Found);
        Assert.True(locatedB.Found);
        Assert.Equal(endpointA.Sessions[0].IdentityFingerprint, locatedA.CurrentFingerprint);
        Assert.Equal(endpointB.Sessions[0].IdentityFingerprint, locatedB.CurrentFingerprint);
        Assert.NotEqual(locatedA.CurrentFingerprint, locatedB.CurrentFingerprint);
    }

    [Fact]
    public void EmptySnapshot_ReportsNoEndpointOrSession()
    {
        var snapshot = TestSnapshots.Audio();

        Assert.False(WindowsAudioProvider.LocateEndpoint(snapshot, "ep-1").Found);
        Assert.False(WindowsAudioProvider.LocateSession(snapshot, "ep-1", "instance-1").Found);
        var readback = WindowsAudioProvider.VerifyEndpointVolume(snapshot, "ep-1", "ep-1|Speakers", 0.5f);
        Assert.False(readback.TargetFound);
        Assert.False(readback.Matches);
    }

    [Fact]
    public async Task SimulatedSessions_HaveUniqueInstanceFingerprints_AndWritesStayBlocked()
    {
        var provider = new SimulatedAudioProvider(new FixedTimeProvider(TestSnapshots.MeasuredAt));
        var snapshot = await provider.ReadAsync(CancellationToken.None);
        var active = snapshot.Endpoints
            .SelectMany(endpoint => endpoint.Sessions)
            .Where(session => session.State == AudioSessionState.Active)
            .ToArray();

        Assert.NotEmpty(active);
        Assert.All(active, session => Assert.False(string.IsNullOrWhiteSpace(session.SessionInstanceId)));
        Assert.All(active, session => Assert.False(string.IsNullOrWhiteSpace(session.IdentityFingerprint)));
        Assert.Equal(active.Length, active.Select(session => session.SessionInstanceId).Distinct().Count());
        Assert.Equal(active.Length, active.Select(session => session.IdentityFingerprint).Distinct().Count());

        var session = active[0];
        var result = await provider.SetSessionVolumeAsync(
            "sim-audio:playback:speakers",
            session.SessionInstanceId,
            session.IdentityFingerprint,
            0.4f,
            CancellationToken.None);
        Assert.Equal(OperationOutcome.SimulationBlocked, result.Outcome);
        Assert.False(result.SystemMayHaveChanged);
    }
}
