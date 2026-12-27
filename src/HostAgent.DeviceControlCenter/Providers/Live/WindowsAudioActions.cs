using System.Globalization;
using System.Runtime.InteropServices;
using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Services;

namespace HostAgent.DeviceControlCenter.Providers.Live;

public sealed partial class WindowsAudioProvider
{
    public Task<OperationResult> SetEndpointVolumeAsync(string endpointId, string? expectedFingerprint, float volume, CancellationToken cancellationToken)
    {
        var guard = new OperationGuard("ActionAudioVolumeSet", endpointId, expectedFingerprint, IsSimulated, false, true, timeProvider);
        if (!float.IsFinite(volume) || volume is < 0f or > 1f)
        {
            return Task.FromResult(OperationRunner.Result(guard, OperationOutcome.Rejected, "ErrInvalidValue"));
        }

        return OperationRunner.ExecuteAsync(
            guard,
            token => Task.Run(() => ReadCore(token, endpointId, includeSessions: false), token),
            snapshot => LocateActivePlaybackEndpoint(snapshot, endpointId),
            (snapshot, lookup, token) => Task.Run(() => WriteEndpointVolume(endpointId, lookup.CurrentFingerprint, volume, token), token),
            (snapshot, lookup) => VerifyEndpointVolume(snapshot, endpointId, lookup.CurrentFingerprint, volume),
            cancellationToken);
    }

    public Task<OperationResult> SetEndpointMuteAsync(string endpointId, string? expectedFingerprint, bool muted, CancellationToken cancellationToken)
    {
        var guard = new OperationGuard("ActionAudioMuteSet", endpointId, expectedFingerprint, IsSimulated, false, true, timeProvider);
        return OperationRunner.ExecuteAsync(
            guard,
            token => Task.Run(() => ReadCore(token, endpointId, includeSessions: false), token),
            snapshot => LocateActivePlaybackEndpoint(snapshot, endpointId),
            (snapshot, lookup, token) => Task.Run(() => WriteEndpointMute(endpointId, lookup.CurrentFingerprint, muted, token), token),
            (snapshot, lookup) => VerifyEndpointMute(snapshot, endpointId, lookup.CurrentFingerprint, muted),
            cancellationToken);
    }

    public Task<OperationResult> SetSessionVolumeAsync(string endpointId, string sessionInstanceId, string? expectedFingerprint, float volume, CancellationToken cancellationToken)
    {
        var guard = new OperationGuard("ActionAudioSessionVolumeSet", $"{endpointId}#{sessionInstanceId}", expectedFingerprint, IsSimulated, false, true, timeProvider);
        if (!float.IsFinite(volume) || volume is < 0f or > 1f)
        {
            return Task.FromResult(OperationRunner.Result(guard, OperationOutcome.Rejected, "ErrInvalidValue"));
        }

        return OperationRunner.ExecuteAsync(
            guard,
            token => Task.Run(() => ReadCore(token, endpointId, includeSessions: true), token),
            snapshot => LocateSession(snapshot, endpointId, sessionInstanceId),
            (snapshot, lookup, token) => Task.Run(() => WriteSessionVolume(endpointId, sessionInstanceId, lookup.CurrentFingerprint, volume, token), token),
            (snapshot, lookup) => VerifySessionVolume(snapshot, endpointId, sessionInstanceId, lookup.CurrentFingerprint, volume),
            cancellationToken);
    }

    public Task<OperationResult> SetSessionMuteAsync(string endpointId, string sessionInstanceId, string? expectedFingerprint, bool muted, CancellationToken cancellationToken)
    {
        var guard = new OperationGuard("ActionAudioSessionMuteSet", $"{endpointId}#{sessionInstanceId}", expectedFingerprint, IsSimulated, false, true, timeProvider);
        return OperationRunner.ExecuteAsync(
            guard,
            token => Task.Run(() => ReadCore(token, endpointId, includeSessions: true), token),
            snapshot => LocateSession(snapshot, endpointId, sessionInstanceId),
            (snapshot, lookup, token) => Task.Run(() => WriteSessionMute(endpointId, sessionInstanceId, lookup.CurrentFingerprint, muted, token), token),
            (snapshot, lookup) => VerifySessionMute(snapshot, endpointId, sessionInstanceId, lookup.CurrentFingerprint, muted),
            cancellationToken);
    }

    public async Task<OperationResult> SetDefaultEndpointAsync(string endpointId, string? expectedFingerprint, bool confirmed, CancellationToken cancellationToken)
    {
        var guard = new OperationGuard("ActionAudioDefaultSet", endpointId, expectedFingerprint, IsSimulated, true, confirmed, timeProvider);
        if (!confirmed)
        {
            return OperationRunner.Result(guard, OperationOutcome.ConfirmationRequired, "ErrConfirmationRequired");
        }

        try
        {
            var snapshot = await Task.Run(() => ReadCore(cancellationToken, endpointId, includeSessions: false), cancellationToken).ConfigureAwait(false);
            var lookup = LocateEndpoint(snapshot, endpointId);
            if (!lookup.Found)
            {
                return OperationRunner.Result(guard, lookup.FailureOutcome, lookup.FailureMessageCode ?? "ErrIdentityMismatch");
            }

            if (OperationRunner.FingerprintMismatch(expectedFingerprint, lookup.CurrentFingerprint))
            {
                return OperationRunner.Result(guard, OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
            }

            var dialog = await systemLauncher.OpenAsync("ActionAudioDefaultSet", endpointId, SystemLaunchTarget.SoundSettings, null, cancellationToken).ConfigureAwait(false);
            return dialog.IsAccepted
                ? OperationRunner.Result(guard, OperationOutcome.Accepted, "AudioSetDefaultUnsupported", "system_dialog_opened")
                : dialog with { ActionCode = guard.ActionCode, TargetId = guard.TargetId };
        }
        catch (OperationCanceledException)
        {
            return OperationRunner.Result(guard, OperationOutcome.Cancelled, "OpCancelled");
        }
        catch (Exception exception)
        {
            return OperationRunner.Result(guard, OperationOutcome.Failed, WindowsNativeHelpers.IsAccessDenied(exception) ? "ErrAccessDenied" : "ErrApiFailure", exception.GetType().Name);
        }
    }

    public Task<OperationResult> OpenSoundSettingsAsync(CancellationToken cancellationToken) =>
        systemLauncher.OpenAsync("ActionOpenSystemDialog", "sound-settings", SystemLaunchTarget.SoundSettings, null, cancellationToken);

    internal static OperationTargetLookup LocateEndpoint(AudioSnapshot snapshot, string endpointId)
    {
        var matches = snapshot.Endpoints
            .Where(candidate => string.Equals(candidate.Identity.StableId, endpointId, StringComparison.Ordinal))
            .ToArray();
        return matches.Length switch
        {
            0 => new OperationTargetLookup(false),
            > 1 => new OperationTargetLookup(false, FailureOutcome: OperationOutcome.Rejected, FailureMessageCode: "ErrAmbiguousIdentity"),
            _ => new OperationTargetLookup(true, matches[0].IdentityFingerprint),
        };
    }

    internal static OperationTargetLookup LocateActivePlaybackEndpoint(AudioSnapshot snapshot, string endpointId)
    {
        if (!snapshot.PlaybackEndpointsComplete)
        {
            return new OperationTargetLookup(false, FailureOutcome: OperationOutcome.Rejected, FailureMessageCode: "ErrEnumerationIncomplete");
        }
        if (snapshot.ServiceStatus != AudioServiceStatus.Running)
            return new OperationTargetLookup(false, FailureOutcome: OperationOutcome.Rejected, FailureMessageCode: "ErrProviderUnavailable");

        var lookup = LocateEndpoint(snapshot, endpointId);
        if (!lookup.Found) return lookup;
        var endpoint = snapshot.Endpoints.Single(candidate =>
            string.Equals(candidate.Identity.StableId, endpointId, StringComparison.Ordinal));
        if (endpoint.Kind != AudioEndpointKind.Playback)
            return new OperationTargetLookup(false, FailureOutcome: OperationOutcome.Rejected, FailureMessageCode: "ErrUnsupportedAction");
        if (endpoint.EndpointState != AudioEndpointState.Active)
            return new OperationTargetLookup(false, FailureOutcome: OperationOutcome.Rejected, FailureMessageCode: "ErrDeviceDisconnected");
        return lookup;
    }

    internal static OperationTargetLookup LocateSession(AudioSnapshot snapshot, string endpointId, string sessionInstanceId)
    {
        if (string.IsNullOrWhiteSpace(sessionInstanceId))
        {
            return new OperationTargetLookup(false);
        }

        var endpoint = snapshot.Endpoints.FirstOrDefault(candidate => candidate.Identity.StableId == endpointId);
        if (endpoint is null)
        {
            return new OperationTargetLookup(false);
        }

        var matches = endpoint.Sessions
            .Where(candidate =>
                !string.IsNullOrWhiteSpace(candidate.SessionInstanceId) &&
                string.Equals(candidate.SessionInstanceId, sessionInstanceId, StringComparison.Ordinal))
            .ToArray();
        return matches.Length switch
        {
            0 => new OperationTargetLookup(false),
            > 1 => new OperationTargetLookup(false, FailureOutcome: OperationOutcome.Rejected, FailureMessageCode: "ErrAmbiguousIdentity"),
            _ => new OperationTargetLookup(true, matches[0].IdentityFingerprint),
        };
    }

    private static OperationWriteAttempt WriteEndpointVolume(
        string endpointId,
        string? expectedFingerprint,
        float volume,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(expectedFingerprint))
        {
            return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        }

        using var endpoint = OpenEndpoint(endpointId);
        if (endpoint.State != AudioEndpointState.Active)
        {
            return new OperationWriteAttempt(OperationOutcome.Rejected, "ErrDeviceDisconnected");
        }

        var currentFingerprint = EndpointFingerprint(endpointId, ReadPropertyString(endpoint.Device, FriendlyNameKey));
        if (!string.Equals(currentFingerprint, expectedFingerprint, StringComparison.Ordinal))
        {
            return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        }

        object? volumeObject = null;
        try
        {
            var volumeId = typeof(IAudioEndpointVolume).GUID;
            if (endpoint.Device.Activate(ref volumeId, ClsCtxInProcServer, IntPtr.Zero, out volumeObject) < 0 ||
                volumeObject is not IAudioEndpointVolume endpointVolume)
            {
                return new OperationWriteAttempt(OperationOutcome.Failed, "ErrApiFailure");
            }

            var context = EmptyContext;
            CheckHr(endpointVolume.SetMasterVolumeLevelScalar(volume, ref context));
            return new OperationWriteAttempt(OperationOutcome.Accepted);
        }
        finally
        {
            ReleaseComObjects(volumeObject);
        }
    }

    private static OperationWriteAttempt WriteEndpointMute(
        string endpointId,
        string? expectedFingerprint,
        bool muted,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(expectedFingerprint))
        {
            return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        }

        using var endpoint = OpenEndpoint(endpointId);
        if (endpoint.State != AudioEndpointState.Active)
        {
            return new OperationWriteAttempt(OperationOutcome.Rejected, "ErrDeviceDisconnected");
        }

        var currentFingerprint = EndpointFingerprint(endpointId, ReadPropertyString(endpoint.Device, FriendlyNameKey));
        if (!string.Equals(currentFingerprint, expectedFingerprint, StringComparison.Ordinal))
        {
            return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        }

        object? volumeObject = null;
        try
        {
            var volumeId = typeof(IAudioEndpointVolume).GUID;
            if (endpoint.Device.Activate(ref volumeId, ClsCtxInProcServer, IntPtr.Zero, out volumeObject) < 0 ||
                volumeObject is not IAudioEndpointVolume endpointVolume)
            {
                return new OperationWriteAttempt(OperationOutcome.Failed, "ErrApiFailure");
            }

            var context = EmptyContext;
            CheckHr(endpointVolume.SetMute(muted, ref context));
            return new OperationWriteAttempt(OperationOutcome.Accepted);
        }
        finally
        {
            ReleaseComObjects(volumeObject);
        }
    }

    private static OperationWriteAttempt WriteSessionVolume(
        string endpointId,
        string sessionInstanceId,
        string? expectedFingerprint,
        float volume,
        CancellationToken cancellationToken) =>
        WriteSessionCore(endpointId, sessionInstanceId, expectedFingerprint, volume, null, cancellationToken);

    private static OperationWriteAttempt WriteSessionMute(
        string endpointId,
        string sessionInstanceId,
        string? expectedFingerprint,
        bool muted,
        CancellationToken cancellationToken) =>
        WriteSessionCore(endpointId, sessionInstanceId, expectedFingerprint, null, muted, cancellationToken);

    private static OperationWriteAttempt WriteSessionCore(
        string endpointId,
        string sessionInstanceId,
        string? expectedFingerprint,
        float? volume,
        bool? mute,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(sessionInstanceId) || string.IsNullOrWhiteSpace(expectedFingerprint))
        {
            return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        }

        using var endpoint = OpenEndpoint(endpointId);
        if (endpoint.State != AudioEndpointState.Active)
        {
            return new OperationWriteAttempt(OperationOutcome.Rejected, "ErrDeviceDisconnected");
        }

        object? managerObject = null;
        IAudioSessionEnumerator? sessions = null;
        IAudioSessionControl? matchedControl = null;
        ISimpleAudioVolume? matchedVolume = null;
        try
        {
            var managerId = typeof(IAudioSessionManager2).GUID;
            if (endpoint.Device.Activate(ref managerId, ClsCtxInProcServer, IntPtr.Zero, out managerObject) < 0 ||
                managerObject is not IAudioSessionManager2 manager ||
                manager.GetSessionEnumerator(out sessions) < 0 ||
                sessions.GetCount(out var count) < 0)
            {
                return new OperationWriteAttempt(OperationOutcome.Failed, "ErrApiFailure");
            }

            var matchCount = 0;
            var matchedState = AudioSessionState.Unknown;
            string? matchedFingerprint = null;
            for (var index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IAudioSessionControl? candidate = null;
                try
                {
                    if (sessions.GetSession(index, out candidate) < 0 ||
                        candidate is not IAudioSessionControl2 control2)
                    {
                        continue;
                    }

                    _ = control2.GetSessionInstanceIdentifier(out var instanceId);
                    if (string.IsNullOrWhiteSpace(instanceId) ||
                        !string.Equals(instanceId, sessionInstanceId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    matchCount++;
                    if (matchCount > 1)
                    {
                        return new OperationWriteAttempt(OperationOutcome.Rejected, "ErrAmbiguousIdentity");
                    }

                    _ = control2.GetState(out var rawState);
                    matchedState = MapSessionState(rawState);
                    _ = control2.GetProcessId(out var processId);
                    var normalizedProcessId = processId > int.MaxValue ? -1 : (int)processId;
                    matchedFingerprint = AudioSessionIdentity.ComputeFingerprint(endpointId, instanceId, normalizedProcessId);
                    matchedControl = candidate;
                    matchedVolume = candidate as ISimpleAudioVolume;
                }
                finally
                {
                    if (!ReferenceEquals(matchedControl, candidate))
                    {
                        ReleaseComObjects(candidate);
                    }
                }
            }

            if (matchCount == 0 || matchedControl is null)
            {
                return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
            }

            if (!string.Equals(matchedFingerprint, expectedFingerprint, StringComparison.Ordinal))
            {
                return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
            }

            if (matchedState is AudioSessionState.Expired or AudioSessionState.Unknown)
            {
                return new OperationWriteAttempt(OperationOutcome.Rejected, "ErrDeviceDisconnected");
            }

            if (matchedVolume is null)
            {
                return new OperationWriteAttempt(OperationOutcome.Unsupported, "ErrUnsupportedAction");
            }

            var context = EmptyContext;
            if (volume is float volumeValue)
            {
                CheckHr(matchedVolume.SetMasterVolume(volumeValue, ref context));
                return new OperationWriteAttempt(OperationOutcome.Accepted);
            }

            if (mute is bool muteValue)
            {
                CheckHr(matchedVolume.SetMute(muteValue, ref context));
                return new OperationWriteAttempt(OperationOutcome.Accepted);
            }

            return new OperationWriteAttempt(OperationOutcome.Rejected, "ErrInvalidValue");
        }
        finally
        {
            ReleaseComObjects(matchedVolume, matchedControl, sessions, managerObject);
        }
    }

    private static EndpointLease OpenEndpoint(string endpointId)
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        IMMDevice? device = null;
        try
        {
            CheckHr(enumerator.GetDevice(endpointId, out device));
            if (device is null)
            {
                throw new COMException("Audio endpoint is unavailable.", unchecked((int)0x80070490));
            }

            CheckHr(device.GetState(out var rawState));
            return new EndpointLease
            {
                Enumerator = enumerator,
                Device = device,
                State = MapEndpointState(rawState),
            };
        }
        catch
        {
            ReleaseComObjects(device, enumerator);
            throw;
        }
    }

    private static string EndpointFingerprint(string endpointId, string? friendlyName) =>
        $"{endpointId}|{(string.IsNullOrWhiteSpace(friendlyName) ? "Audio endpoint" : friendlyName)}";

    private sealed class EndpointLease : IDisposable
    {
        public required IMMDeviceEnumerator Enumerator { get; init; }

        public required IMMDevice Device { get; init; }

        public required AudioEndpointState State { get; init; }

        public void Dispose() => ReleaseComObjects(Device, Enumerator);
    }

    internal static OperationReadback VerifyEndpointVolume(
        AudioSnapshot snapshot,
        string endpointId,
        string? expectedFingerprint,
        float expected,
        DateTimeOffset? now = null)
    {
        if (!snapshot.PlaybackEndpointsComplete)
        {
            return new OperationReadback(false, false, Summary: "unverified", MessageCode: "ErrEnumerationIncomplete");
        }
        if (snapshot.ServiceStatus != AudioServiceStatus.Running)
            return new OperationReadback(false, false, Summary: "unverified", MessageCode: "ErrProviderUnavailable");

        var matches = snapshot.Endpoints
            .Where(candidate => string.Equals(candidate.Identity.StableId, endpointId, StringComparison.Ordinal))
            .ToArray();
        if (matches.Length == 0) return new OperationReadback(false, false);
        if (matches.Length != 1)
            return new OperationReadback(false, false, MessageCode: "ErrAmbiguousIdentity");

        var endpoint = matches[0];

        if (endpoint.Kind != AudioEndpointKind.Playback || endpoint.EndpointState != AudioEndpointState.Active)
        {
            return new OperationReadback(true, false, MessageCode: "ErrDeviceDisconnected");
        }

        if (string.IsNullOrWhiteSpace(expectedFingerprint) ||
            !string.Equals(endpoint.IdentityFingerprint, expectedFingerprint, StringComparison.Ordinal))
        {
            return new OperationReadback(true, false, Summary: "identity_mismatch", MessageCode: "ErrIdentityMismatch");
        }

        var observedAt = snapshot.MeasuredAt;
        var verificationTime = now ?? DateTimeOffset.UtcNow;
        if (observedAt == default || observedAt > verificationTime || verificationTime - observedAt > TimeSpan.FromSeconds(30))
            return new OperationReadback(true, false, Summary: "stale", MessageCode: "ErrStaleData");
        if (!float.IsFinite(expected) || expected is < 0f or > 1f ||
            endpoint.Volume is not float actual || !float.IsFinite(actual) || actual is < 0f or > 1f)
            return new OperationReadback(true, false, Summary: "unverified", MessageCode: "ErrReadbackUnverified");

        var matchesValue = Math.Abs(actual - expected) <= 0.01f;
        return new OperationReadback(
            true,
            matchesValue,
            Summary: endpoint.Volume?.ToString("0.00", CultureInfo.InvariantCulture),
            MessageCode: matchesValue ? null : "ErrReadbackMismatch");
    }

    internal static OperationReadback VerifyEndpointMute(
        AudioSnapshot snapshot,
        string endpointId,
        string? expectedFingerprint,
        bool expected)
    {
        if (!snapshot.PlaybackEndpointsComplete)
        {
            return new OperationReadback(false, false, Summary: "unverified", MessageCode: "ErrEnumerationIncomplete");
        }

        var matchingEndpoints = snapshot.Endpoints
            .Where(candidate => string.Equals(candidate.Identity.StableId, endpointId, StringComparison.Ordinal))
            .ToArray();
        if (matchingEndpoints.Length == 0)
        {
            return new OperationReadback(false, false);
        }
        if (matchingEndpoints.Length != 1)
        {
            return new OperationReadback(false, false, MessageCode: "ErrAmbiguousIdentity");
        }

        var endpoint = matchingEndpoints[0];

        if (endpoint.EndpointState != AudioEndpointState.Active)
        {
            return new OperationReadback(true, false, MessageCode: "ErrDeviceDisconnected");
        }

        if (string.IsNullOrWhiteSpace(expectedFingerprint) ||
            !string.Equals(endpoint.IdentityFingerprint, expectedFingerprint, StringComparison.Ordinal))
        {
            return new OperationReadback(true, false, Summary: "identity_mismatch", MessageCode: "ErrIdentityMismatch");
        }

        var muteMatches = endpoint.Muted == expected;
        return new OperationReadback(true, muteMatches, Summary: endpoint.Muted?.ToString(), MessageCode: muteMatches ? null : "ErrReadbackMismatch");
    }

    internal static OperationReadback VerifySessionVolume(
        AudioSnapshot snapshot,
        string endpointId,
        string sessionInstanceId,
        string? expectedFingerprint,
        float expected)
    {
        var endpoint = snapshot.Endpoints.FirstOrDefault(candidate => candidate.Identity.StableId == endpointId);
        if (endpoint is null)
        {
            return new OperationReadback(false, false);
        }

        if (endpoint.EndpointState != AudioEndpointState.Active)
        {
            return new OperationReadback(true, false, Summary: endpoint.EndpointState.ToString(), MessageCode: "ErrDeviceDisconnected");
        }

        var sessionLookup = FindSessionForReadback(endpoint, sessionInstanceId, expectedFingerprint);
        if (sessionLookup is not null)
        {
            return sessionLookup;
        }

        var session = endpoint.Sessions.Single(candidate =>
            !string.IsNullOrWhiteSpace(candidate.SessionInstanceId) &&
            string.Equals(candidate.SessionInstanceId, sessionInstanceId, StringComparison.Ordinal));
        var matches = session.Volume is float actual && Math.Abs(actual - expected) <= 0.01f;
        return new OperationReadback(
            true,
            matches,
            Summary: session.Volume?.ToString("0.00", CultureInfo.InvariantCulture),
            MessageCode: matches ? null : "ErrReadbackMismatch");
    }

    internal static OperationReadback VerifySessionMute(
        AudioSnapshot snapshot,
        string endpointId,
        string sessionInstanceId,
        string? expectedFingerprint,
        bool expected)
    {
        var endpoint = snapshot.Endpoints.FirstOrDefault(candidate => candidate.Identity.StableId == endpointId);
        if (endpoint is null)
        {
            return new OperationReadback(false, false);
        }

        if (endpoint.EndpointState != AudioEndpointState.Active)
        {
            return new OperationReadback(true, false, Summary: endpoint.EndpointState.ToString(), MessageCode: "ErrDeviceDisconnected");
        }

        var sessionLookup = FindSessionForReadback(endpoint, sessionInstanceId, expectedFingerprint);
        if (sessionLookup is not null)
        {
            return sessionLookup;
        }

        var session = endpoint.Sessions.Single(candidate =>
            !string.IsNullOrWhiteSpace(candidate.SessionInstanceId) &&
            string.Equals(candidate.SessionInstanceId, sessionInstanceId, StringComparison.Ordinal));
        var matches = session.Muted == expected;
        return new OperationReadback(true, matches, Summary: session.Muted?.ToString(), MessageCode: matches ? null : "ErrReadbackMismatch");
    }

    private static OperationReadback? FindSessionForReadback(
        AudioEndpointRecord endpoint,
        string sessionInstanceId,
        string? expectedFingerprint)
    {
        var matches = endpoint.Sessions
            .Where(candidate =>
                !string.IsNullOrWhiteSpace(candidate.SessionInstanceId) &&
                string.Equals(candidate.SessionInstanceId, sessionInstanceId, StringComparison.Ordinal))
            .ToArray();
        if (matches.Length == 0)
        {
            return new OperationReadback(true, false, Summary: "missing", MessageCode: "ErrDeviceDisconnected");
        }

        if (matches.Length > 1)
        {
            return new OperationReadback(true, false, Summary: "ambiguous", MessageCode: "ErrAmbiguousIdentity");
        }

        var session = matches[0];
        if (string.IsNullOrWhiteSpace(expectedFingerprint) ||
            string.IsNullOrWhiteSpace(session.IdentityFingerprint) ||
            !string.Equals(session.IdentityFingerprint, expectedFingerprint, StringComparison.Ordinal))
        {
            return new OperationReadback(true, false, Summary: "identity_mismatch", MessageCode: "ErrIdentityMismatch");
        }

        if (session.State == AudioSessionState.Expired)
        {
            return new OperationReadback(true, false, Summary: "expired", MessageCode: "ErrDeviceDisconnected");
        }

        return null;
    }
}
