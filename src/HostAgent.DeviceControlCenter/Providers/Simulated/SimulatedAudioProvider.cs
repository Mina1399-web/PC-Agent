using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Providers.Simulated;

public sealed class SimulatedAudioProvider(TimeProvider? clock = null) : IAudioProvider
{
    private readonly TimeProvider timeProvider = clock ?? TimeProvider.System;

    public bool IsSimulated => true;

    public Task<AudioSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var measuredAt = timeProvider.GetUtcNow();

        var speakers = new AudioEndpointRecord
        {
            Identity = new DeviceIdentity("audio-endpoint", "sim-audio:playback:speakers", "sim-container:speakers"),
            IdentityFingerprint = "sim-audio:playback:speakers|speakers",
            DisplayName = "Simulated Speakers",
            Status = DeviceStatus.Available,
            MeasuredAt = measuredAt,
            Source = "simulated",
            Kind = AudioEndpointKind.Playback,
            EndpointState = AudioEndpointState.Active,
            DefaultRoles = AudioDeviceRoles.Console | AudioDeviceRoles.Multimedia,
            IsDefault = true,
            Volume = 0.62f,
            Muted = false,
            SupportsSessionMixer = true,
            SessionEnumerationCompleteness = AudioSessionEnumerationCompleteness.Complete,
            InterfaceName = "Simulated Audio Interface",
            EnumeratorName = "SIM",
            Sessions =
            [
                new AudioSessionRecord
                {
                    SessionId = "sim-session:media-player",
                    SessionInstanceId = "sim-instance:media-player-1",
                    IdentityFingerprint = AudioSessionIdentity.ComputeFingerprint("sim-audio:playback:speakers", "sim-instance:media-player-1", 4100),
                    ProcessId = 4100,
                    ProcessName = "Media Player",
                    DisplayName = "Media Player",
                    Volume = 0.72f,
                    Muted = false,
                    State = AudioSessionState.Active,
                    IsShared = true,
                },
                new AudioSessionRecord
                {
                    SessionId = "sim-session:system-sounds",
                    SessionInstanceId = "sim-instance:system-sounds-1",
                    IdentityFingerprint = AudioSessionIdentity.ComputeFingerprint("sim-audio:playback:speakers", "sim-instance:system-sounds-1", 4101),
                    ProcessId = 4101,
                    ProcessName = "System Sounds",
                    Volume = 0.5f,
                    Muted = false,
                    State = AudioSessionState.Active,
                    IsSystemSounds = true,
                    IsShared = true,
                },
                new AudioSessionRecord
                {
                    SessionId = "sim-session:old-player",
                    SessionInstanceId = "sim-instance:old-player-1",
                    IdentityFingerprint = AudioSessionIdentity.ComputeFingerprint("sim-audio:playback:speakers", "sim-instance:old-player-1", 4102),
                    ProcessId = 4102,
                    ProcessName = "Old Player",
                    Volume = 0.3f,
                    Muted = false,
                    State = AudioSessionState.Expired,
                    IsShared = true,
                },
            ],
        };

        var headset = new AudioEndpointRecord
        {
            Identity = new DeviceIdentity("audio-endpoint", "sim-audio:playback:headset", "sim-container:headset"),
            IdentityFingerprint = "sim-audio:playback:headset|headset",
            DisplayName = "Simulated USB Headset",
            Status = DeviceStatus.Available,
            MeasuredAt = measuredAt,
            Source = "simulated",
            Kind = AudioEndpointKind.Playback,
            EndpointState = AudioEndpointState.Active,
            DefaultRoles = AudioDeviceRoles.Communications,
            IsDefault = true,
            Volume = 0.35f,
            Muted = false,
            SupportsSessionMixer = true,
            SessionEnumerationCompleteness = AudioSessionEnumerationCompleteness.Complete,
            InterfaceName = "Simulated USB Audio",
            EnumeratorName = "SIM",
        };

        var microphone = new AudioEndpointRecord
        {
            Identity = new DeviceIdentity("audio-endpoint", "sim-audio:capture:microphone", "sim-container:microphone"),
            IdentityFingerprint = "sim-audio:capture:microphone|microphone",
            DisplayName = "Simulated Microphone",
            Status = DeviceStatus.Available,
            MeasuredAt = measuredAt,
            Source = "simulated",
            Kind = AudioEndpointKind.Capture,
            EndpointState = AudioEndpointState.Active,
            DefaultRoles = AudioDeviceRoles.Console | AudioDeviceRoles.Multimedia | AudioDeviceRoles.Communications,
            IsDefault = true,
            Volume = 0.5f,
            Muted = false,
            SupportsSessionMixer = false,
            SessionEnumerationCompleteness = AudioSessionEnumerationCompleteness.NotAttempted,
            InterfaceName = "Simulated Capture",
            EnumeratorName = "SIM",
        };

        var hdmi = new AudioEndpointRecord
        {
            Identity = new DeviceIdentity("audio-endpoint", "sim-audio:playback:hdmi", "sim-container:hdmi"),
            IdentityFingerprint = "sim-audio:playback:hdmi|hdmi",
            DisplayName = "Simulated HDMI Output",
            Status = DeviceStatus.Unavailable,
            MeasuredAt = measuredAt,
            Source = "simulated",
            Kind = AudioEndpointKind.Playback,
            EndpointState = AudioEndpointState.Unplugged,
            DefaultRoles = AudioDeviceRoles.None,
            SupportsSessionMixer = false,
            SessionEnumerationCompleteness = AudioSessionEnumerationCompleteness.NotAttempted,
            InterfaceName = "Simulated HDMI Audio",
            EnumeratorName = "SIM",
        };

        return Task.FromResult(new AudioSnapshot
        {
            MeasuredAt = measuredAt,
            Source = "simulated",
            ServiceStatus = AudioServiceStatus.Running,
            Endpoints = [speakers, headset, microphone, hdmi],
        });
    }

    public Task<OperationResult> SetEndpointVolumeAsync(string endpointId, string? expectedFingerprint, float volume, CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionAudioVolumeSet", endpointId));

    public Task<OperationResult> SetEndpointMuteAsync(string endpointId, string? expectedFingerprint, bool muted, CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionAudioMuteSet", endpointId));

    public Task<OperationResult> SetSessionVolumeAsync(string endpointId, string sessionInstanceId, string? expectedFingerprint, float volume, CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionAudioSessionVolumeSet", endpointId));

    public Task<OperationResult> SetSessionMuteAsync(string endpointId, string sessionInstanceId, string? expectedFingerprint, bool muted, CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionAudioSessionMuteSet", endpointId));

    public Task<OperationResult> SetDefaultEndpointAsync(string endpointId, string? expectedFingerprint, bool confirmed, CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionAudioDefaultSet", endpointId));

    public Task<OperationResult> OpenSoundSettingsAsync(CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionOpenSystemDialog", "sound-settings"));
}
