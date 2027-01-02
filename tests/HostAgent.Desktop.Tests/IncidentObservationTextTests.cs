using System.Globalization;
using HostAgent.Core.Dashboard;
using HostAgent.Desktop;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class IncidentObservationTextTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 27, 14, 23, 45, TimeSpan.FromHours(3));

    private static ViewIncident Service(string? name) =>
        new("11111111111111111111111111111111", "Active", "service_crash", 78, "High", At, 1)
        { AffectedService = name };

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public void Service_rows_display_only_recorded_safe_names_and_actual_local_observation_time(string cultureName)
    {
        var culture = CultureInfo.GetCultureInfo(cultureName);
        var converter = new IncidentObservationConverter();
        var first = (string)converter.Convert(Service("Spooler"), typeof(string), null!, culture);
        var second = (string)converter.Convert(Service("HostAgent.Helper"), typeof(string), null!, culture);
        Assert.NotEqual(first, second);
        Assert.Contains("Spooler", first);
        Assert.Contains("HostAgent.Helper", second);
        Assert.Contains(DesktopLocalization.FormatLocalTimestamp(At, culture), first);
        var unavailable = DesktopLocalization.Text(culture, "IncidentServiceIdentityUnknown");
        foreach (var name in new string?[] { null, "", @"C:\PRIVATE_SENTINEL", @"PRIVATE_SENTINEL\Other", new string('A', 129), "name\nother" })
        {
            var incident = Service(name);
            Assert.Null(IncidentObservationText.RecordedServiceName(incident));
            Assert.Contains(unavailable, IncidentObservationText.FormatRow(incident, culture));
            Assert.Contains(unavailable, IncidentObservationText.FormatServiceIdentity(incident, culture));
            Assert.DoesNotContain("PRIVATE_SENTINEL", IncidentObservationText.FormatRow(incident, culture));
        }
        var nonService = Service("PRIVATE_SENTINEL") with { Code = "other_diagnosis" };
        Assert.DoesNotContain("PRIVATE_SENTINEL", IncidentObservationText.FormatRow(nonService, culture));
        Assert.Empty(IncidentObservationText.FormatServiceIdentity(nonService, culture));
    }

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public void Unclassified_and_service_evidence_never_invents_meaning_from_numeric_value_or_raw_source(string cultureName)
    {
        var culture = CultureInfo.GetCultureInfo(cultureName);
        var unknown = Service(null) with { Code = "other_diagnosis" };
        var classification = new IncidentClassificationConverter();
        Assert.Equal(DesktopLocalization.Text(culture, "IncidentUnclassifiedScoreUnavailable"),
            classification.Convert(unknown, typeof(string), null!, culture));
        foreach (var incident in new[] { unknown, unknown with { Code = "adaptive_metric_deviation" }, Service("Spooler") })
        {
            var raw = IncidentObservationText.FormatEvidence(incident,
                new ViewEvidence("PRIVATE_SENTINEL", 1073770802, At), culture);
            Assert.DoesNotContain("PRIVATE_SENTINEL", raw);
            Assert.DoesNotContain("1073770802", raw);
            Assert.Contains(DesktopLocalization.Text(culture, "Diagnostics"), raw);
            Assert.Contains(At.ToUniversalTime().ToString("g", culture) + " UTC", raw);
            var service = IncidentObservationText.FormatEvidence(incident, new ViewEvidence("service", null, At), culture);
            Assert.Contains(DesktopLocalization.Text(culture, "ProcessesAndServices"), service);
            Assert.DoesNotContain(" / — / ", service);
        }
        var known = unknown with { Code = "memory_pressure" };
        Assert.Contains("42", IncidentObservationText.FormatEvidence(known, new ViewEvidence("memory", 42, At), culture));
    }

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public void Local_timestamp_display_preserves_instant_and_offset_and_null_is_unavailable(string cultureName)
    {
        var culture = CultureInfo.GetCultureInfo(cultureName);
        var converter = new IncidentLocalTimeConverter();
        var local = At.ToLocalTime();
        Assert.Equal(local.ToString("G", culture) + " " + local.ToString("zzz", culture),
            converter.Convert(At, typeof(string), null!, culture));
        Assert.Equal(converter.Convert(At, typeof(string), null!, culture),
            converter.Convert(At.ToUniversalTime(), typeof(string), null!, culture));
        Assert.Equal("—", converter.Convert(null!, typeof(string), null!, culture));
    }
}