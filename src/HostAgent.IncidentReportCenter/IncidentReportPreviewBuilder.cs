using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HostAgent.IncidentReportCenter;

public static class IncidentReportPreviewBuilder
{
    public const string FormatVersion = "incident-report-center-preview-2";
    private const int MaxEvidenceCount = 24;
    private const int MaxUntrustedStringLength = 2048;
    private const int MaxTotalUntrustedCharacters = 8192;
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FreshnessLimit = TimeSpan.FromMinutes(15);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static IncidentReportPreview Build(
        IncidentReportSource source,
        ReportLanguage language,
        DateTimeOffset nowUtc)
    {
        Validate(source, language, nowUtc);

        var openedAtUtc = source.OpenedAtUtc.ToUniversalTime();
        var observedAtUtc = source.ObservedAtUtc!.Value.ToUniversalTime();
        var evidence = source.Evidence;
        var coverage = OverallCoverage(evidence);
        var freshness = OverallFreshness(evidence, nowUtc);
        var summary = BuildSummary(source, language, openedAtUtc, observedAtUtc, coverage, freshness, nowUtc);
        var excludedFields = BuildExcludedFields(language);
        var includedFields = BuildIncludedFields(source, language, openedAtUtc, observedAtUtc, coverage, freshness, excludedFields, nowUtc);
        var jsonPreview = BuildJson(source, openedAtUtc, observedAtUtc, coverage, freshness, nowUtc,
            includedFields.Select(field => field.Code).ToArray(), excludedFields);

        return new IncidentReportPreview(
            FormatVersion,
            summary,
            includedFields,
            excludedFields,
            jsonPreview,
            DestinationDisplay(language),
            ConfirmationRequired: true,
            SimulatedSaveOutcome.NotRun,
            InitialResultText(language),
            language);
    }

    private static void Validate(IncidentReportSource source, ReportLanguage language, DateTimeOffset nowUtc)
    {
        if (source is null) throw new ArgumentException("The incident report source is required.");
        if (!Enum.IsDefined(language)) throw new ArgumentException("The report language is not recognized.");
        if (!Enum.IsDefined(source.Kind)) throw new ArgumentException("The incident kind is not recognized.");
        if (!Enum.IsDefined(source.Severity)) throw new ArgumentException("The incident severity is not recognized.");
        if (!Enum.IsDefined(source.Confidence)) throw new ArgumentException("The confidence state is not recognized.");
        if (!Enum.IsDefined(source.Impact)) throw new ArgumentException("The impact state is not recognized.");
        if (!Enum.IsDefined(source.RecommendedAction)) throw new ArgumentException("The recommended action is not recognized.");
        if (source.Evidence is null) throw new ArgumentException("The evidence list is required.");
        if (source.Evidence.Count > MaxEvidenceCount) throw new ArgumentException("The evidence count exceeds the preview limit.");

        ValidateUntrustedStringLength(source.UntrustedIncidentId, "An untrusted incident identifier exceeds the preview limit.");
        ValidateUntrustedStringLength(source.UntrustedCorrelationKey, "An untrusted correlation key exceeds the preview limit.");
        ValidateUntrustedStringLength(source.UntrustedMachineName, "An untrusted machine name exceeds the preview limit.");
        ValidateUntrustedStringLength(source.UntrustedUserName, "An untrusted user name exceeds the preview limit.");
        ValidateUntrustedStringLength(source.UntrustedRawDescription, "An untrusted incident description exceeds the preview limit.");
        ValidateUntrustedStringLength(source.UntrustedRawJson, "An untrusted incident JSON payload exceeds the preview limit.");
        ValidateUntrustedStringLength(source.UntrustedSourcePath, "An untrusted source path exceeds the preview limit.");

        nowUtc = nowUtc.ToUniversalTime();
        var openedAtUtc = source.OpenedAtUtc.ToUniversalTime();
        if (openedAtUtc.Year < 2020) throw new ArgumentException("The incident open time is outside the supported range.");
        if (openedAtUtc > nowUtc.Add(FutureTolerance)) throw new ArgumentException("The incident open time is in the future.");
        if (source.ObservedAtUtc is not { } rawObservedAtUtc) throw new ArgumentException("The incident observed time is required.");
        var observedAtUtc = rawObservedAtUtc.ToUniversalTime();
        if (observedAtUtc < openedAtUtc) throw new ArgumentException("The incident observed time precedes the open time.");
        if (observedAtUtc > nowUtc.Add(FutureTolerance)) throw new ArgumentException("The incident observed time is in the future.");

        var totalUntrustedCharacters = CountUntrustedCharacters(source);
        if (totalUntrustedCharacters > MaxTotalUntrustedCharacters)
            throw new ArgumentException("The untrusted input exceeds the preview size limit.");

        foreach (var evidence in source.Evidence)
        {
            if (evidence is null) throw new ArgumentException("Every evidence item is required.");
            if (!Enum.IsDefined(evidence.Kind)) throw new ArgumentException("An evidence kind is not recognized.");
            if (!Enum.IsDefined(evidence.Coverage)) throw new ArgumentException("An evidence coverage state is not recognized.");
            var evidenceObservedAtUtc = evidence.ObservedAtUtc.ToUniversalTime();
            if (evidenceObservedAtUtc < openedAtUtc) throw new ArgumentException("An evidence time precedes the incident open time.");
            if (evidenceObservedAtUtc > nowUtc.Add(FutureTolerance)) throw new ArgumentException("An evidence time is in the future.");
            if (evidence.UntrustedRawMessage?.Length > MaxUntrustedStringLength)
                throw new ArgumentException("An untrusted evidence message exceeds the preview limit.");
            if (!IsAllowedNumericValue(evidence.Kind, evidence.NumericValue))
                throw new ArgumentException("An evidence numeric value is invalid for its kind.");
        }
    }

    private static void ValidateUntrustedStringLength(string? value, string message)
    {
        if (value?.Length > MaxUntrustedStringLength) throw new ArgumentException(message);
    }

    private static int CountUntrustedCharacters(IncidentReportSource source)
    {
        var values = new[]
        {
            source.UntrustedIncidentId,
            source.UntrustedCorrelationKey,
            source.UntrustedMachineName,
            source.UntrustedUserName,
            source.UntrustedRawDescription,
            source.UntrustedRawJson,
            source.UntrustedSourcePath
        };
        var total = values.Sum(value => value?.Length ?? 0);
        total += source.Evidence.Sum(evidence => evidence?.UntrustedRawMessage?.Length ?? 0);
        return total;
    }

    private static bool IsAllowedNumericValue(EvidenceKind kind, double? value)
    {
        if (value is null) return true;
        if (!double.IsFinite(value.Value)) return false;
        return kind switch
        {
            EvidenceKind.DiskFreeSpace => value is >= 0 and <= 100,
            EvidenceKind.MemoryCommit => value is >= 0 and <= 100,
            EvidenceKind.ClockSkew => value is >= -86400 and <= 86400,
            EvidenceKind.ServiceState => value is >= 0 and <= 1,
            EvidenceKind.ApplicationExit => value is >= 0 and <= 1,
            _ => false
        };
    }

    private static EvidenceCoverage OverallCoverage(IReadOnlyList<IncidentReportEvidence> evidence)
    {
        if (evidence.Count == 0) return EvidenceCoverage.Unknown;
        if (evidence.Any(item => item.Coverage == EvidenceCoverage.Unknown)) return EvidenceCoverage.Unknown;
        if (evidence.Any(item => item.Coverage == EvidenceCoverage.Partial)) return EvidenceCoverage.Partial;
        return EvidenceCoverage.Complete;
    }

    private static EvidenceFreshness OverallFreshness(
        IReadOnlyList<IncidentReportEvidence> evidence,
        DateTimeOffset nowUtc)
    {
        if (evidence.Count == 0) return EvidenceFreshness.Unknown;
        var freshness = evidence.Select(item => FreshnessFor(item, nowUtc)).ToList();
        if (freshness.Contains(EvidenceFreshness.Stale)) return EvidenceFreshness.Stale;
        if (freshness.Contains(EvidenceFreshness.Unknown)) return EvidenceFreshness.Unknown;
        return EvidenceFreshness.Fresh;
    }

    private static EvidenceFreshness FreshnessFor(IncidentReportEvidence evidence, DateTimeOffset nowUtc)
    {
        var age = nowUtc.ToUniversalTime() - evidence.ObservedAtUtc.ToUniversalTime();
        if (age < TimeSpan.Zero) return EvidenceFreshness.Unknown;
        return age <= FreshnessLimit ? EvidenceFreshness.Fresh : EvidenceFreshness.Stale;
    }

    private static IncidentReportSummary BuildSummary(
        IncidentReportSource source,
        ReportLanguage language,
        DateTimeOffset openedAtUtc,
        DateTimeOffset observedAtUtc,
        EvidenceCoverage coverage,
        EvidenceFreshness freshness,
        DateTimeOffset nowUtc)
    {
        TimeSpan? oldestAge = source.Evidence.Count == 0
            ? null
            : nowUtc.ToUniversalTime() - source.Evidence.Min(item => item.ObservedAtUtc.ToUniversalTime());
        return new IncidentReportSummary(
            WhatHappenedText(source.Kind, language),
            ObservedFactsText(source.Evidence.Count, coverage, freshness, oldestAge, language),
            InferredCauseText(language),
            ConfidenceText(source.Confidence, language),
            FreshnessText(freshness, language),
            TimeText(openedAtUtc, observedAtUtc, language),
            LimitationsText(language),
            SeverityText(source.Severity, language),
            ImpactText(source.Impact, language),
            RecommendedNextStepText(source.RecommendedAction, language));
    }

    private static IReadOnlyList<IncidentReportField> BuildIncludedFields(
        IncidentReportSource source,
        ReportLanguage language,
        DateTimeOffset openedAtUtc,
        DateTimeOffset observedAtUtc,
        EvidenceCoverage coverage,
        EvidenceFreshness freshness,
        IReadOnlyList<IncidentReportOmission> excludedFields,
        DateTimeOffset nowUtc)
    {
        var fields = new List<IncidentReportField>();
        void Add(string code, string value) => fields.Add(new IncidentReportField(
            code, FieldName(code, language), value, IncludedReason(language)));

        Add("formatVersion", FormatVersion);
        Add("incident.kind", source.Kind.ToString());
        Add("incident.severity", source.Severity.ToString());
        Add("incident.openedAtUtc", openedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        Add("incident.observedAtUtc", observedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        Add("diagnosis.inferredCause", "NotEstablished");
        Add("diagnosis.confidence", source.Confidence.ToString());
        Add("diagnosis.coverage", coverage.ToString());
        Add("diagnosis.freshness", freshness.ToString());
        Add("diagnosis.evidenceCount", source.Evidence.Count.ToString(CultureInfo.InvariantCulture));
        if (source.Evidence.Count > 0)
        {
            Add("evidence[].kind", string.Join(", ", source.Evidence.Select(item => item.Kind.ToString())));
            Add("evidence[].coverage", string.Join(", ", source.Evidence.Select(item => item.Coverage.ToString())));
            Add("evidence[].freshness", string.Join(", ", source.Evidence.Select(item => FreshnessFor(item, nowUtc).ToString())));
            Add("evidence[].observedAtUtc", string.Join(", ", source.Evidence.Select(item =>
                item.ObservedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture))));
            if (source.Evidence.Any(item => item.NumericValue is not null))
                Add("evidence[].numericValue", string.Join(", ", source.Evidence.Select(item => item.NumericValue is { } number
                    ? number.ToString("R", CultureInfo.InvariantCulture) : "omitted")));
        }

        Add("privacy.includedFields[]", string.Join(", ", fields.Select(field => field.Code)
            .Concat(["privacy.includedFields[]", "privacy.excludedFields[].code", "privacy.excludedFields[].reason", "privacy.destination"])));
        Add("privacy.excludedFields[].code", string.Join(", ", excludedFields.Select(field => field.Code)));
        Add("privacy.excludedFields[].reason", string.Join(", ", excludedFields.Select(field => OmissionReasonCode(field.Code))));
        Add("privacy.destination", "syntheticPreviewOnly");
        return fields;
    }

    private static IReadOnlyList<IncidentReportOmission> BuildExcludedFields(ReportLanguage language) => new[]
    {
        new IncidentReportOmission("incident.id", FieldName("incident.id", language), OmissionReason("incident.id", language)),
        new IncidentReportOmission("incident.correlationKey", FieldName("incident.correlationKey", language), OmissionReason("incident.correlationKey", language)),
        new IncidentReportOmission("host.machineName", FieldName("host.machineName", language), OmissionReason("host.machineName", language)),
        new IncidentReportOmission("host.userName", FieldName("host.userName", language), OmissionReason("host.userName", language)),
        new IncidentReportOmission("incident.rawDescription", FieldName("incident.rawDescription", language), OmissionReason("incident.rawDescription", language)),
        new IncidentReportOmission("incident.rawJson", FieldName("incident.rawJson", language), OmissionReason("incident.rawJson", language)),
        new IncidentReportOmission("incident.sourcePath", FieldName("incident.sourcePath", language), OmissionReason("incident.sourcePath", language)),
        new IncidentReportOmission("evidence.rawMessage", FieldName("evidence.rawMessage", language), OmissionReason("evidence.rawMessage", language))
    };

    private static string BuildJson(
        IncidentReportSource source,
        DateTimeOffset openedAtUtc,
        DateTimeOffset observedAtUtc,
        EvidenceCoverage coverage,
        EvidenceFreshness freshness,
        DateTimeOffset nowUtc,
        IReadOnlyList<string> includedFieldCodes,
        IReadOnlyList<IncidentReportOmission> excludedFields)
    {
        var payload = new
        {
            formatVersion = FormatVersion,
            incident = new
            {
                kind = source.Kind.ToString(),
                severity = source.Severity.ToString(),
                openedAtUtc = openedAtUtc.UtcDateTime,
                observedAtUtc = observedAtUtc.UtcDateTime
            },
            diagnosis = new
            {
                inferredCause = "NotEstablished",
                confidence = source.Confidence.ToString(),
                coverage = coverage.ToString(),
                freshness = freshness.ToString(),
                evidenceCount = source.Evidence.Count
            },
            evidence = source.Evidence.Select(item => new
            {
                kind = item.Kind.ToString(),
                coverage = item.Coverage.ToString(),
                freshness = FreshnessFor(item, nowUtc).ToString(),
                observedAtUtc = item.ObservedAtUtc.ToUniversalTime().UtcDateTime,
                numericValue = item.NumericValue
            }).ToArray(),
            privacy = new
            {
                includedFields = includedFieldCodes,
                excludedFields = excludedFields.Select(field => new { code = field.Code, reason = OmissionReasonCode(field.Code) }).ToArray(),
                destination = "syntheticPreviewOnly"
            }
        };
        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    private static string WhatHappenedText(IncidentKind kind, ReportLanguage language) => language switch
    {
        ReportLanguage.Czech => kind switch
        {
            IncidentKind.ApplicationClosed => "Bylo zaznamenáno ukončení aplikace.",
            IncidentKind.ServiceUnavailable => "Služba byla hlášena jako nedostupná.",
            IncidentKind.DiskPressure => "Byl zaznamenán nedostatek místa na disku.",
            IncidentKind.UnexpectedShutdown => "Bylo zaznamenáno neočekávané vypnutí systému.",
            IncidentKind.UnclassifiedObservation => "Byl zaznamen\u00e1n dal\u0161\u00ed diagnostick\u00fd stav bez ur\u010den\u00e9ho typu.",
            _ => "Neznámý typ incidentu."
        },
        ReportLanguage.German => kind switch
        {
            IncidentKind.ApplicationClosed => "Eine Anwendung wurde beendet.",
            IncidentKind.ServiceUnavailable => "Ein Dienst wurde als nicht verfügbar gemeldet.",
            IncidentKind.DiskPressure => "Es wurde geringer freier Speicherplatz beobachtet.",
            IncidentKind.UnexpectedShutdown => "Es wurde ein unerwartetes Herunterfahren beobachtet.",
            IncidentKind.UnclassifiedObservation => "Ein weiterer diagnostischer Zustand ohne bestimmten Typ wurde erfasst.",
            _ => "Unbekannter Vorfalltyp."
        },
        _ => kind switch
        {
            IncidentKind.ApplicationClosed => "An application close or exit was observed.",
            IncidentKind.ServiceUnavailable => "A service was reported unavailable.",
            IncidentKind.DiskPressure => "Low free disk space was observed.",
            IncidentKind.UnexpectedShutdown => "An unexpected shutdown was observed.",
            IncidentKind.UnclassifiedObservation => "An additional diagnostic observation was recorded; its type is not established.",
            _ => "Unknown incident kind."
        }
    };

    private static string ObservedFactsText(
        int evidenceCount,
        EvidenceCoverage coverage,
        EvidenceFreshness freshness,
        TimeSpan? oldestAge,
        ReportLanguage language)
    {
        var coverageText = CoverageText(coverage, language);
        var freshnessText = FreshnessText(freshness, language);
        var oldestText = oldestAge is null ? string.Empty : $" {OldestEvidenceText(oldestAge.Value, language)}";
        return language switch
        {
            ReportLanguage.Czech => $"Náhled obsahuje {evidenceCount.ToString(CultureInfo.InvariantCulture)} položek důkazů. {coverageText} {freshnessText}{oldestText}",
            ReportLanguage.German => $"Die Vorschau enthält {evidenceCount.ToString(CultureInfo.InvariantCulture)} Nachweise. {coverageText} {freshnessText}{oldestText}",
            _ => $"The preview includes {evidenceCount.ToString(CultureInfo.InvariantCulture)} evidence items. {coverageText} {freshnessText}{oldestText}"
        };
    }

    private static string OldestEvidenceText(TimeSpan age, ReportLanguage language) => language switch
    {
        ReportLanguage.Czech => $"Nejstarší důkaz je {FormatAge(age, language)} starý.",
        ReportLanguage.German => $"Der älteste Nachweis ist {FormatAge(age, language)} alt.",
        _ => $"The oldest evidence is {FormatAge(age, language)} old."
    };

    private static string FormatAge(TimeSpan age, ReportLanguage language)
    {
        var minutes = Math.Max(0, (int)Math.Floor(age.TotalMinutes));
        return language switch
        {
            ReportLanguage.Czech => $"{minutes.ToString(CultureInfo.InvariantCulture)} minut",
            ReportLanguage.German => $"{minutes.ToString(CultureInfo.InvariantCulture)} Minuten",
            _ => $"{minutes.ToString(CultureInfo.InvariantCulture)} minutes"
        };
    }

    private static string InferredCauseText(ReportLanguage language) => language switch
    {
        ReportLanguage.Czech => "Z vybraných důkazů není odvozena žádná příčina.",
        ReportLanguage.German => "Aus den ausgewählten Nachweisen wird keine Ursache abgeleitet.",
        _ => "No cause is inferred from the selected evidence."
    };

    private static string ConfidenceText(ReportConfidence confidence, ReportLanguage language) => language switch
    {
        ReportLanguage.Czech => $"Jistota: {confidence}",
        ReportLanguage.German => $"Konfidenz: {confidence}",
        _ => $"Confidence: {confidence}"
    };

    private static string CoverageText(EvidenceCoverage coverage, ReportLanguage language) => language switch
    {
        ReportLanguage.Czech => $"Pokrytí: {coverage}",
        ReportLanguage.German => $"Abdeckung: {coverage}",
        _ => $"Coverage: {coverage}"
    };

    private static string FreshnessText(EvidenceFreshness freshness, ReportLanguage language) => language switch
    {
        ReportLanguage.Czech => $"Čerstvost: {freshness}",
        ReportLanguage.German => $"Aktualität: {freshness}",
        _ => $"Freshness: {freshness}"
    };

    private static string TimeText(DateTimeOffset openedAtUtc, DateTimeOffset observedAtUtc, ReportLanguage language)
    {
        var opened = openedAtUtc.ToString("O", CultureInfo.InvariantCulture);
        var observed = observedAtUtc.ToString("O", CultureInfo.InvariantCulture);
        return language switch
        {
            ReportLanguage.Czech => $"Zahájeno: {opened}; pozorováno: {observed}",
            ReportLanguage.German => $"Eröffnet: {opened}; beobachtet: {observed}",
            _ => $"Opened: {opened}; observed: {observed}"
        };
    }

    private static string LimitationsText(ReportLanguage language) => language switch
    {
        ReportLanguage.Czech => "Náhled je minimalizovaný z hlediska soukromí. Nezahrnuje syrové identifikátory, názvy počítače ani uživatele, cesty, zprávy ani libovolný JSON.",
        ReportLanguage.German => "Die Vorschau ist datenschutzminimiert. Sie enthält keine rohen Bezeichner, Computer- oder Benutzernamen, Pfade, Nachrichten oder beliebige JSON-Daten.",
        _ => "The preview is privacy-minimized. It excludes raw identifiers, machine or user names, paths, messages, and arbitrary JSON."
    };

    private static string SeverityText(IncidentSeverity severity, ReportLanguage language) => language switch
    {
        ReportLanguage.Czech => $"Závažnost: {severity}",
        ReportLanguage.German => $"Schweregrad: {severity}",
        _ => $"Severity: {severity}"
    };

    private static string ImpactText(ReportImpact impact, ReportLanguage language) => language switch
    {
        ReportLanguage.Czech => $"Dopad: {impact}",
        ReportLanguage.German => $"Auswirkung: {impact}",
        _ => $"Impact: {impact}"
    };

    private static string RecommendedNextStepText(RecommendedAction action, ReportLanguage language) => language switch
    {
        ReportLanguage.Czech => action switch
        {
            RecommendedAction.ReviewLocalLogs => "Doporučený další krok: Zkontrolujte místní diagnostické důkazy.",
            RecommendedAction.RunDiagnostics => "Doporučený další krok: Spusťte vybranou diagnostiku v důvěryhodném rozhraní produktu.",
            RecommendedAction.ContactSupport => "Doporučený další krok: Sdílejte tento minimalizovaný náhled s podporou, pokud je potřeba pomoc.",
            _ => "Doporučený další krok: Není vyžadována žádná další akce."
        },
        ReportLanguage.German => action switch
        {
            RecommendedAction.ReviewLocalLogs => "Empfohlener nächster Schritt: Prüfen Sie die lokalen Diagnosenachweise.",
            RecommendedAction.RunDiagnostics => "Empfohlener nächster Schritt: Führen Sie die ausgewählte Diagnose in der vertrauenswürdigen Produktbenutzeroberfläche aus.",
            RecommendedAction.ContactSupport => "Empfohlener nächster Schritt: Teilen Sie diese minimierte Vorschau mit dem Support, wenn Hilfe benötigt wird.",
            _ => "Empfohlener nächster Schritt: Keine weitere Aktion erforderlich."
        },
        _ => action switch
        {
            RecommendedAction.ReviewLocalLogs => "Recommended next step: Review the local diagnostic evidence.",
            RecommendedAction.RunDiagnostics => "Recommended next step: Run the selected diagnostic in the trusted product interface.",
            RecommendedAction.ContactSupport => "Recommended next step: Share this minimized preview with support if help is needed.",
            _ => "Recommended next step: No further action is required."
        }
    };

    private static string FieldName(string code, ReportLanguage language) => language switch
    {
        ReportLanguage.Czech => code switch
        {
            "formatVersion" => "Verze formátu náhledu",
            "incident.kind" => "Typ incidentu",
            "incident.severity" => "Závažnost",
            "incident.openedAtUtc" => "Zahájeno (UTC)",
            "incident.observedAtUtc" => "Pozorováno (UTC)",
            "diagnosis.inferredCause" => "Odvozená příčina",
            "diagnosis.confidence" => "Jistota",
            "diagnosis.coverage" => "Pokrytí",
            "diagnosis.freshness" => "Čerstvost",
            "diagnosis.evidenceCount" => "Počet položek důkazů",
            "evidence[].kind" => "Typ položky důkazu",
            "evidence[].coverage" => "Pokrytí položky důkazu",
            "evidence[].freshness" => "Čerstvost položky důkazu",
            "evidence[].observedAtUtc" => "Čas pozorování položky (UTC)",
            "evidence[].numericValue" => "Číselná hodnota položky důkazu",
            "privacy.includedFields[]" => "Seznam zahrnutých cest polí",
            "privacy.excludedFields[].code" => "Kód vynechaného pole",
            "privacy.excludedFields[].reason" => "Kód důvodu vynechání",
            "privacy.destination" => "Cíl náhledu",
            "incident.id" => "Identifikátor incidentu",
            "incident.correlationKey" => "Korelační klíč",
            "host.machineName" => "Název počítače",
            "host.userName" => "Název uživatele",
            "incident.rawDescription" => "Syrový popis",
            "incident.rawJson" => "Libovolný JSON",
            "incident.sourcePath" => "Zdrojová cesta",
            "evidence.rawMessage" => "Syrová zpráva důkazu",
            _ => code
        },
        ReportLanguage.German => code switch
        {
            "formatVersion" => "Vorschauformatversion",
            "incident.kind" => "Vorfalltyp",
            "incident.severity" => "Schweregrad",
            "incident.openedAtUtc" => "Eröffnet (UTC)",
            "incident.observedAtUtc" => "Beobachtet (UTC)",
            "diagnosis.inferredCause" => "Abgeleitete Ursache",
            "diagnosis.confidence" => "Konfidenz",
            "diagnosis.coverage" => "Abdeckung",
            "diagnosis.freshness" => "Aktualität",
            "diagnosis.evidenceCount" => "Anzahl der Nachweisfelder",
            "evidence[].kind" => "Typ des Nachweisfelds",
            "evidence[].coverage" => "Abdeckung des Nachweisfelds",
            "evidence[].freshness" => "Aktualität des Nachweisfelds",
            "evidence[].observedAtUtc" => "Beobachtungszeit des Felds (UTC)",
            "evidence[].numericValue" => "Numerischer Wert des Nachweisfelds",
            "privacy.includedFields[]" => "Liste enthaltener Feldpfade",
            "privacy.excludedFields[].code" => "Code des ausgeschlossenen Felds",
            "privacy.excludedFields[].reason" => "Ausschlussgrundcode",
            "privacy.destination" => "Vorschauziel",
            "incident.id" => "Vorfallbezeichner",
            "incident.correlationKey" => "Korrelationsschlüssel",
            "host.machineName" => "Computername",
            "host.userName" => "Benutzername",
            "incident.rawDescription" => "Rohe Beschreibung",
            "incident.rawJson" => "Beliebiges JSON",
            "incident.sourcePath" => "Quellpfad",
            "evidence.rawMessage" => "Rohe Nachricht",
            _ => code
        },
        _ => code switch
        {
            "formatVersion" => "Preview format version",
            "incident.kind" => "Incident kind",
            "incident.severity" => "Severity",
            "incident.openedAtUtc" => "Opened at (UTC)",
            "incident.observedAtUtc" => "Observed at (UTC)",
            "diagnosis.inferredCause" => "Inferred cause",
            "diagnosis.confidence" => "Confidence",
            "diagnosis.coverage" => "Coverage",
            "diagnosis.freshness" => "Freshness",
            "diagnosis.evidenceCount" => "Evidence item count",
            "evidence[].kind" => "Evidence item kind",
            "evidence[].coverage" => "Evidence item coverage",
            "evidence[].freshness" => "Evidence item freshness",
            "evidence[].observedAtUtc" => "Evidence item observed time (UTC)",
            "evidence[].numericValue" => "Evidence item numeric value",
            "privacy.includedFields[]" => "Included field path list",
            "privacy.excludedFields[].code" => "Excluded field code",
            "privacy.excludedFields[].reason" => "Exclusion reason code",
            "privacy.destination" => "Preview destination",
            "incident.id" => "Incident identifier",
            "incident.correlationKey" => "Correlation key",
            "host.machineName" => "Machine name",
            "host.userName" => "User name",
            "incident.rawDescription" => "Raw description",
            "incident.rawJson" => "Arbitrary JSON",
            "incident.sourcePath" => "Source path",
            "evidence.rawMessage" => "Evidence raw message",
            _ => code
        }
    };

    private static string IncludedReason(ReportLanguage language) => language switch
    {
        ReportLanguage.Czech => "Zahrnuto, protože je typované a na seznamu povolených.",
        ReportLanguage.German => "Enthalten, weil es typisiert und allowlisted ist.",
        _ => "Included because it is typed and allowlisted."
    };

    private static string OmissionReasonCode(string code) => code switch
    {
        "incident.id" or "incident.correlationKey" => "rawIdentifier",
        "host.machineName" or "host.userName" => "freeformName",
        "incident.rawDescription" or "evidence.rawMessage" => "freeformText",
        "incident.rawJson" => "arbitraryJson",
        "incident.sourcePath" => "arbitraryPath",
        _ => throw new ArgumentOutOfRangeException(nameof(code), "The omitted field code is not recognized.")
    };

    private static string OmissionReason(string code, ReportLanguage language) => language switch
    {
        ReportLanguage.Czech => code switch
        {
            "incident.id" or "incident.correlationKey" => "Vždy vynecháno: syrový identifikátor.",
            "host.machineName" or "host.userName" => "Vždy vynecháno: volný název.",
            "incident.rawDescription" or "evidence.rawMessage" => "Vždy vynecháno: volný text.",
            "incident.rawJson" => "Vždy vynecháno: libovolný JSON.",
            "incident.sourcePath" => "Vždy vynecháno: libovolná cesta.",
            _ => "Vždy vynecháno."
        },
        ReportLanguage.German => code switch
        {
            "incident.id" or "incident.correlationKey" => "Immer ausgeschlossen: roher Bezeichner.",
            "host.machineName" or "host.userName" => "Immer ausgeschlossen: freier Name.",
            "incident.rawDescription" or "evidence.rawMessage" => "Immer ausgeschlossen: freier Text.",
            "incident.rawJson" => "Immer ausgeschlossen: beliebiges JSON.",
            "incident.sourcePath" => "Immer ausgeschlossen: beliebiger Pfad.",
            _ => "Immer ausgeschlossen."
        },
        _ => code switch
        {
            "incident.id" or "incident.correlationKey" => "Always omitted: raw identifier.",
            "host.machineName" or "host.userName" => "Always omitted: freeform name.",
            "incident.rawDescription" or "evidence.rawMessage" => "Always omitted: freeform text.",
            "incident.rawJson" => "Always omitted: arbitrary JSON.",
            "incident.sourcePath" => "Always omitted: arbitrary path.",
            _ => "Always omitted."
        }
    };

    private static string DestinationDisplay(ReportLanguage language) => language switch
    {
        ReportLanguage.Czech => "Syntetické umístění: pouze náhled, žádná cesta v systému souborů.",
        ReportLanguage.German => "Synthetisches Ziel: nur Vorschau, kein Dateisystempfad.",
        _ => "Synthetic destination: preview only, no filesystem path."
    };

    private static string InitialResultText(ReportLanguage language) => language switch
    {
        ReportLanguage.Czech => "Zatím bez výsledku. Potvrďte nebo zrušte tento náhled.",
        ReportLanguage.German => "Noch kein Ergebnis. Bestätigen oder brechen Sie diese Vorschau ab.",
        _ => "No result yet. Confirm or cancel this preview."
    };
}
