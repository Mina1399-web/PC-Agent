using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Diagnostics;

public static class PeripheralDiagnostics
{
    public static PeripheralSnapshot Evaluate(PeripheralSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var globalIssues = new IssueCollector(snapshot.Issues);
        if (snapshot.Peripherals.Count == 0)
        {
            globalIssues.Add("IssuePeripheralNoneFound", IssueSeverity.Info);
        }

        var peripherals = snapshot.Peripherals.Select(EvaluatePeripheral).ToArray();
        return snapshot with
        {
            Peripherals = peripherals,
            Issues = globalIssues.ToList(),
        };
    }

    private static PeripheralRecord EvaluatePeripheral(PeripheralRecord peripheral)
    {
        var issues = new IssueCollector(peripheral.Issues);
        var status = peripheral.Presence switch
        {
            PeripheralPresence.Present => DeviceStatus.Available,
            PeripheralPresence.Historical => DeviceStatus.Unavailable,
            PeripheralPresence.DriverOnly => DeviceStatus.Unavailable,
            _ => DeviceStatus.Partial,
        };

        switch (peripheral.Presence)
        {
            case PeripheralPresence.Historical:
                issues.Add("IssuePeripheralHistoricalRecord", IssueSeverity.Info, peripheral.Identity.StableId);
                break;
            case PeripheralPresence.DriverOnly:
                issues.Add("IssuePeripheralDriverOnly", IssueSeverity.Info, peripheral.Identity.StableId);
                break;
            case PeripheralPresence.Unknown:
                issues.Add("IssueSourceUnavailable", IssueSeverity.Warning, peripheral.Identity.StableId);
                break;
        }

        if (peripheral.Presence == PeripheralPresence.Present && peripheral.ProblemCode is > 0)
        {
            status = DeviceStatus.Error;
            issues.Add("IssuePeripheralProblemDetected", IssueSeverity.Error, peripheral.Identity.StableId);
        }

        if (peripheral.Presence == PeripheralPresence.Present)
        {
            switch (peripheral.Category)
            {
                case PeripheralCategory.Webcam:
                    issues.Add("IssuePeripheralWebcamPresent", IssueSeverity.Info, peripheral.Identity.StableId);
                    break;
                case PeripheralCategory.Gamepad:
                    issues.Add("IssuePeripheralGamepadPresent", IssueSeverity.Info, peripheral.Identity.StableId);
                    break;
                case PeripheralCategory.Dock:
                    issues.Add("IssuePeripheralDockPresent", IssueSeverity.Info, peripheral.Identity.StableId);
                    break;
            }
        }

        return peripheral with
        {
            Status = status,
            Issues = issues.ToList(),
        };
    }
}
