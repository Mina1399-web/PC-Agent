using HostAgent.IncidentReportCenter;

namespace HostAgent.IncidentReportCenter.Tests;

internal static class IncidentExportTestData
{
    internal static readonly DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    internal const string Sentinel = "SYNTHETIC-SECRET-OMIT";
    internal const string DestinationAToken = "ui-selection-destination-A";
    internal const string DestinationBToken = "ui-selection-destination-B";

    internal static IncidentExportDestinationIdentity DestinationA { get; } =
        IncidentExportDestinationIdentity.FromOpaqueToken(DestinationAToken);

    internal static IncidentExportDestinationIdentity DestinationB { get; } =
        IncidentExportDestinationIdentity.FromOpaqueToken(DestinationBToken);

    internal static IncidentReportSource CreateSource() => new(
        IncidentKind.DiskPressure,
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
        UntrustedSourcePath: "C:\\synthetic\\path");

    internal static IncidentReportPreview BuildExpected(
        ReportLanguage language = ReportLanguage.English,
        IncidentReportSource? source = null) =>
        IncidentReportPreviewBuilder.Build(source ?? CreateSource(), language, Now);

    internal static IncidentReportEvidence CreateEvidence(
        EvidenceKind kind,
        EvidenceCoverage coverage,
        DateTimeOffset observedAtUtc,
        double? numericValue,
        string? rawMessage = null) =>
        new(kind, coverage, observedAtUtc, numericValue, rawMessage);
}

internal sealed class TestClock(DateTimeOffset utcNow)
{
    public DateTimeOffset UtcNow { get; set; } = utcNow;
    public DateTimeOffset Read() => UtcNow;
}
