using HostAgent.PowerDiagnostics.Models;

namespace HostAgent.PowerDiagnostics.Providers;

public static class PowerCfgVerifier
{
    public static async Task<PowerCfgVerificationSnapshot> VerifyAsync(
        PowerDiagnosticsSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.IsSimulated)
            return PowerCfgVerificationSnapshot.NotRun("simulated");
        if (snapshot.RunState != DiagnosticsRunState.Succeeded)
            return new PowerCfgVerificationSnapshot(PowerCfgVerificationStatus.Unavailable, [], snapshot.ErrorCode);

        var probe = await PowerCfgProbe.ReadAsync(cancellationToken).ConfigureAwait(false);
        var failures = probe.Failures;
        if (failures.Count > 0)
            return new PowerCfgVerificationSnapshot(PowerCfgVerificationStatus.Unavailable, [], string.Join("; ", failures));

        return Compare(snapshot, probe);
    }

    internal static PowerCfgVerificationSnapshot Compare(PowerDiagnosticsSnapshot snapshot, PowerCfgRaw probe)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(probe);

        if (probe.Failures.Count > 0)
            return new PowerCfgVerificationSnapshot(PowerCfgVerificationStatus.Unavailable, [], string.Join("; ", probe.Failures));

        var differences = new List<string>();

        if (probe.GetActiveSchemeSucceeded)
        {
            if (snapshot.PowerPlan.SchemeGuid is null)
                differences.Add("active_scheme_missing");
            else if (probe.ActiveSchemeGuid != snapshot.PowerPlan.SchemeGuid)
                differences.Add("active_scheme_mismatch");
        }

        if (probe.QuerySucceeded)
        {
            CompareTimeout("sleep_ac", snapshot.PowerPlan.AcSleepTimeout, probe.AcSleepSeconds, differences);
            CompareTimeout("sleep_dc", snapshot.PowerPlan.DcSleepTimeout, probe.DcSleepSeconds, differences);
            CompareTimeout("display_ac", snapshot.PowerPlan.AcDisplayTimeout, probe.AcDisplaySeconds, differences);
            CompareTimeout("display_dc", snapshot.PowerPlan.DcDisplayTimeout, probe.DcDisplaySeconds, differences);
        }

        if (probe.AvailabilitySucceeded)
        {
            var available = new HashSet<string>(probe.AvailableSleepStates, StringComparer.OrdinalIgnoreCase);
            CompareFlag("standby_s1", snapshot.SleepCapabilities.StandbyS1, available.Contains("S1"), differences);
            CompareFlag("standby_s2", snapshot.SleepCapabilities.StandbyS2, available.Contains("S2"), differences);
            CompareFlag("standby_s3", snapshot.SleepCapabilities.StandbyS3, available.Contains("S3"), differences);
            var apiHibernate = snapshot.SleepCapabilities.HibernateAvailability switch
            {
                HibernateAvailability.Available => (bool?)true,
                HibernateAvailability.Disabled or HibernateAvailability.Unsupported => (bool?)false,
                _ => null
            };
            CompareFlag("hibernate", apiHibernate, available.Contains("Hibernate"), differences);
            CompareFlag("modern_standby", snapshot.SleepCapabilities.ModernStandbySupported, available.Contains("S0"), differences);
        }

        return differences.Count == 0
            ? new PowerCfgVerificationSnapshot(PowerCfgVerificationStatus.Match, [], null)
            : new PowerCfgVerificationSnapshot(PowerCfgVerificationStatus.Mismatch, differences, null);
    }

    private static void CompareTimeout(
        string label,
        PowerTimeout apiTimeout,
        uint? windowsSeconds,
        List<string> differences)
    {
        if (windowsSeconds is null)
            return;

        bool matches = apiTimeout.Kind switch
        {
            PowerTimeoutKind.Never => windowsSeconds.Value == 0,
            PowerTimeoutKind.Timed when apiTimeout.Duration is not null =>
                windowsSeconds.Value == (uint)Math.Round(apiTimeout.Duration.Value.TotalSeconds),
            PowerTimeoutKind.Unknown or PowerTimeoutKind.Unavailable => false,
            _ => false
        };
        if (!matches)
            differences.Add(label + "_mismatch");
    }

    private static void CompareFlag(string label, bool? apiValue, bool windowsValue, List<string> differences)
    {
        if (apiValue is null || apiValue.Value != windowsValue)
            differences.Add(label + "_mismatch");
    }
}
