using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using HostAgent.IncidentReportCenter;
using Xunit;

namespace HostAgent.IncidentReportCenter.Tests;

public sealed class IncidentReportCenterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    private const string Sentinel = "SYNTHETIC-SECRET-OMIT";

    [Fact]
    public void Build_uses_distinct_preview_format_and_allowlisted_fields()
    {
        var preview = BuildDefault();

        using var document = JsonDocument.Parse(preview.JsonPreview);
        var root = document.RootElement;

        Assert.Equal(IncidentReportPreviewBuilder.FormatVersion, root.GetProperty("formatVersion").GetString());
        Assert.Equal("incident-report-center-preview-2", root.GetProperty("formatVersion").GetString());
        Assert.Equal("DiskPressure", root.GetProperty("incident").GetProperty("kind").GetString());
        Assert.Equal("Low", root.GetProperty("diagnosis").GetProperty("confidence").GetString());
        Assert.Equal(2, root.GetProperty("diagnosis").GetProperty("evidenceCount").GetInt32());
        Assert.Equal("syntheticPreviewOnly", root.GetProperty("privacy").GetProperty("destination").GetString());
        Assert.Contains(
            "incident.kind",
            root.GetProperty("privacy").GetProperty("includedFields")
                .EnumerateArray()
                .Select(item => item.GetString()));
    }

    [Fact]
    public void Build_reports_omissions_explicitly()
    {
        var preview = BuildDefault();

        var codes = preview.ExcludedFields.Select(field => field.Code).ToArray();
        Assert.Contains("incident.id", codes);
        Assert.Contains("incident.correlationKey", codes);
        Assert.Contains("host.machineName", codes);
        Assert.Contains("host.userName", codes);
        Assert.Contains("incident.rawDescription", codes);
        Assert.Contains("incident.rawJson", codes);
        Assert.Contains("incident.sourcePath", codes);
        Assert.Contains("evidence.rawMessage", codes);
        Assert.All(preview.ExcludedFields, field => Assert.False(string.IsNullOrWhiteSpace(field.Reason)));
    }

    [Fact]
    public void Build_disclosure_matches_every_emitted_json_field()
    {
        var preview = BuildDefault();
        using var document = JsonDocument.Parse(preview.JsonPreview);
        var root = document.RootElement;

        var emittedFieldPaths = JsonLeafPaths(root, string.Empty)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
        var previewFieldPaths = preview.IncludedFields.Select(field => field.Code)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
        var payloadDisclosure = root.GetProperty("privacy").GetProperty("includedFields")
            .EnumerateArray().Select(value => value.GetString()!)
            .OrderBy(value => value, StringComparer.Ordinal).ToArray();
        var previewOmissions = preview.ExcludedFields.Select(field => field.Code)
            .OrderBy(value => value, StringComparer.Ordinal).ToArray();
        var payloadOmissions = root.GetProperty("privacy").GetProperty("excludedFields")
            .EnumerateArray().Select(value => value.GetProperty("code").GetString()!)
            .OrderBy(value => value, StringComparer.Ordinal).ToArray();

        Assert.Equal(emittedFieldPaths, previewFieldPaths);
        Assert.Equal(emittedFieldPaths, payloadDisclosure);
        Assert.Equal(previewOmissions, payloadOmissions);
        Assert.Contains("diagnosis.inferredCause", previewFieldPaths);
        Assert.Contains("evidence[].coverage", previewFieldPaths);
        Assert.Contains("evidence[].freshness", previewFieldPaths);
        Assert.Contains("evidence[].observedAtUtc", previewFieldPaths);
        Assert.Contains("evidence[].numericValue", previewFieldPaths);
    }

    [Fact]
    public void Build_fails_closed_for_future_evidence()
    {
        var source = CreateSource() with
        {
            Evidence = [CreateEvidence(EvidenceKind.DiskFreeSpace, EvidenceCoverage.Complete, Now.AddMinutes(2), 12)]
        };

        Assert.Throws<ArgumentException>(() => IncidentReportPreviewBuilder.Build(source, ReportLanguage.English, Now));
    }

    [Fact]
    public void Build_fails_closed_for_impossible_numeric_value()
    {
        var source = CreateSource() with
        {
            Evidence = [CreateEvidence(EvidenceKind.DiskFreeSpace, EvidenceCoverage.Complete, Now.AddMinutes(-1), 101)]
        };

        Assert.Throws<ArgumentException>(() => IncidentReportPreviewBuilder.Build(source, ReportLanguage.English, Now));
    }

    [Fact]
    public void Build_fails_closed_for_unknown_evidence_kind()
    {
        var source = CreateSource() with
        {
            Evidence = [CreateEvidence((EvidenceKind)999, EvidenceCoverage.Complete, Now.AddMinutes(-1), null)]
        };

        Assert.Throws<ArgumentException>(() => IncidentReportPreviewBuilder.Build(source, ReportLanguage.English, Now));
    }

    [Fact]
    public void Build_fails_closed_when_untrusted_input_is_too_large()
    {
        var source = CreateSource() with { UntrustedRawJson = new string('x', 2049) };

        Assert.Throws<ArgumentException>(() => IncidentReportPreviewBuilder.Build(source, ReportLanguage.English, Now));
    }

    [Theory]
    [InlineData("UntrustedIncidentId")]
    [InlineData("UntrustedCorrelationKey")]
    [InlineData("UntrustedMachineName")]
    [InlineData("UntrustedUserName")]
    [InlineData("UntrustedRawDescription")]
    [InlineData("UntrustedRawJson")]
    [InlineData("UntrustedSourcePath")]
    public void Build_accepts_each_untrusted_source_field_at_exact_boundary(string propertyName)
    {
        var source = WithUntrustedSourceField(
            CreateSourceWithoutUntrustedText(),
            propertyName,
            new string('x', 2048));

        var preview = IncidentReportPreviewBuilder.Build(source, ReportLanguage.English, Now);

        Assert.Equal(SimulatedSaveOutcome.NotRun, preview.SaveOutcome);
    }

    [Theory]
    [InlineData("UntrustedIncidentId")]
    [InlineData("UntrustedCorrelationKey")]
    [InlineData("UntrustedMachineName")]
    [InlineData("UntrustedUserName")]
    [InlineData("UntrustedRawDescription")]
    [InlineData("UntrustedRawJson")]
    [InlineData("UntrustedSourcePath")]
    public void Build_fails_closed_when_each_untrusted_source_field_exceeds_boundary(string propertyName)
    {
        var source = WithUntrustedSourceField(
            CreateSourceWithoutUntrustedText(),
            propertyName,
            new string('x', 2049));

        Assert.Throws<ArgumentException>(() => IncidentReportPreviewBuilder.Build(source, ReportLanguage.English, Now));
    }

    [Fact]
    public void Build_accepts_evidence_raw_message_at_exact_boundary()
    {
        var source = CreateSourceWithoutUntrustedText() with
        {
            Evidence = [CreateEvidence(EvidenceKind.DiskFreeSpace, EvidenceCoverage.Complete, Now.AddMinutes(-1), 12, new string('x', 2048))]
        };

        var preview = IncidentReportPreviewBuilder.Build(source, ReportLanguage.English, Now);

        Assert.Equal(SimulatedSaveOutcome.NotRun, preview.SaveOutcome);
    }

    [Fact]
    public void Build_fails_closed_when_evidence_raw_message_exceeds_boundary()
    {
        var source = CreateSourceWithoutUntrustedText() with
        {
            Evidence = [CreateEvidence(EvidenceKind.DiskFreeSpace, EvidenceCoverage.Complete, Now.AddMinutes(-1), 12, new string('x', 2049))]
        };

        Assert.Throws<ArgumentException>(() => IncidentReportPreviewBuilder.Build(source, ReportLanguage.English, Now));
    }

    [Fact]
    public void Build_accepts_untrusted_input_at_exact_aggregate_boundary()
    {
        var source = CreateSourceAtUntrustedAggregateBoundary(firstEvidenceMessageLength: 512);

        var preview = IncidentReportPreviewBuilder.Build(source, ReportLanguage.English, Now);

        Assert.Equal(SimulatedSaveOutcome.NotRun, preview.SaveOutcome);
    }

    [Fact]
    public void Build_fails_closed_when_untrusted_input_exceeds_exact_aggregate_boundary()
    {
        var source = CreateSourceAtUntrustedAggregateBoundary(firstEvidenceMessageLength: 513);

        Assert.Throws<ArgumentException>(() => IncidentReportPreviewBuilder.Build(source, ReportLanguage.English, Now));
    }

    [Fact]
    public void Build_fails_closed_when_evidence_count_exceeds_the_bound()
    {
        var evidence = Enumerable.Range(0, 25)
            .Select(index => CreateEvidence(EvidenceKind.ClockSkew, EvidenceCoverage.Complete, Now.AddSeconds(-index), index))
            .ToArray();
        var source = CreateSource() with { Evidence = evidence };

        Assert.Throws<ArgumentException>(() => IncidentReportPreviewBuilder.Build(source, ReportLanguage.English, Now));
    }

    [Fact]
    public void Build_reports_partial_and_stale_evidence()
    {
        var source = CreateSource() with
        {
            Evidence = [CreateEvidence(EvidenceKind.DiskFreeSpace, EvidenceCoverage.Partial, Now.AddMinutes(-20), 9)]
        };

        var preview = IncidentReportPreviewBuilder.Build(source, ReportLanguage.English, Now);

        Assert.Contains("Partial", preview.Summary.ObservedFacts);
        Assert.Contains("Stale", preview.Summary.ObservedFacts);
        Assert.Contains("Partial", preview.IncludedFields.Single(field => field.Code == "diagnosis.coverage").Value);
        Assert.Contains("Stale", preview.IncludedFields.Single(field => field.Code == "diagnosis.freshness").Value);
    }

    [Fact]
    public void Localization_changes_summary_but_not_json()
    {
        var english = BuildDefault(ReportLanguage.English);
        var czech = BuildDefault(ReportLanguage.Czech);
        var german = BuildDefault(ReportLanguage.German);

        Assert.NotEqual(english.Summary.WhatHappened, czech.Summary.WhatHappened);
        Assert.NotEqual(english.Summary.WhatHappened, german.Summary.WhatHappened);
        Assert.Equal(english.JsonPreview, czech.JsonPreview);
        Assert.Equal(english.JsonPreview, german.JsonPreview);
    }

    [Fact]
    public void Build_does_not_leak_raw_untrusted_values()
    {
        var source = CreateSource() with
        {
            UntrustedIncidentId = Sentinel,
            UntrustedCorrelationKey = Sentinel,
            UntrustedMachineName = Sentinel,
            UntrustedUserName = Sentinel,
            UntrustedRawDescription = Sentinel,
            UntrustedRawJson = Sentinel,
            UntrustedSourcePath = Sentinel,
            Evidence = [CreateEvidence(EvidenceKind.DiskFreeSpace, EvidenceCoverage.Complete, Now.AddMinutes(-1), 12, Sentinel)]
        };

        var preview = IncidentReportPreviewBuilder.Build(source, ReportLanguage.English, Now);
        var allText = string.Join(
            Environment.NewLine,
            preview.JsonPreview,
            preview.DestinationDisplay,
            preview.ResultText,
            string.Join(Environment.NewLine, preview.IncludedFields.Select(field => $"{field.Name}: {field.Value}: {field.Reason}")),
            string.Join(Environment.NewLine, preview.ExcludedFields.Select(field => $"{field.Name}: {field.Reason}")),
            preview.Summary.WhatHappened,
            preview.Summary.ObservedFacts,
            preview.Summary.InferredCause,
            preview.Summary.Confidence,
            preview.Summary.Freshness,
            preview.Summary.Time,
            preview.Summary.Limitations,
            preview.Summary.Severity,
            preview.Summary.Impact,
            preview.Summary.RecommendedNextStep
        );

        Assert.DoesNotContain(Sentinel, allText, StringComparison.Ordinal);
    }

    [Fact]
    public void Close_or_exit_does_not_infer_a_cause()
    {
        var source = CreateSource(kind: IncidentKind.ApplicationClosed) with
        {
            Evidence = [CreateEvidence(EvidenceKind.ApplicationExit, EvidenceCoverage.Complete, Now.AddMinutes(-1), null)]
        };

        var preview = IncidentReportPreviewBuilder.Build(source, ReportLanguage.English, Now);

        Assert.Contains("No cause is inferred", preview.Summary.InferredCause, StringComparison.Ordinal);
    }

    [Fact]
    public void Confirmation_and_cancellation_have_simulated_outcomes()
    {
        var preview = BuildDefault();
        var json = preview.JsonPreview;

        Assert.Equal(SimulatedSaveOutcome.NotRun, preview.SaveOutcome);
        Assert.Contains("No result yet", preview.ResultText, StringComparison.Ordinal);

        var confirmed = preview.Confirm(SimulatedSaveOutcome.Success);
        Assert.Equal(SimulatedSaveOutcome.Success, confirmed.SaveOutcome);
        Assert.Contains("No file was written", confirmed.ResultText, StringComparison.Ordinal);
        Assert.Equal(json, confirmed.JsonPreview);

        var failed = preview.Confirm(SimulatedSaveOutcome.Failure);
        Assert.Equal(SimulatedSaveOutcome.Failure, failed.SaveOutcome);
        Assert.Contains("No file was written", failed.ResultText, StringComparison.Ordinal);

        var cancelled = preview.Cancel();
        Assert.Equal(SimulatedSaveOutcome.Cancelled, cancelled.SaveOutcome);
        Assert.Contains("No file was written", cancelled.ResultText, StringComparison.Ordinal);
        Assert.Equal(json, cancelled.JsonPreview);
    }

    private static IncidentReportPreview BuildDefault(ReportLanguage language = ReportLanguage.English)
        => IncidentReportPreviewBuilder.Build(CreateSource(), language, Now);

    private static IEnumerable<string> JsonLeafPaths(JsonElement element, string path)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                var childPath = string.IsNullOrEmpty(path) ? property.Name : path + "." + property.Name;
                foreach (var nested in JsonLeafPaths(property.Value, childPath)) yield return nested;
            }
            yield break;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                foreach (var nested in JsonLeafPaths(item, path + "[]")) yield return nested;
            yield break;
        }

        if (element.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
            yield return path;
    }

    private static IncidentReportSource CreateSourceWithoutUntrustedText()
        => CreateSource() with
        {
            UntrustedIncidentId = null,
            UntrustedCorrelationKey = null,
            UntrustedMachineName = null,
            UntrustedUserName = null,
            UntrustedRawDescription = null,
            UntrustedRawJson = null,
            UntrustedSourcePath = null,
            Evidence = [CreateEvidence(EvidenceKind.DiskFreeSpace, EvidenceCoverage.Complete, Now.AddMinutes(-1), 12)]
        };

    private static IncidentReportSource WithUntrustedSourceField(
        IncidentReportSource source,
        string propertyName,
        string value)
        => propertyName switch
        {
            "UntrustedIncidentId" => source with { UntrustedIncidentId = value },
            "UntrustedCorrelationKey" => source with { UntrustedCorrelationKey = value },
            "UntrustedMachineName" => source with { UntrustedMachineName = value },
            "UntrustedUserName" => source with { UntrustedUserName = value },
            "UntrustedRawDescription" => source with { UntrustedRawDescription = value },
            "UntrustedRawJson" => source with { UntrustedRawJson = value },
            "UntrustedSourcePath" => source with { UntrustedSourcePath = value },
            _ => throw new ArgumentException("The untrusted source field is not recognized.")
        };

    private static IncidentReportSource CreateSourceAtUntrustedAggregateBoundary(int firstEvidenceMessageLength)
        => CreateSourceWithoutUntrustedText() with
        {
            UntrustedIncidentId = new string('i', 2048),
            UntrustedCorrelationKey = new string('c', 2048),
            UntrustedMachineName = new string('m', 2048),
            Evidence =
            [
                CreateEvidence(EvidenceKind.DiskFreeSpace, EvidenceCoverage.Complete, Now.AddMinutes(-4), 12, new string('e', firstEvidenceMessageLength)),
                CreateEvidence(EvidenceKind.MemoryCommit, EvidenceCoverage.Complete, Now.AddMinutes(-3), 50, new string('e', 512)),
                CreateEvidence(EvidenceKind.ServiceState, EvidenceCoverage.Complete, Now.AddMinutes(-2), 1, new string('e', 512)),
                CreateEvidence(EvidenceKind.ClockSkew, EvidenceCoverage.Complete, Now.AddMinutes(-1), 0, new string('e', 512))
            ]
        };

    private static IncidentReportSource CreateSource(IncidentKind kind = IncidentKind.DiskPressure)
        => new(
            kind,
            IncidentSeverity.Warning,
            ReportConfidence.Low,
            RecommendedAction.ReviewLocalLogs,
            ReportImpact.Moderate,
            Now.AddMinutes(-30),
            Now.AddMinutes(-1),
            [
                CreateEvidence(EvidenceKind.DiskFreeSpace, EvidenceCoverage.Complete, Now.AddMinutes(-2), 12),
                CreateEvidence(EvidenceKind.ClockSkew, EvidenceCoverage.Complete, Now.AddMinutes(-1), 0)
            ],
            UntrustedIncidentId: "synthetic-id",
            UntrustedCorrelationKey: "synthetic-correlation",
            UntrustedMachineName: "synthetic-machine",
            UntrustedUserName: "synthetic-user",
            UntrustedRawDescription: "synthetic description",
            UntrustedRawJson: "{}",
            UntrustedSourcePath: "C:\\\\synthetic\\\\path");

    private static IncidentReportEvidence CreateEvidence(
        EvidenceKind kind,
        EvidenceCoverage coverage,
        DateTimeOffset observedAtUtc,
        double? numericValue,
        string? rawMessage = null)
        => new(kind, coverage, observedAtUtc, numericValue, rawMessage);
}
