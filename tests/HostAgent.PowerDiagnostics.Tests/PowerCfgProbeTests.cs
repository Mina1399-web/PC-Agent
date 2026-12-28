using HostAgent.PowerDiagnostics.Models;
using HostAgent.PowerDiagnostics.Providers;
using Xunit;

namespace HostAgent.PowerDiagnostics.Tests;

public sealed class PowerCfgProbeTests
{
    private const string ActiveSchemeOutput =
        "Power Scheme GUID: 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c  (Vysoký výkon)\r\n";

    private const string QueryOutput = """
        Power Scheme GUID: 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c  (Vysoký výkon)
          Subgroup GUID: 238c9fa8-0aad-41ed-83f4-97be242c8f20  (Režim spánku)
            Power Setting GUID: 29f6c1db-86da-48c5-9fdb-f2b67b1f44da  (Režim spánku za)
              GUID Alias: STANDBYIDLE
              Minimum Possible Setting: 0x00000000
              Maximum Possible Setting: 0xffffffff
            Current AC Power Setting Index: 0x00000000
            Current DC Power Setting Index: 0x00000000

            Power Setting GUID: 94ac6d29-73ce-41a6-809f-6363ba21b47e  (Umožnit hybridní režim spánku)
              GUID Alias: HYBRIDSLEEP
            Current AC Power Setting Index: 0x00000001
            Current DC Power Setting Index: 0x00000000

            Power Setting GUID: 3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e  (Vypnout obrazovku po)
              GUID Alias: VIDEOIDLE
              Minimum Possible Setting: 0x00000000
              Maximum Possible Setting: 0xffffffff
            Current AC Power Setting Index: 0x00000384
            Current DC Power Setting Index: 0x00000258
        """;

    private static readonly string AvailabilityOutput = """
        The following sleep states are available on this system:
            Standby (S3)

        The following sleep states are not available on this system:
            Standby (S1)
        <TAB>The system firmware does not support this standby state.
            Standby (S2)
        <TAB>The system firmware does not support this standby state.
            Hibernate
        <TAB>Hibernation has not been enabled.
            Standby (S0 Low Power Idle)
        <TAB>The system firmware does not support this standby state.
            Hybrid Sleep
        <TAB>Hibernation is not available.
            Fast Startup
        <TAB>Hibernation is not available.
        """.Replace("<TAB>", "\t", StringComparison.Ordinal);

    [Fact]
    public void Active_scheme_guid_is_parsed()
    {
        Assert.Equal(new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c"), PowerCfgProbe.ParseActiveSchemeGuid(ActiveSchemeOutput));
        Assert.Null(PowerCfgProbe.ParseActiveSchemeGuid("no guid here"));
        Assert.Null(PowerCfgProbe.ParseActiveSchemeGuid(""));
    }

    [Fact]
    public void Query_timeouts_are_parsed_from_correct_setting_blocks()
    {
        var timeouts = PowerCfgProbe.ParseQueryTimeouts(QueryOutput);

        Assert.Equal(0u, timeouts.AcSleepSeconds);
        Assert.Equal(0u, timeouts.DcSleepSeconds);
        Assert.Equal(0x384u, timeouts.AcDisplaySeconds);
        Assert.Equal(0x258u, timeouts.DcDisplaySeconds);
    }

    [Fact]
    public void Sleep_states_are_split_into_available_and_unavailable()
    {
        var states = PowerCfgProbe.ParseSleepStates(AvailabilityOutput);

        Assert.True(states.Parsed);
        Assert.Equal(["S3"], states.Available);
        Assert.Equal(["S1", "S2", "Hibernate", "S0", "HybridSleep", "FastStartup"], states.Unavailable);
    }

    [Fact]
    public void Unrecognized_sleep_state_output_is_not_treated_as_parsed()
    {
        var states = PowerCfgProbe.ParseSleepStates("Unexpected localized output");

        Assert.False(states.Parsed);
        Assert.Empty(states.Available);
        Assert.Empty(states.Unavailable);
    }

    [Fact]
    public void Matching_probe_output_produces_match()
    {
        var snapshot = PowerDiagnosticsEvaluator.Evaluate(
            TestData.Desktop() with { PowerCfg = TestData.MatchingDesktopPowerCfg() }, TestData.Now, "test");

        var verification = PowerCfgVerifier.Compare(snapshot, TestData.MatchingDesktopPowerCfg());

        Assert.Equal(PowerCfgVerificationStatus.Match, verification.Status);
        Assert.Empty(verification.Differences);
    }

    [Fact]
    public void Mismatching_probe_output_reports_all_difference_codes()
    {
        var snapshot = PowerDiagnosticsEvaluator.Evaluate(TestData.Desktop(), TestData.Now, "test");
        var probe = TestData.MatchingDesktopPowerCfg() with
        {
            ActiveSchemeGuid = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e"),
            DcSleepSeconds = 300,
            DcDisplaySeconds = 900,
            AvailableSleepStates = ["S1", "Hibernate"],
            UnavailableSleepStates = ["S2", "S3", "S0"]
        };

        var verification = PowerCfgVerifier.Compare(snapshot, probe);

        Assert.Equal(PowerCfgVerificationStatus.Mismatch, verification.Status);
        Assert.Contains("active_scheme_mismatch", verification.Differences);
        Assert.Contains("sleep_dc_mismatch", verification.Differences);
        Assert.Contains("display_dc_mismatch", verification.Differences);
        Assert.Contains("standby_s1_mismatch", verification.Differences);
        Assert.Contains("standby_s3_mismatch", verification.Differences);
        Assert.Contains("hibernate_mismatch", verification.Differences);
    }

    [Fact]
    public void Probe_failures_produce_unavailable_verification()
    {
        var snapshot = PowerDiagnosticsEvaluator.Evaluate(
            TestData.Desktop() with { PowerCfg = TestData.MatchingDesktopPowerCfg() }, TestData.Now, "test");
        var probe = TestData.MatchingDesktopPowerCfg() with { Failures = ["PowerCfg_timeout"] };

        var verification = PowerCfgVerifier.Compare(snapshot, probe);

        Assert.Equal(PowerCfgVerificationStatus.Unavailable, verification.Status);
        Assert.Contains("PowerCfg_timeout", verification.Detail);
    }

    [Fact]
    public async Task Simulated_snapshot_is_never_verified_against_powercfg()
    {
        var snapshot = PowerDiagnosticsEvaluator.Evaluate(TestData.Desktop(), TestData.Now, "simulated", isSimulated: true);

        var verification = await PowerCfgVerifier.VerifyAsync(snapshot);

        Assert.Equal(PowerCfgVerificationStatus.NotRun, verification.Status);
        Assert.Equal("simulated", verification.Detail);
    }
}
