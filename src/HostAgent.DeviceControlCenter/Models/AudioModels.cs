using System.Globalization;

namespace HostAgent.DeviceControlCenter.Models;

public enum AudioEndpointKind
{
    Playback,
    Capture,
}

public enum AudioEndpointState
{
    Active,
    Disabled,
    NotPresent,
    Unplugged,
    Unknown,
}

[Flags]
public enum AudioDeviceRoles
{
    None = 0,
    Console = 1,
    Multimedia = 2,
    Communications = 4,
}

public enum AudioSessionState
{
    Inactive,
    Active,
    Expired,
    Unknown,
}

public enum AudioServiceStatus
{
    Running,
    Stopped,
    Unknown,
    AccessDenied,
}

public enum AudioSessionEnumerationCompleteness
{
    Unknown,
    Complete,
    Partial,
    NotAttempted,
}

public sealed record AudioSessionRecord
{
    public required string SessionId { get; init; }

    public required string SessionInstanceId { get; init; }

    public string? IdentityFingerprint { get; init; }

    public string? GroupingId { get; init; }

    public int ProcessId { get; init; }

    public string? ProcessName { get; init; }

    public string? DisplayName { get; init; }

    public float? Volume { get; init; }

    public bool? Muted { get; init; }

    public AudioSessionState State { get; init; } = AudioSessionState.Unknown;

    public bool IsSystemSounds { get; init; }

    public bool IsShared { get; init; }

    public bool IsExpired => State == AudioSessionState.Expired;

    public string? LimitationCode { get; init; }
}

public static class AudioSessionIdentity
{
    public static string? ComputeFingerprint(string? endpointStableId, string? sessionInstanceId, int processId)
    {
        if (string.IsNullOrWhiteSpace(endpointStableId) ||
            string.IsNullOrWhiteSpace(sessionInstanceId) ||
            processId < 0)
        {
            return null;
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{endpointStableId}|{sessionInstanceId}|{processId}");
    }
}

public static class AudioSessionEvidence
{
    // Required COM reads document S_OK as valid evidence; other success-like codes are not exact readback.
    public static bool IsRequiredReadSuccess(int hresult) => hresult == 0;

    public static float? ReadVolumeEvidence(int hresult, float value) =>
        IsRequiredReadSuccess(hresult) && float.IsFinite(value) && value is >= 0f and <= 1f ? value : null;

    public static bool? ReadMuteEvidence(int hresult, bool value) =>
        IsRequiredReadSuccess(hresult) ? value : null;

    public static bool HasRequiredIdentity(AudioSessionRecord session) =>
        session.ProcessId >= 0 &&
        !string.IsNullOrWhiteSpace(session.SessionId) &&
        !string.IsNullOrWhiteSpace(session.SessionInstanceId) &&
        !string.IsNullOrWhiteSpace(session.IdentityFingerprint);

    public static bool HasKnownState(AudioSessionRecord session) =>
        session.State is AudioSessionState.Active or AudioSessionState.Inactive or AudioSessionState.Expired;

    public static bool IsSessionComplete(AudioSessionRecord session) =>
        HasRequiredIdentity(session) && HasKnownState(session);

    public static AudioSessionEnumerationCompleteness FromProbe(
        bool probeAttempted,
        bool mixerAvailable,
        bool sessionReadFailed,
        IReadOnlyList<AudioSessionRecord> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);

        if (!probeAttempted)
        {
            return AudioSessionEnumerationCompleteness.NotAttempted;
        }

        if (!mixerAvailable || sessionReadFailed)
        {
            return AudioSessionEnumerationCompleteness.Partial;
        }

        var instanceIds = new HashSet<string>(StringComparer.Ordinal);
        var fingerprints = new HashSet<string>(StringComparer.Ordinal);
        foreach (var session in sessions)
        {
            if (session is null || !IsSessionComplete(session) ||
                !instanceIds.Add(session.SessionInstanceId) || !fingerprints.Add(session.IdentityFingerprint!))
            {
                return AudioSessionEnumerationCompleteness.Partial;
            }
        }

        return AudioSessionEnumerationCompleteness.Complete;
    }

    // Evidence only: not authorization for an action (simulation, freshness and exact identity are separate guards).
    public static bool HasCompleteSessionEvidence(AudioEndpointRecord endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        return endpoint.Kind == AudioEndpointKind.Playback &&
            endpoint.EndpointState == AudioEndpointState.Active &&
            endpoint.SupportsSessionMixer &&
            endpoint.SessionEnumerationCompleteness == AudioSessionEnumerationCompleteness.Complete &&
            endpoint.Sessions is not null &&
            FromProbe(true, true, false, endpoint.Sessions) == AudioSessionEnumerationCompleteness.Complete;
    }
}

public sealed record AudioEndpointRecord : DeviceRecord
{
    public required AudioEndpointKind Kind { get; init; }

    public required AudioEndpointState EndpointState { get; init; }

    public AudioDeviceRoles DefaultRoles { get; init; }

    public bool IsDefault { get; init; }

    public float? Volume { get; init; }

    public bool? Muted { get; init; }

    public bool SupportsSessionMixer { get; init; }

    public AudioSessionEnumerationCompleteness SessionEnumerationCompleteness { get; init; } = AudioSessionEnumerationCompleteness.Unknown;

    public string? InterfaceName { get; init; }

    public string? EnumeratorName { get; init; }

    public IReadOnlyList<AudioSessionRecord> Sessions { get; init; } = [];
}

public sealed record AudioSnapshot
{
    public required DateTimeOffset MeasuredAt { get; init; }

    public required string Source { get; init; }

    public required AudioServiceStatus ServiceStatus { get; init; }

    public IReadOnlyList<AudioEndpointRecord> Endpoints { get; init; } = [];

    public bool PlaybackEndpointsComplete { get; init; } = true;

    public bool CaptureEndpointsComplete { get; init; } = true;

    public bool EnumerationComplete => PlaybackEndpointsComplete && CaptureEndpointsComplete;

    public IReadOnlyList<DeviceIssue> Issues { get; init; } = [];

    public string? LimitationCode { get; init; }
}
