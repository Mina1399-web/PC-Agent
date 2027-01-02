namespace HostAgent.IncidentReportCenter;

public enum ReportLanguage
{
    English,
    Czech,
    German
}

public enum IncidentKind
{
    ApplicationClosed,
    ServiceUnavailable,
    DiskPressure,
    UnexpectedShutdown,
    UnclassifiedObservation
}

public enum IncidentSeverity
{
    Information,
    Warning,
    High,
    Critical
}

public enum EvidenceKind
{
    ApplicationExit,
    ServiceState,
    DiskFreeSpace,
    MemoryCommit,
    ClockSkew,
    RecordedEvent,
    RecordedObservation
}

public enum EvidenceCoverage
{
    Complete,
    Partial,
    Unknown
}

public enum EvidenceFreshness
{
    Fresh,
    Stale,
    Unknown
}

public enum ReportConfidence
{
    Low,
    Medium,
    High,
    Unknown
}

public enum ReportImpact
{
    None,
    Low,
    Moderate,
    High,
    Unknown
}

public enum RecommendedAction
{
    None,
    ReviewLocalLogs,
    RunDiagnostics,
    ContactSupport
}

public enum SimulatedSaveOutcome
{
    NotRun,
    Success,
    Failure,
    Cancelled
}

public sealed record IncidentReportSource(
    IncidentKind Kind,
    IncidentSeverity Severity,
    ReportConfidence Confidence,
    RecommendedAction RecommendedAction,
    ReportImpact Impact,
    DateTimeOffset OpenedAtUtc,
    DateTimeOffset? ObservedAtUtc,
    IReadOnlyList<IncidentReportEvidence> Evidence,
    string? UntrustedIncidentId = null,
    string? UntrustedCorrelationKey = null,
    string? UntrustedMachineName = null,
    string? UntrustedUserName = null,
    string? UntrustedRawDescription = null,
    string? UntrustedRawJson = null,
    string? UntrustedSourcePath = null);

public sealed record IncidentReportEvidence(
    EvidenceKind Kind,
    EvidenceCoverage Coverage,
    DateTimeOffset ObservedAtUtc,
    double? NumericValue = null,
    string? UntrustedRawMessage = null);

public sealed record IncidentReportSummary(
    string WhatHappened,
    string ObservedFacts,
    string InferredCause,
    string Confidence,
    string Freshness,
    string Time,
    string Limitations,
    string Severity,
    string Impact,
    string RecommendedNextStep);

public sealed record IncidentReportField(
    string Code,
    string Name,
    string Value,
    string Reason);

public sealed record IncidentReportOmission(
    string Code,
    string Name,
    string Reason);

public sealed record IncidentReportPreview(
    string FormatVersion,
    IncidentReportSummary Summary,
    IReadOnlyList<IncidentReportField> IncludedFields,
    IReadOnlyList<IncidentReportOmission> ExcludedFields,
    string JsonPreview,
    string DestinationDisplay,
    bool ConfirmationRequired,
    SimulatedSaveOutcome SaveOutcome,
    string ResultText,
    ReportLanguage Language)
{
    public IncidentReportPreview Confirm(SimulatedSaveOutcome outcome) => outcome switch
    {
        SimulatedSaveOutcome.Success => this with
        {
            SaveOutcome = SimulatedSaveOutcome.Success,
            ResultText = ResultTextFor(SimulatedSaveOutcome.Success)
        },
        SimulatedSaveOutcome.Failure => this with
        {
            SaveOutcome = SimulatedSaveOutcome.Failure,
            ResultText = ResultTextFor(SimulatedSaveOutcome.Failure)
        },
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), "Confirm accepts only simulated success or failure.")
    };

    public IncidentReportPreview Cancel() => this with
    {
        SaveOutcome = SimulatedSaveOutcome.Cancelled,
        ResultText = ResultTextFor(SimulatedSaveOutcome.Cancelled)
    };

    private string ResultTextFor(SimulatedSaveOutcome outcome) => Language switch
    {
        ReportLanguage.Czech => outcome switch
        {
            SimulatedSaveOutcome.Success => "Simulovaný výsledek: potvrzeno. Nebyl zapsán žádný soubor.",
            SimulatedSaveOutcome.Failure => "Simulovaný výsledek: potvrzení selhalo. Nebyl zapsán žádný soubor.",
            SimulatedSaveOutcome.Cancelled => "Zrušeno. Nebyl zapsán žádný soubor.",
            _ => "Zatím bez výsledku. Potvrďte nebo zrušte tento náhled."
        },
        ReportLanguage.German => outcome switch
        {
            SimulatedSaveOutcome.Success => "Simuliertes Ergebnis: bestätigt. Es wurde keine Datei geschrieben.",
            SimulatedSaveOutcome.Failure => "Simuliertes Ergebnis: Bestätigung fehlgeschlagen. Es wurde keine Datei geschrieben.",
            SimulatedSaveOutcome.Cancelled => "Abgebrochen. Es wurde keine Datei geschrieben.",
            _ => "Noch kein Ergebnis. Bestätigen oder brechen Sie diese Vorschau ab."
        },
        _ => outcome switch
        {
            SimulatedSaveOutcome.Success => "Simulated result: confirmed. No file was written.",
            SimulatedSaveOutcome.Failure => "Simulated result: confirmation failed. No file was written.",
            SimulatedSaveOutcome.Cancelled => "Cancelled. No file was written.",
            _ => "No result yet. Confirm or cancel this preview."
        }
    };
}
