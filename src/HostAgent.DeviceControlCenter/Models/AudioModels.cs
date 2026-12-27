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

public sealed record AudioEndpointRecord : DeviceRecord
{
    public required AudioEndpointKind Kind { get; init; }

    public required AudioEndpointState EndpointState { get; init; }

    public AudioDeviceRoles DefaultRoles { get; init; }

    public bool IsDefault { get; init; }

    public float? Volume { get; init; }

    public bool? Muted { get; init; }

    public bool SupportsSessionMixer { get; init; }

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
