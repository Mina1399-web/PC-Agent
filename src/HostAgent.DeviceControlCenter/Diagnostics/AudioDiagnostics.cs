using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Diagnostics;

public static class AudioDiagnostics
{
    public static AudioSnapshot Evaluate(AudioSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var globalIssues = new IssueCollector(snapshot.Issues);
        if (!snapshot.EnumerationComplete)
        {
            globalIssues.Add("IssueAudioEndpointEnumerationIncomplete", IssueSeverity.Warning);
        }
        switch (snapshot.ServiceStatus)
        {
            case AudioServiceStatus.Stopped:
                globalIssues.Add("IssueAudioServiceStopped", IssueSeverity.Error, isBlocking: true);
                break;
            case AudioServiceStatus.AccessDenied:
                globalIssues.Add("IssueAudioServiceAccessDenied", IssueSeverity.Error, isBlocking: true);
                break;
            case AudioServiceStatus.Unknown:
                globalIssues.Add("IssueSourceUnavailable", IssueSeverity.Warning);
                break;
        }

        var endpoints = snapshot.Endpoints.Select(EvaluateEndpoint).ToArray();
        var hasActiveEndpoint = endpoints.Any(endpoint => endpoint.EndpointState == AudioEndpointState.Active);
        if (!hasActiveEndpoint && snapshot.EnumerationComplete)
        {
            globalIssues.Add("IssueAudioNoDevices", IssueSeverity.Warning);
        }

        var hasDefaultPlayback = endpoints.Any(endpoint =>
            endpoint.Kind == AudioEndpointKind.Playback &&
            endpoint.EndpointState == AudioEndpointState.Active &&
            endpoint.IsDefault);

        if (!hasDefaultPlayback && snapshot.PlaybackEndpointsComplete &&
            snapshot.ServiceStatus is AudioServiceStatus.Running or AudioServiceStatus.Unknown)
        {
            globalIssues.Add("IssueAudioNoDefaultOutput", IssueSeverity.Error, isBlocking: true);
        }

        return snapshot with
        {
            Endpoints = endpoints,
            Issues = globalIssues.ToList(),
            LimitationCode = string.IsNullOrWhiteSpace(snapshot.LimitationCode) && !hasDefaultPlayback && snapshot.PlaybackEndpointsComplete
                ? "no_default_output"
                : snapshot.LimitationCode,
        };
    }

    private static AudioEndpointRecord EvaluateEndpoint(AudioEndpointRecord endpoint)
    {
        var issues = new IssueCollector(endpoint.Issues);
        var status = endpoint.EndpointState switch
        {
            AudioEndpointState.Active => DeviceStatus.Available,
            AudioEndpointState.Disabled => DeviceStatus.Unavailable,
            AudioEndpointState.Unplugged => DeviceStatus.Unavailable,
            AudioEndpointState.NotPresent => DeviceStatus.Unavailable,
            AudioEndpointState.Unknown => DeviceStatus.Partial,
            _ => DeviceStatus.Partial,
        };

        switch (endpoint.EndpointState)
        {
            case AudioEndpointState.Disabled:
                issues.Add("IssueAudioEndpointDisabled", IssueSeverity.Warning, endpoint.Identity.StableId);
                break;
            case AudioEndpointState.Unplugged:
                issues.Add("IssueAudioEndpointUnplugged", IssueSeverity.Warning, endpoint.Identity.StableId);
                break;
            case AudioEndpointState.NotPresent:
                issues.Add("IssueSourceUnavailable", IssueSeverity.Warning, endpoint.Identity.StableId);
                break;
            case AudioEndpointState.Unknown:
                issues.Add("IssueSourceUnavailable", IssueSeverity.Warning, endpoint.Identity.StableId);
                break;
        }

        if (endpoint.EndpointState == AudioEndpointState.Active)
        {
            if (endpoint.Volume is null || endpoint.Muted is null)
            {
                status = DeviceStatus.Partial;
                issues.Add("IssueSourceUnavailable", IssueSeverity.Warning, endpoint.Identity.StableId);
            }

            if (endpoint.Kind == AudioEndpointKind.Playback && endpoint.IsDefault && endpoint.Muted == true)
            {
                issues.Add("IssueAudioDefaultOutputMuted", IssueSeverity.Warning, endpoint.Identity.StableId);
            }

            if (endpoint.Kind == AudioEndpointKind.Playback && !endpoint.SupportsSessionMixer)
            {
                if (status == DeviceStatus.Available)
                {
                    status = DeviceStatus.Partial;
                }

                issues.Add("IssueAudioNoSessionMixer", IssueSeverity.Warning, endpoint.Identity.StableId);
            }
        }

        var sessions = endpoint.Sessions.Select(session => EvaluateSession(session, endpoint, issues, ref status)).ToArray();
        return endpoint with
        {
            Status = status,
            Issues = issues.ToList(),
            Sessions = sessions,
        };
    }

    private static AudioSessionRecord EvaluateSession(
        AudioSessionRecord session,
        AudioEndpointRecord endpoint,
        IssueCollector issues,
        ref DeviceStatus status)
    {
        if (session.IsExpired)
        {
            issues.Add("IssueAudioSessionExpired", IssueSeverity.Info, endpoint.Identity.StableId);
        }

        if (session.IsShared)
        {
            issues.Add("IssueAudioSessionShared", IssueSeverity.Info, endpoint.Identity.StableId);
        }

        if (session.Volume is null || session.Muted is null)
        {
            issues.Add("IssueAudioSessionUnavailable", IssueSeverity.Info, endpoint.Identity.StableId);
            if (session.State == AudioSessionState.Active && status == DeviceStatus.Available)
            {
                status = DeviceStatus.Partial;
            }

            return session with { LimitationCode = session.LimitationCode ?? "session_volume_unavailable" };
        }

        return session;
    }
}
