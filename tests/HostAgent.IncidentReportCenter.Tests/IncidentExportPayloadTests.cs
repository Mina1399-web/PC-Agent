using System.Security.Cryptography;
using System.Text;
using HostAgent.IncidentReportCenter;
using Xunit;

namespace HostAgent.IncidentReportCenter.Tests;

public sealed class IncidentExportPayloadTests
{
    [Fact]
    public void Approved_payload_is_exact_canonical_utf8_and_disclosure()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var coordinator = new IncidentExportConsentCoordinator(clock.Read);
        var source = IncidentExportTestData.CreateSource();
        var preparation = coordinator.Prepare(source, ReportLanguage.English, IncidentExportTestData.DestinationA);
        var consent = coordinator.GrantConsent(preparation, IncidentExportTestData.DestinationA);

        var result = coordinator.Confirm(preparation, consent, IncidentExportTestData.DestinationA);

        Assert.Equal(IncidentExportConfirmationStatus.Approved, result.Status);
        var payload = Assert.IsType<IncidentExportApprovedPayload>(result.Payload);
        var expected = Encoding.UTF8.GetBytes(IncidentReportPreviewBuilder.Build(source, ReportLanguage.English, IncidentExportTestData.Now).JsonPreview);
        Assert.Equal(expected, payload.Utf8Bytes.ToArray());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(expected)), payload.PayloadSha256);
        Assert.Equal(IncidentReportPreviewBuilder.FormatVersion, payload.Display.FormatVersion);
        Assert.Equal(ReportLanguage.English, payload.Display.Language);
        Assert.True(payload.Display.ConfirmationRequired);
        Assert.Equal("Synthetic destination: preview only, no filesystem path.", payload.Display.DestinationDisplay);
        Assert.Contains(payload.Display.IncludedFields, field => field.Code == "incident.kind");
        Assert.Contains(payload.Display.ExcludedFields, field => field.Code == "incident.id");
        Assert.DoesNotContain("preview-2", payload.PreparationId, StringComparison.Ordinal);
        Assert.DoesNotContain("saved", payload.Display.Summary.WhatHappened, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Display_and_bytes_are_isolated_from_mutable_input_and_returned_mutations()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var coordinator = new IncidentExportConsentCoordinator(clock.Read);
        var mutable = IncidentExportTestData.CreateSource().Evidence.ToArray();
        var source = IncidentExportTestData.CreateSource() with { Evidence = mutable };
        var preparation = coordinator.Prepare(source, ReportLanguage.Czech, IncidentExportTestData.DestinationA);
        var originalBytes = Encoding.UTF8.GetBytes(preparation.Display.JsonPreview);
        mutable[0] = IncidentExportTestData.CreateEvidence(
            EvidenceKind.ApplicationExit, EvidenceCoverage.Unknown, IncidentExportTestData.Now.AddMinutes(-1), 1);

        var consent = coordinator.GrantConsent(preparation, IncidentExportTestData.DestinationA);
        var result = coordinator.Confirm(preparation, consent, IncidentExportTestData.DestinationA);
        var payload = Assert.IsType<IncidentExportApprovedPayload>(result.Payload);
        var beforeMutation = payload.Utf8Bytes.ToArray();

        Assert.Equal(originalBytes, beforeMutation);
        var returnedCopy = payload.Utf8Bytes.ToArray();
        returnedCopy[0] ^= 0xFF;
        Assert.Equal(beforeMutation, payload.Utf8Bytes.ToArray());
        Assert.Contains("Byl zaznamen", payload.Display.Summary.WhatHappened, StringComparison.Ordinal);
    }

    [Fact]
    public void Approved_display_preserves_exact_language_specific_canonical_json()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var coordinator = new IncidentExportConsentCoordinator(clock.Read);
        var source = IncidentExportTestData.CreateSource();
        var englishPrep = coordinator.Prepare(source, ReportLanguage.English, IncidentExportTestData.DestinationA);
        var englishConsent = coordinator.GrantConsent(englishPrep, IncidentExportTestData.DestinationA);
        var english = coordinator.Confirm(englishPrep, englishConsent, IncidentExportTestData.DestinationA);

        var czechPrep = coordinator.Prepare(source, ReportLanguage.Czech, IncidentExportTestData.DestinationA);
        var czechConsent = coordinator.GrantConsent(czechPrep, IncidentExportTestData.DestinationA);
        var czech = coordinator.Confirm(czechPrep, czechConsent, IncidentExportTestData.DestinationA);

        var englishPayload = Assert.IsType<IncidentExportApprovedPayload>(english.Payload);
        var czechPayload = Assert.IsType<IncidentExportApprovedPayload>(czech.Payload);
        Assert.Equal(Encoding.UTF8.GetBytes(IncidentReportPreviewBuilder.Build(source, ReportLanguage.English, IncidentExportTestData.Now).JsonPreview), englishPayload.Utf8Bytes.ToArray());
        Assert.Equal(Encoding.UTF8.GetBytes(IncidentReportPreviewBuilder.Build(source, ReportLanguage.Czech, IncidentExportTestData.Now).JsonPreview), czechPayload.Utf8Bytes.ToArray());
        Assert.Equal(Encoding.UTF8.GetString(englishPayload.Utf8Bytes.AsSpan()), englishPayload.Display.JsonPreview);
        Assert.Equal(Encoding.UTF8.GetString(czechPayload.Utf8Bytes.AsSpan()), czechPayload.Display.JsonPreview);
        Assert.NotEqual(englishPayload.Display.Summary.WhatHappened, czechPayload.Display.Summary.WhatHappened);
        Assert.Equal(ReportLanguage.Czech, czechPayload.Display.Language);
    }

    [Fact]
    public void Approved_payload_omits_raw_identifiers_names_descriptions_and_paths()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var coordinator = new IncidentExportConsentCoordinator(clock.Read);
        var source = IncidentExportTestData.CreateSource() with
        {
            UntrustedIncidentId = IncidentExportTestData.Sentinel,
            UntrustedCorrelationKey = IncidentExportTestData.Sentinel,
            UntrustedMachineName = IncidentExportTestData.Sentinel,
            UntrustedUserName = IncidentExportTestData.Sentinel,
            UntrustedRawDescription = IncidentExportTestData.Sentinel,
            UntrustedRawJson = IncidentExportTestData.Sentinel,
            UntrustedSourcePath = IncidentExportTestData.Sentinel,
            Evidence =
            [
                IncidentExportTestData.CreateEvidence(
                    EvidenceKind.DiskFreeSpace, EvidenceCoverage.Complete,
                    IncidentExportTestData.Now.AddMinutes(-1), 12, IncidentExportTestData.Sentinel)
            ]
        };
        var preparation = coordinator.Prepare(source, ReportLanguage.English, IncidentExportTestData.DestinationA);
        var consent = coordinator.GrantConsent(preparation, IncidentExportTestData.DestinationA);
        var result = coordinator.Confirm(preparation, consent, IncidentExportTestData.DestinationA);
        var payload = Assert.IsType<IncidentExportApprovedPayload>(result.Payload);
        var allText = string.Join(
            Environment.NewLine,
            Encoding.UTF8.GetString(payload.Utf8Bytes.AsSpan()),
            payload.PayloadSha256,
            payload.PreparationId,
            payload.Display.DestinationDisplay,
            string.Join(Environment.NewLine, payload.Display.IncludedFields.Select(field => $"{field.Name}: {field.Value}: {field.Reason}")),
            string.Join(Environment.NewLine, payload.Display.ExcludedFields.Select(field => $"{field.Name}: {field.Reason}")),
            payload.Display.Summary.WhatHappened,
            payload.Display.Summary.ObservedFacts,
            payload.Display.Summary.InferredCause,
            payload.Display.Summary.Confidence,
            payload.Display.Summary.Freshness,
            payload.Display.Summary.Time,
            payload.Display.Summary.Limitations,
            payload.Display.Summary.Severity,
            payload.Display.Summary.Impact,
            payload.Display.Summary.RecommendedNextStep);

        Assert.DoesNotContain(IncidentExportTestData.Sentinel, allText, StringComparison.Ordinal);
    }
}
