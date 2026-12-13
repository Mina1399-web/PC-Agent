using System;
using HostAgent.Core.Models.Incidents;
using HostAgent.Core.Models.Remediation;
using HostAgent.Infrastructure.Collectors;

namespace HostAgent.Desktop;

internal static class ProcessIdentityReadbackText
{
    internal static ProcessIdentityReadback? ObserveAfterConfirmedTermination(
        bool actionConfirmed,
        Guid requestId,
        HelperOperation operation,
        string incidentId,
        int? processId,
        long? startTimeUtcTicks,
        DateTimeOffset actionCompletedAtUtc,
        IProcessIdentityReadbackReader reader)
    {
        if (!actionConfirmed || requestId == Guid.Empty || operation != HelperOperation.TerminateProcess
            || processId is not { } pid || startTimeUtcTicks is not { } startTicks)
            return null;

        try { return reader.Observe(requestId, operation, incidentId, pid, startTicks, actionCompletedAtUtc); }
        catch { return null; }
    }

    internal static string Describe(
        ProcessIdentityReadback? readback,
        Guid requestId,
        HelperOperation operation,
        string incidentId,
        int processId,
        long startTimeUtcTicks,
        DateTimeOffset nowUtc,
        DesktopLocalization localization)
    {
        if (readback is null || !readback.IsValidFor(requestId, operation, incidentId, processId, startTimeUtcTicks, nowUtc))
            return localization.Text("ProcessIdentityReadbackUnavailable");

        return readback.State switch
        {
            ProcessIdentityReadbackState.Present => localization.Text("ProcessIdentityStillPresentAfterAction"),
            ProcessIdentityReadbackState.OriginalIdentityNotObserved => localization.Text("ProcessIdentityNotObservedAfterAction"),
            ProcessIdentityReadbackState.Unknown when readback.Reason == "access_denied" =>
                localization.Text("ProcessIdentityReadbackAccessDenied"),
            _ => localization.Text("ProcessIdentityReadbackUnavailable")
        };
    }
}
