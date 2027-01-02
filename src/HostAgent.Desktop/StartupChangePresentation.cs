using System;

namespace HostAgent.Desktop;

// Presentation vocabulary only: no dispatch, authorization or generic operation executor.
internal enum LocalChangeStage { Requested, Cancelled, Consented, Executed, Verified, Refused, Uncertain }
internal sealed record LocalChangePresentation(LocalChangeStage Stage, string DetailKey, DateTimeOffset AtUtc);

internal static class StartupChangePresentation
{
    internal static LocalChangePresentation After(StartupEntryChange outcome, StartupReadback? observation, bool restoring, DateTimeOffset at)
    {
        if (outcome == (restoring ? StartupEntryChange.Restored : StartupEntryChange.Disabled))
            return observation == (restoring ? StartupReadback.ExactPresent : StartupReadback.AbsentWithRecovery)
                ? new(LocalChangeStage.Verified, restoring ? "WinStartupVerifiedRestore" : "WinStartupVerifiedDisable", at)
                : new(LocalChangeStage.Executed, "WinStartupExecutedUnverified", at);
        return outcome switch
        {
            StartupEntryChange.ChangedSincePreview => new(LocalChangeStage.Refused, "WinStartupChangedResult", at),
            StartupEntryChange.NameOccupied => new(LocalChangeStage.Refused, "WinStartupOccupiedResult", at),
            StartupEntryChange.Unsupported => new(LocalChangeStage.Refused, "WinStartupUnsupportedResult", at),
            _ => new(LocalChangeStage.Uncertain, "WinStartupUncertain", at)
        };
    }
}
