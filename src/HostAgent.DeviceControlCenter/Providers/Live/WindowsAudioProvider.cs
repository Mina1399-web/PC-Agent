using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Providers.Live;

public sealed partial class WindowsAudioProvider : IAudioProvider
{
    private static readonly PropertyKey FriendlyNameKey = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);
    private static readonly PropertyKey InterfaceFriendlyNameKey = new(new Guid("026e516e-b814-414b-83cd-856d6fef4822"), 2);
    private static readonly PropertyKey EnumeratorNameKey = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 24);
    private readonly ISystemLauncher systemLauncher;
    private readonly TimeProvider timeProvider;

    public WindowsAudioProvider(ISystemLauncher? launcher = null, TimeProvider? clock = null)
    {
        timeProvider = clock ?? TimeProvider.System;
        systemLauncher = launcher ?? new WindowsSystemLauncher(timeProvider);
    }

    public bool IsSimulated => false;

    public Task<AudioSnapshot> ReadAsync(CancellationToken cancellationToken) =>
        Task.Run(() => ReadCore(cancellationToken, null, includeSessions: true), cancellationToken);

    private AudioSnapshot ReadCore(CancellationToken cancellationToken, string? onlyEndpointId, bool includeSessions)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var measuredAt = timeProvider.GetUtcNow();
        try
        {
            IMMDeviceEnumerator? enumerator = null;
            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
                var defaultRoles = ReadDefaultRoles(enumerator);
                var endpoints = new List<AudioEndpointRecord>();
                var playbackEndpointsComplete = true;
                var captureEndpointsComplete = true;
                foreach (var (flow, kind) in new[] { (EDataFlow.Render, AudioEndpointKind.Playback), (EDataFlow.Capture, AudioEndpointKind.Capture) })
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    IMMDeviceCollection? collection = null;
                    try
                    {
                        if (enumerator.EnumAudioEndpoints(flow, DeviceState.MaskAll, out var openedCollection) < 0)
                        {
                            if (flow == EDataFlow.Render) playbackEndpointsComplete = false;
                            else captureEndpointsComplete = false;
                            continue;
                        }

                        collection = openedCollection;
                        CheckHr(collection.GetCount(out var count));
                        for (uint index = 0; index < count; index++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            IMMDevice? device = null;
                            try
                            {
                                if (collection.Item(index, out var openedDevice) < 0)
                                {
                                    if (flow == EDataFlow.Render) playbackEndpointsComplete = false;
                                    else captureEndpointsComplete = false;
                                    continue;
                                }

                                device = openedDevice;
                                CheckHr(device.GetId(out var id));
                                if (onlyEndpointId is not null && !string.Equals(id, onlyEndpointId, StringComparison.Ordinal))
                                {
                                    continue;
                                }

                                endpoints.Add(ReadEndpoint(device, id, flow, kind, index, defaultRoles, includeSessions, measuredAt, cancellationToken));
                            }
                            finally
                            {
                                ReleaseComObjects(device);
                            }
                        }
                    }
                    finally
                    {
                        ReleaseComObjects(collection);
                    }
                }

                return new AudioSnapshot
                {
                    MeasuredAt = measuredAt,
                    Source = "windows-wasapi",
                    ServiceStatus = MapServiceStatus(),
                    Endpoints = endpoints,
                    PlaybackEndpointsComplete = playbackEndpointsComplete,
                    CaptureEndpointsComplete = captureEndpointsComplete,
                };
            }
            finally
            {
                ReleaseComObjects(enumerator);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            var denied = WindowsNativeHelpers.IsAccessDenied(exception) || (exception is COMException com && com.HResult == unchecked((int)0x80070005));
            return new AudioSnapshot
            {
                MeasuredAt = measuredAt,
                Source = "windows-wasapi",
                ServiceStatus = denied ? AudioServiceStatus.AccessDenied : AudioServiceStatus.Unknown,
                Issues = [new DeviceIssue(denied ? "IssueAudioServiceAccessDenied" : "IssueProviderFailed", IssueSeverity.Error, null, true)],
                LimitationCode = denied ? "access_denied" : "provider_failed",
                PlaybackEndpointsComplete = false,
                CaptureEndpointsComplete = false,
            };
        }
    }

    private static AudioEndpointRecord ReadEndpoint(
        IMMDevice device,
        string id,
        EDataFlow flow,
        AudioEndpointKind kind,
        uint index,
        Dictionary<string, AudioDeviceRoles> defaultRoles,
        bool includeSessions,
        DateTimeOffset measuredAt,
        CancellationToken cancellationToken)
    {
        CheckHr(device.GetState(out var state));
        var friendlyName = ReadPropertyString(device, FriendlyNameKey) ?? "Audio endpoint";
        var interfaceName = ReadPropertyString(device, InterfaceFriendlyNameKey);
        var enumeratorName = ReadPropertyString(device, EnumeratorNameKey);
        var roles = defaultRoles.TryGetValue(id, out var foundRoles) ? foundRoles : AudioDeviceRoles.None;
        var endpointState = MapEndpointState(state);
        var volume = TryReadEndpointVolume(device, out var endpointMuted);
        var sessions = Array.Empty<AudioSessionRecord>();
        var supportsMixer = false;
        var sessionCompleteness = AudioSessionEnumerationCompleteness.NotAttempted;
        if (kind == AudioEndpointKind.Playback && endpointState == AudioEndpointState.Active)
        {
            if (includeSessions)
            {
                sessions = ReadSessions(device, id, cancellationToken, out supportsMixer, out sessionCompleteness);
            }
            else
            {
                // Capability discovery is not a session enumeration, even when the mixer exists.
                supportsMixer = TryHasSessionMixer(device);
            }
        }

        _ = flow;
        _ = index;
        return new AudioEndpointRecord
        {
            Identity = new DeviceIdentity("audio-endpoint", id),
            IdentityFingerprint = $"{id}|{friendlyName}",
            DisplayName = friendlyName,
            Status = endpointState == AudioEndpointState.Active ? DeviceStatus.Available : DeviceStatus.Unavailable,
            MeasuredAt = measuredAt,
            Source = "windows-wasapi",
            Kind = kind,
            EndpointState = endpointState,
            DefaultRoles = roles,
            IsDefault = roles != AudioDeviceRoles.None,
            Volume = volume,
            Muted = endpointMuted,
            SupportsSessionMixer = supportsMixer,
            SessionEnumerationCompleteness = sessionCompleteness,
            InterfaceName = interfaceName,
            EnumeratorName = enumeratorName,
            Sessions = sessions,
            LimitationCode = volume is null || endpointMuted is null ? "endpoint_volume_unavailable" : null,
        };
    }

    private static Dictionary<string, AudioDeviceRoles> ReadDefaultRoles(IMMDeviceEnumerator enumerator)
    {
        var rolesById = new Dictionary<string, AudioDeviceRoles>(StringComparer.Ordinal);
        var requests = new[]
        {
            (EDataFlow.Render, ERole.Console, AudioDeviceRoles.Console),
            (EDataFlow.Render, ERole.Multimedia, AudioDeviceRoles.Multimedia),
            (EDataFlow.Render, ERole.Communications, AudioDeviceRoles.Communications),
            (EDataFlow.Capture, ERole.Console, AudioDeviceRoles.Console),
            (EDataFlow.Capture, ERole.Multimedia, AudioDeviceRoles.Multimedia),
            (EDataFlow.Capture, ERole.Communications, AudioDeviceRoles.Communications),
        };

        foreach (var (flow, role, roleFlag) in requests)
        {
            if (enumerator.GetDefaultAudioEndpoint(flow, role, out var endpoint) < 0)
            {
                continue;
            }

            try
            {
                if (endpoint.GetId(out var id) >= 0)
                {
                    rolesById[id] = rolesById.TryGetValue(id, out var existing) ? existing | roleFlag : roleFlag;
                }
            }
            finally
            {
                ReleaseComObjects(endpoint);
            }
        }

        return rolesById;
    }

    private static AudioSessionRecord[] ReadSessions(
        IMMDevice device,
        string endpointId,
        CancellationToken cancellationToken,
        out bool supportsMixer,
        out AudioSessionEnumerationCompleteness completeness)
    {
        var sessions = new List<AudioSessionRecord>();
        var sessionReadFailed = false;
        object? managerObject = null;
        IAudioSessionEnumerator? enumerator = null;
        try
        {
            var managerId = typeof(IAudioSessionManager2).GUID;
            if (!AudioSessionEvidence.IsRequiredReadSuccess(device.Activate(ref managerId, ClsCtxInProcServer, IntPtr.Zero, out managerObject)) ||
                managerObject is not IAudioSessionManager2 manager ||
                !AudioSessionEvidence.IsRequiredReadSuccess(manager.GetSessionEnumerator(out enumerator)) ||
                !AudioSessionEvidence.IsRequiredReadSuccess(enumerator.GetCount(out var count)) || count < 0)
            {
                supportsMixer = false;
                completeness = AudioSessionEnumerationCompleteness.Partial;
                return [];
            }

            supportsMixer = true;
            for (var index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IAudioSessionControl? control = null;
                try
                {
                    if (!AudioSessionEvidence.IsRequiredReadSuccess(enumerator.GetSession(index, out control)) ||
                        control is not IAudioSessionControl2 control2)
                    {
                        sessionReadFailed = true;
                        continue;
                    }

                    var stateKnown = AudioSessionEvidence.IsRequiredReadSuccess(control2.GetState(out var rawState));
                    // A non-S_OK process result is not exact single-process identity evidence.
                    var processIdKnown = AudioSessionEvidence.IsRequiredReadSuccess(control2.GetProcessId(out var processId));
                    var sessionIdKnown = AudioSessionEvidence.IsRequiredReadSuccess(control2.GetSessionIdentifier(out var sessionId)) &&
                        !string.IsNullOrWhiteSpace(sessionId);
                    var instanceKnown = AudioSessionEvidence.IsRequiredReadSuccess(control2.GetSessionInstanceIdentifier(out var instanceId));
                    var groupingKnown = AudioSessionEvidence.IsRequiredReadSuccess(control2.GetGroupingParam(out var groupingId));
                    var isSystemSounds = control2.IsSystemSoundsSession() == 0;
                    var volume = TryReadSessionVolume(control, out var muted, out var limitation, out var isShared);
                    // Preserve the display row with a clearly synthetic fallback, never trust failed native output.
                    var effectiveSessionId = sessionIdKnown ? sessionId! : $"session:{index}";
                    var normalizedProcessId = !processIdKnown || processId > int.MaxValue ? -1 : (int)processId;
                    var effectiveInstanceId = instanceKnown && !string.IsNullOrWhiteSpace(instanceId) ? instanceId : string.Empty;
                    var fingerprint = AudioSessionIdentity.ComputeFingerprint(endpointId, effectiveInstanceId, normalizedProcessId);
                    var mappedState = stateKnown ? MapSessionState(rawState) : AudioSessionState.Unknown;
                    if (!sessionIdKnown || fingerprint is null || mappedState == AudioSessionState.Unknown)
                    {
                        sessionReadFailed = true;
                        limitation = fingerprint is null || !sessionIdKnown
                            ? (string.IsNullOrWhiteSpace(effectiveInstanceId)
                                ? "session_instance_identity_unavailable"
                                : "session_identity_unavailable")
                            : "session_state_unavailable";
                    }
                    // Even an unavailable identity remains useful read-only evidence. Never drop the row.

                    sessions.Add(new AudioSessionRecord
                    {
                        SessionId = effectiveSessionId,
                        SessionInstanceId = effectiveInstanceId,
                        IdentityFingerprint = fingerprint,
                        GroupingId = !groupingKnown || groupingId == Guid.Empty ? null : groupingId.ToString("D", CultureInfo.InvariantCulture),
                        ProcessId = normalizedProcessId,
                        ProcessName = normalizedProcessId >= 0 ? TryGetProcessName(processId) : null,
                        Volume = volume,
                        Muted = muted,
                        State = mappedState,
                        IsSystemSounds = isSystemSounds,
                        IsShared = isShared,
                        LimitationCode = limitation,
                    });
                }
                finally
                {
                    ReleaseComObjects(control);
                }
            }

            var duplicateIds = sessions
                .Where(session => !string.IsNullOrWhiteSpace(session.SessionInstanceId))
                .GroupBy(session => session.SessionInstanceId, StringComparer.Ordinal)
                .Where(group => group.Count() > 1)
                .Select(group => group.Key)
                .ToHashSet(StringComparer.Ordinal);
            if (duplicateIds.Count > 0)
            {
                for (var index = 0; index < sessions.Count; index++)
                {
                    if (duplicateIds.Contains(sessions[index].SessionInstanceId))
                    {
                        sessions[index] = sessions[index] with
                        {
                            IdentityFingerprint = null,
                            LimitationCode = "session_identity_ambiguous",
                        };
                    }
                }
            }

            completeness = AudioSessionEvidence.FromProbe(
                probeAttempted: true,
                mixerAvailable: true,
                sessionReadFailed,
                sessions);

            return sessions.ToArray();
        }
        finally
        {
            ReleaseComObjects(enumerator, managerObject);
        }
    }

    private static float? TryReadSessionVolume(IAudioSessionControl control, out bool? muted, out string? limitation, out bool isShared)
    {
        muted = null;
        limitation = null;
        isShared = false;
        if (control is not ISimpleAudioVolume simpleVolume)
        {
            limitation = "session_control_unavailable";
            return null;
        }

        isShared = true;
        var volumeResult = simpleVolume.GetMasterVolume(out var currentVolume);
        var volume = AudioSessionEvidence.ReadVolumeEvidence(volumeResult, currentVolume);
        if (volume is null)
            limitation = "session_volume_unavailable";

        var muteResult = simpleVolume.GetMute(out var currentMute);
        muted = AudioSessionEvidence.ReadMuteEvidence(muteResult, currentMute);
        if (muted is null)
            limitation ??= "session_mute_unavailable";

        return volume;
    }

    private static bool TryHasSessionMixer(IMMDevice device)
    {
        object? managerObject = null;
        IAudioSessionEnumerator? enumerator = null;
        try
        {
            var managerId = typeof(IAudioSessionManager2).GUID;
            return device.Activate(ref managerId, ClsCtxInProcServer, IntPtr.Zero, out managerObject) >= 0 &&
                managerObject is IAudioSessionManager2 manager &&
                manager.GetSessionEnumerator(out enumerator) >= 0;
        }
        finally
        {
            ReleaseComObjects(enumerator, managerObject);
        }
    }

    private static float? TryReadEndpointVolume(IMMDevice device, out bool? muted)
    {
        muted = null;
        object? volumeObject = null;
        try
        {
            var volumeId = typeof(IAudioEndpointVolume).GUID;
            if (device.Activate(ref volumeId, ClsCtxInProcServer, IntPtr.Zero, out volumeObject) < 0 ||
                volumeObject is not IAudioEndpointVolume endpointVolume ||
                endpointVolume.GetMasterVolumeLevelScalar(out var volume) < 0 ||
                !float.IsFinite(volume) || volume is < 0f or > 1f)
            {
                return null;
            }

            if (endpointVolume.GetMute(out var value) >= 0)
            {
                muted = value;
            }

            return volume;
        }
        finally
        {
            ReleaseComObjects(volumeObject);
        }
    }

    private static string? ReadPropertyString(IMMDevice device, PropertyKey key)
    {
        if (device.OpenPropertyStore(0, out var store) < 0)
        {
            return null;
        }

        var propVariant = default(PropVariant);
        try
        {
            if (store.GetValue(ref key, out propVariant) < 0)
            {
                return null;
            }

            var value = propVariant.VarType == VtLpwstr && propVariant.PointerValue != IntPtr.Zero
                ? Marshal.PtrToStringUni(propVariant.PointerValue)
                : null;
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
        finally
        {
            _ = PropVariantClear(ref propVariant);
            ReleaseComObjects(store);
        }
    }

    private static string? TryGetProcessName(uint processId)
    {
        if (processId == 0 || processId > int.MaxValue)
        {
            return null;
        }

        try
        {
            using var process = Process.GetProcessById((int)processId);
            return string.IsNullOrWhiteSpace(process.ProcessName) ? null : process.ProcessName;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (Win32Exception)
        {
            return null;
        }
    }

    private static AudioEndpointState MapEndpointState(DeviceState state) => state switch
    {
        DeviceState.Active => AudioEndpointState.Active,
        DeviceState.Disabled => AudioEndpointState.Disabled,
        DeviceState.NotPresent => AudioEndpointState.NotPresent,
        DeviceState.Unplugged => AudioEndpointState.Unplugged,
        _ => AudioEndpointState.Unknown,
    };

    private static AudioSessionState MapSessionState(int state) => state switch
    {
        0 => AudioSessionState.Inactive,
        1 => AudioSessionState.Active,
        2 => AudioSessionState.Expired,
        _ => AudioSessionState.Unknown,
    };

    private static AudioServiceStatus MapServiceStatus() => WindowsNativeHelpers.QueryService("Audiosrv") switch
    {
        WindowsServiceState.Running => AudioServiceStatus.Running,
        WindowsServiceState.Stopped or WindowsServiceState.NotFound => AudioServiceStatus.Stopped,
        WindowsServiceState.AccessDenied => AudioServiceStatus.AccessDenied,
        _ => AudioServiceStatus.Unknown,
    };

    private static void CheckHr(int hresult)
    {
        if (hresult < 0)
        {
            throw new COMException("Windows audio API call failed.", hresult);
        }
    }
}
