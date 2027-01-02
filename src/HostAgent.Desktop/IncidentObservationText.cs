using System;
using System.Globalization;
using System.Linq;
using System.Windows.Data;
using HostAgent.Core.Dashboard;

namespace HostAgent.Desktop;

internal static class IncidentObservationText
{
    internal static bool IsServiceObservation(ViewIncident incident)
        => incident.Code is "service_stopped" or "service_crash";

    internal static bool IsUnclassifiedObservation(ViewIncident incident)
        => incident.Code is "other_diagnosis" or "adaptive_metric_deviation";

    // Match the server's SafeAffectedService boundary. Do not recover a name from raw evidence.
    internal static string? RecordedServiceName(ViewIncident incident)
        => IsServiceObservation(incident)
            && incident.AffectedService is { Length: > 0 and <= 128 } name
            && name.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-')
                ? name : null;

    internal static string FormatRow(ViewIncident incident, CultureInfo culture)
    {
        var label = TechnicalText.Format(incident.Code, culture);
        if (!IsServiceObservation(incident)) return label;
        var name = RecordedServiceName(incident)
            ?? DesktopLocalization.Text(culture, "IncidentServiceIdentityUnknown");
        return DesktopLocalization.Text(culture, "IncidentServiceObservationRow", label, name,
            DesktopLocalization.FormatLocalTimestamp(incident.AtUtc, culture));
    }

    internal static string FormatServiceIdentity(ViewIncident incident, CultureInfo culture)
    {
        if (!IsServiceObservation(incident)) return string.Empty;
        var name = RecordedServiceName(incident);
        return name is null
            ? DesktopLocalization.Text(culture, "IncidentServiceIdentityUnknown") + Environment.NewLine
            : DesktopLocalization.Text(culture, "AffectedService", name);
    }

    internal static string FormatEvidence(ViewIncident incident, ViewEvidence evidence, CultureInfo culture)
    {
        var timestamp = evidence.AtUtc.ToUniversalTime().ToString("g", culture) + " UTC";
        if (!IsUnclassifiedObservation(incident) && !IsServiceObservation(incident))
            return DesktopLocalization.Text(culture, "EvidenceValues", evidence.Source,
                evidence.Value?.ToString(culture) ?? "—", timestamp);

        // These collapsed categories do not identify a metric, its unit or current service state.
        // Do not present an arbitrary numeric value or an unrecognized source as a diagnosis.
        var category = evidence.Source switch
        {
            "eventlog" => "EventLog",
            "service" => "ProcessesAndServices",
            "cpu" => "IncidentEvidenceCpuCategory",
            "memory" => "Memory",
            "disk" => "Disks",
            _ => "Diagnostics"
        };
        return DesktopLocalization.Text(culture, "IncidentRecordedEvidenceWithoutInterpretedValue",
            DesktopLocalization.Text(culture, category), timestamp);
    }
}

public sealed class IncidentObservationConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is ViewIncident incident ? IncidentObservationText.FormatRow(incident, culture) : "—";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class IncidentClassificationConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is ViewIncident incident
            ? IncidentObservationText.IsUnclassifiedObservation(incident)
                ? DesktopLocalization.Text(culture, "IncidentUnclassifiedScoreUnavailable")
                : incident.Confidence.ToString(culture)
            : "—";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class IncidentLocalTimeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is DateTimeOffset timestamp ? DesktopLocalization.FormatLocalTimestamp(timestamp, culture) : "—";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}