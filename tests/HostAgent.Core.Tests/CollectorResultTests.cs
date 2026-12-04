using System.Text.Json;
using HostAgent.Core.Models.Telemetry;
using Xunit;

namespace HostAgent.Core.Tests;

public sealed class CollectorResultTests
{
    private static readonly DateTimeOffset SampleTime =
        new(2026, 10, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Unavailable_result_has_no_fabricated_payload_and_preserves_failure_code()
    {
        var result = CollectorResult<SystemTelemetry>.Unavailable(
            "system",
            SampleTime,
            "access_denied");

        Assert.Equal(CollectorStatus.Unavailable, result.Status);
        Assert.Null(result.Value);
        Assert.Equal("access_denied", result.ErrorCode);
        Assert.Equal(SampleTime, result.SampledAtUtc);
    }

    [Fact]
    public void Unavailable_result_can_preserve_bounded_warning_codes()
    {
        var result = CollectorResult<SystemTelemetry>.Unavailable(
            "event-log",
            SampleTime,
            "event_logs_access_denied",
            ["event_log_system_access_denied", "event_log_application_access_denied",
             "event_log_system_access_denied", ""]);

        Assert.Equal(CollectorStatus.Unavailable, result.Status);
        Assert.Equal("event_logs_access_denied", result.ErrorCode);
        Assert.Equal(
            new[] { "event_log_system_access_denied", "event_log_application_access_denied" },
            result.Warnings);
    }

    [Fact]
    public void Partial_result_keeps_available_data_and_marks_degraded_fields()
    {
        var telemetry = new SystemTelemetry(
            "Windows",
            "10.0.26220",
            "build-26220",
            SampleTime.AddMinutes(-15),
            TimeSpan.FromMinutes(15),
            null);

        var result = CollectorResult<SystemTelemetry>.Partial(
            "system",
            SampleTime,
            telemetry,
            ["shutdown_history_unavailable"]);

        Assert.Equal(CollectorStatus.Partial, result.Status);
        Assert.Same(telemetry, result.Value);
        Assert.Contains("shutdown_history_unavailable", result.Warnings);
        Assert.Null(result.ErrorCode);
    }

    [Fact]
    public void Provenance_exposes_source_age_freshness_and_invalidity_without_changing_result()
    {
        var result = CollectorResult<SystemTelemetry>.Unavailable(
            "system",
            SampleTime,
            "access_denied");

        Assert.Equal("system", result.Provenance.Source);
        Assert.Equal(SampleTime, result.Provenance.ObservedAtUtc);
        Assert.Equal("unavailable", result.Provenance.Status);
        Assert.Equal("access_denied", result.Provenance.InvalidityReason);
        Assert.Equal(TimeSpan.FromMinutes(5), result.Provenance.AgeAt(SampleTime.AddMinutes(5)));
        Assert.Equal(
            EvidenceFreshness.Unknown,
            result.Provenance.FreshnessAt(SampleTime.AddMinutes(5), TimeSpan.FromMinutes(3)));
    }

    [Fact]
    public void Provenance_does_not_call_future_evidence_current()
    {
        var result = CollectorResult<SystemTelemetry>.Success(
            "system",
            SampleTime.AddMinutes(1),
            new SystemTelemetry("Windows", "10.0", "build", SampleTime, TimeSpan.Zero, null));

        Assert.Equal(
            EvidenceFreshness.Future,
            result.Provenance.FreshnessAt(SampleTime, TimeSpan.FromMinutes(3)));
    }

    [Fact]
    public void Additive_provenance_in_v1_payload_remains_readable_by_legacy_reader()
    {
        var result = CollectorResult<SystemTelemetry>.Success(
            "system",
            SampleTime,
            new SystemTelemetry("Windows", "10.0", "build", SampleTime, TimeSpan.Zero, null));

        var payload = JsonSerializer.Serialize(result);
        using var document = JsonDocument.Parse(payload);
        Assert.True(document.RootElement.TryGetProperty("Provenance", out var provenance));
        Assert.Equal("system", provenance.GetProperty("Source").GetString());

        var legacy = JsonSerializer.Deserialize<LegacyV1Payload<SystemTelemetry>>(payload);
        Assert.NotNull(legacy);
        Assert.Equal(result.Value, legacy!.Value);
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("failed")]
    [InlineData("unknown")]
    public void Non_usable_provenance_never_becomes_current_while_recent(
        string status)
    {
        var provenance = new EvidenceProvenance(
            "system",
            SampleTime,
            status,
            "not_usable");

        Assert.Equal(
            EvidenceFreshness.Unknown,
            provenance.FreshnessAt(SampleTime.AddSeconds(1), TimeSpan.FromMinutes(3)));
    }

    [Fact]
    public void Missing_timestamp_has_unknown_freshness()
    {
        var provenance = new EvidenceProvenance("system", null, "available", null);

        Assert.Null(provenance.AgeAt(SampleTime));
        Assert.Equal(
            EvidenceFreshness.Unknown,
            provenance.FreshnessAt(SampleTime, TimeSpan.FromMinutes(3)));
    }

    [Theory]
    [InlineData("available")]
    [InlineData("partial")]
    public void Usable_recent_provenance_is_current(string status)
    {
        var provenance = new EvidenceProvenance("system", SampleTime, status, null);

        Assert.Equal(
            EvidenceFreshness.Current,
            provenance.FreshnessAt(SampleTime.AddSeconds(1), TimeSpan.FromMinutes(3)));
    }

    private sealed record LegacyV1Payload<T>(T Value) where T : class;
}
