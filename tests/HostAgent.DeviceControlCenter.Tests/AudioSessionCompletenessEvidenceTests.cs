using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Providers.Simulated;
using Xunit;

namespace HostAgent.DeviceControlCenter.Tests;

public sealed class AudioSessionCompletenessEvidenceTests
{
    private static AudioSessionRecord Session(
        int processId = 300,
        string instanceId = "instance-1",
        string? fingerprint = "ep-1|instance-1|300",
        AudioSessionState state = AudioSessionState.Active) => new()
    {
        SessionId = "session-1",
        SessionInstanceId = instanceId,
        IdentityFingerprint = fingerprint,
        ProcessId = processId,
        ProcessName = "Player",
        DisplayName = "Player",
        Volume = 0.5f,
        Muted = false,
        State = state,
        IsShared = true,
    };

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(-1, false)]
    [InlineData(int.MinValue, false)]
    public void RequiredHresultOnlyAcceptsExactSOk(int result, bool expected) =>
        Assert.Equal(expected, AudioSessionEvidence.IsRequiredReadSuccess(result));

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(-1, false)]
    public void SessionVolumeAndMuteEvidenceRejectNonSOk(int hresult, bool expectedKnown)
    {
        Assert.Equal(expectedKnown ? 0.6f : (float?)null, AudioSessionEvidence.ReadVolumeEvidence(hresult, 0.6f));
        Assert.Equal(expectedKnown ? true : (bool?)null, AudioSessionEvidence.ReadMuteEvidence(hresult, true));
        Assert.Equal(expectedKnown ? false : (bool?)null, AudioSessionEvidence.ReadMuteEvidence(hresult, false));
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(-0.1f)]
    [InlineData(1.1f)]
    public void SessionVolumeEvidenceRejectsInvalidValueEvenWithSOk(float value) =>
        Assert.Null(AudioSessionEvidence.ReadVolumeEvidence(0, value));

    [Fact]
    public void NewEndpoint_DefaultsCompletenessToUnknown_WithoutImplyingCapability()
    {
        var endpoint = TestSnapshots.Playback("ep-1", supportsMixer: true);

        Assert.Equal(AudioSessionEnumerationCompleteness.Unknown, endpoint.SessionEnumerationCompleteness);
        Assert.True(endpoint.SupportsSessionMixer);
        Assert.False(AudioSessionEvidence.HasCompleteSessionEvidence(endpoint));
    }

    [Fact]
    public void NoProbe_ReportsNotAttempted_AndBlocksControl()
    {
        var completeness = AudioSessionEvidence.FromProbe(
            probeAttempted: false,
            mixerAvailable: true,
            sessionReadFailed: false,
            sessions: []);

        var endpoint = TestSnapshots.Playback("ep-1", supportsMixer: true) with
        {
            SessionEnumerationCompleteness = completeness,
        };

        Assert.Equal(AudioSessionEnumerationCompleteness.NotAttempted, completeness);
        Assert.False(AudioSessionEvidence.HasCompleteSessionEvidence(endpoint));
    }

    [Fact]
    public void ZeroSessions_WithReachableMixer_IsComplete()
    {
        var completeness = AudioSessionEvidence.FromProbe(
            probeAttempted: true,
            mixerAvailable: true,
            sessionReadFailed: false,
            sessions: []);

        var endpoint = TestSnapshots.Playback("ep-1", supportsMixer: true) with
        {
            SessionEnumerationCompleteness = completeness,
        };

        Assert.Equal(AudioSessionEnumerationCompleteness.Complete, completeness);
        Assert.True(AudioSessionEvidence.HasCompleteSessionEvidence(endpoint));
    }

    [Fact]
    public void ReasonableSessions_AllComplete_IsComplete()
    {
        var sessions = new[]
        {
            Session(processId: 300, instanceId: "instance-1"),
            Session(processId: 301, instanceId: "instance-2", fingerprint: "ep-1|instance-2|301"),
        };

        var completeness = AudioSessionEvidence.FromProbe(
            probeAttempted: true,
            mixerAvailable: true,
            sessionReadFailed: false,
            sessions);

        Assert.Equal(AudioSessionEnumerationCompleteness.Complete, completeness);
    }

    [Fact]
    public void SkippedOrFailedIdentity_Partial_PreservesValidRowsAndMixerCapability()
    {
        var validRow = Session(processId: 300, instanceId: "instance-1");
        var unidentified = Session(processId: -1, instanceId: string.Empty, fingerprint: null, state: AudioSessionState.Unknown);
        var sessions = new[] { validRow, unidentified };

        var completeness = AudioSessionEvidence.FromProbe(
            probeAttempted: true,
            mixerAvailable: true,
            sessionReadFailed: false,
            sessions);

        var endpoint = TestSnapshots.Playback("ep-1", supportsMixer: true, sessions: sessions) with
        {
            SessionEnumerationCompleteness = completeness,
        };

        Assert.Equal(AudioSessionEnumerationCompleteness.Partial, completeness);
        Assert.Equal(2, endpoint.Sessions.Count);
        Assert.True(AudioSessionEvidence.HasRequiredIdentity(validRow));
        Assert.False(AudioSessionEvidence.HasRequiredIdentity(unidentified));
        Assert.True(endpoint.SupportsSessionMixer);
        Assert.False(AudioSessionEvidence.HasCompleteSessionEvidence(endpoint));
    }

    [Fact]
    public void FailedStateEvidence_Partial_SeparatelyFromIdentity()
    {
        var stateUnknown = Session(fingerprint: "ep-1|instance-1|300", state: AudioSessionState.Unknown);

        var completeness = AudioSessionEvidence.FromProbe(
            probeAttempted: true,
            mixerAvailable: true,
            sessionReadFailed: false,
            sessions: [stateUnknown]);

        Assert.True(AudioSessionEvidence.HasRequiredIdentity(stateUnknown));
        Assert.False(AudioSessionEvidence.HasKnownState(stateUnknown));
        Assert.Equal(AudioSessionEnumerationCompleteness.Partial, completeness);
    }

    [Fact]
    public void UndefinedNativeStateAndDuplicateIdentity_ArePartial()
    {
        var unknown = Session(state: (AudioSessionState)123);
        Assert.False(AudioSessionEvidence.HasKnownState(unknown));
        Assert.Equal(AudioSessionEnumerationCompleteness.Partial,
            AudioSessionEvidence.FromProbe(true, true, false, [unknown]));
        var duplicateInstance = Session(processId: 301, fingerprint: "ep-1|instance-1|301");
        Assert.Equal(AudioSessionEnumerationCompleteness.Partial,
            AudioSessionEvidence.FromProbe(true, true, false, [Session(), duplicateInstance]));
        var duplicateFingerprint = Session(instanceId: "instance-2");
        Assert.Equal(AudioSessionEnumerationCompleteness.Partial,
            AudioSessionEvidence.FromProbe(true, true, false, [Session(), duplicateFingerprint]));
        Assert.Equal(AudioSessionEnumerationCompleteness.Partial,
            AudioSessionEvidence.FromProbe(true, true, false, [Session() with { SessionId = "" }]));
    }

    [Fact]
    public void FailedInstanceState_Partial()
    {
        var emptyInstance = Session(processId: 300, instanceId: string.Empty, fingerprint: null);

        var completeness = AudioSessionEvidence.FromProbe(
            probeAttempted: true,
            mixerAvailable: true,
            sessionReadFailed: false,
            sessions: [emptyInstance]);

        Assert.Equal(AudioSessionEnumerationCompleteness.Partial, completeness);
    }

    [Fact]
    public void FailedSessionRead_WithValidRows_IsPartial()
    {
        var validRow = Session();

        var completeness = AudioSessionEvidence.FromProbe(
            probeAttempted: true,
            mixerAvailable: true,
            sessionReadFailed: true,
            sessions: [validRow]);

        Assert.Equal(AudioSessionEnumerationCompleteness.Partial, completeness);
        Assert.True(AudioSessionEvidence.HasRequiredIdentity(validRow));
    }

    [Fact]
    public void MixerUnavailable_IsPartial_EvenWithZeroSessions()
    {
        var completeness = AudioSessionEvidence.FromProbe(
            probeAttempted: true,
            mixerAvailable: false,
            sessionReadFailed: false,
            sessions: []);

        Assert.Equal(AudioSessionEnumerationCompleteness.Partial, completeness);
    }

    [Fact]
    public void AllowControl_RequiresCompleteEvidence_NotCapabilityAlone()
    {
        AudioEndpointRecord Endpoint(
            AudioSessionEnumerationCompleteness completeness,
            bool supportsMixer = true,
            AudioEndpointKind kind = AudioEndpointKind.Playback,
            AudioEndpointState state = AudioEndpointState.Active) =>
            TestSnapshots.Playback("ep-1", state: state, supportsMixer: supportsMixer) with
            {
                Kind = kind,
                EndpointState = state,
                SessionEnumerationCompleteness = completeness,
            };

        Assert.True(AudioSessionEvidence.HasCompleteSessionEvidence(Endpoint(AudioSessionEnumerationCompleteness.Complete)));
        Assert.False(AudioSessionEvidence.HasCompleteSessionEvidence(Endpoint(AudioSessionEnumerationCompleteness.Complete, supportsMixer: false)));
        Assert.False(AudioSessionEvidence.HasCompleteSessionEvidence(Endpoint(AudioSessionEnumerationCompleteness.Partial)));
        Assert.False(AudioSessionEvidence.HasCompleteSessionEvidence(Endpoint(AudioSessionEnumerationCompleteness.Unknown)));
        Assert.False(AudioSessionEvidence.HasCompleteSessionEvidence(Endpoint(AudioSessionEnumerationCompleteness.NotAttempted)));
        Assert.False(AudioSessionEvidence.HasCompleteSessionEvidence(Endpoint(AudioSessionEnumerationCompleteness.Complete, kind: AudioEndpointKind.Capture)));
        Assert.False(AudioSessionEvidence.HasCompleteSessionEvidence(Endpoint(AudioSessionEnumerationCompleteness.Complete, state: AudioEndpointState.Unplugged)));
        Assert.False(AudioSessionEvidence.HasCompleteSessionEvidence(
            Endpoint(AudioSessionEnumerationCompleteness.Complete) with { Sessions = [Session(state: AudioSessionState.Unknown)] }));
    }

    [Fact]
    public async Task SimulatedFixture_PreservesExistingInventoryAndReportsEvidence()
    {
        var provider = new SimulatedAudioProvider(new FixedTimeProvider(TestSnapshots.MeasuredAt));
        var snapshot = await provider.ReadAsync(CancellationToken.None);

        Assert.Equal(4, snapshot.Endpoints.Count);
        Assert.All(snapshot.Endpoints, endpoint =>
            Assert.NotEqual(AudioSessionEnumerationCompleteness.Unknown, endpoint.SessionEnumerationCompleteness));

        var speakers = snapshot.Endpoints.Single(endpoint => endpoint.DisplayName == "Simulated Speakers");
        Assert.Equal(AudioSessionEnumerationCompleteness.Complete, speakers.SessionEnumerationCompleteness);
        Assert.True(AudioSessionEvidence.HasCompleteSessionEvidence(speakers));

        var headset = snapshot.Endpoints.Single(endpoint => endpoint.DisplayName == "Simulated USB Headset");
        Assert.Equal(AudioSessionEnumerationCompleteness.Complete, headset.SessionEnumerationCompleteness);
        Assert.Empty(headset.Sessions);
        Assert.True(AudioSessionEvidence.HasCompleteSessionEvidence(headset));

        var microphone = snapshot.Endpoints.Single(endpoint => endpoint.DisplayName == "Simulated Microphone");
        Assert.Equal(AudioSessionEnumerationCompleteness.NotAttempted, microphone.SessionEnumerationCompleteness);
        Assert.False(AudioSessionEvidence.HasCompleteSessionEvidence(microphone));

        var hdmi = snapshot.Endpoints.Single(endpoint => endpoint.DisplayName == "Simulated HDMI Output");
        Assert.Equal(AudioSessionEnumerationCompleteness.NotAttempted, hdmi.SessionEnumerationCompleteness);
        Assert.False(AudioSessionEvidence.HasCompleteSessionEvidence(hdmi));
    }
}