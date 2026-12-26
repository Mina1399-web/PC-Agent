using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Diagnostics;

public static class PrinterDiagnostics
{
    public static PrinterSnapshot Evaluate(PrinterSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var globalIssues = new IssueCollector(snapshot.Issues);
        if (snapshot.SpoolerRunning == false)
        {
            globalIssues.Add("IssuePrinterSpoolerStopped", IssueSeverity.Error, isBlocking: true);
        }
        else if (snapshot.SpoolerRunning is null)
        {
            globalIssues.Add("IssuePrinterSpoolerUnknown", IssueSeverity.Warning);
        }

        if (snapshot.Printers.Count == 0)
        {
            globalIssues.Add("IssuePrinterNoPrinters", IssueSeverity.Warning);
        }
        else if (!snapshot.Printers.Any(printer => printer.IsDefault))
        {
            globalIssues.Add("IssuePrinterNoDefault", IssueSeverity.Warning);
        }

        var printers = snapshot.Printers.Select(EvaluatePrinter).ToArray();
        var scanners = snapshot.Scanners.Select(EvaluateScanner).ToArray();
        if (scanners.Length == 0)
        {
            globalIssues.Add("IssuePrinterNoScanners", IssueSeverity.Info);
        }

        return snapshot with
        {
            Printers = printers,
            Scanners = scanners,
            Issues = globalIssues.ToList(),
        };
    }

    private static PrinterRecord EvaluatePrinter(PrinterRecord printer)
    {
        var issues = new IssueCollector(printer.Issues);
        var status = printer.Availability switch
        {
            PrinterAvailability.Available => DeviceStatus.Available,
            PrinterAvailability.QueueOnly => DeviceStatus.Partial,
            PrinterAvailability.Offline => DeviceStatus.Unavailable,
            PrinterAvailability.Error => DeviceStatus.Error,
            _ => DeviceStatus.Partial,
        };

        switch (printer.Availability)
        {
            case PrinterAvailability.QueueOnly:
                issues.Add("IssuePrinterQueueOnly", IssueSeverity.Warning, printer.Identity.StableId);
                break;
            case PrinterAvailability.Offline:
                issues.Add("IssuePrinterOffline", IssueSeverity.Warning, printer.Identity.StableId);
                break;
            case PrinterAvailability.Error:
                issues.Add("IssuePrinterError", IssueSeverity.Error, printer.Identity.StableId);
                break;
            case PrinterAvailability.Unknown:
                issues.Add("IssueSourceUnavailable", IssueSeverity.Warning, printer.Identity.StableId);
                break;
        }

        var jobCount = printer.JobCount ?? (printer.Jobs.Count > 0 ? printer.Jobs.Count : null);
        if (jobCount is > 0)
        {
            issues.Add("IssuePrinterJobsPending", IssueSeverity.Info, printer.Identity.StableId);
        }

        foreach (var supply in printer.Supplies)
        {
            if (supply.IsEmpty)
            {
                issues.Add("IssuePrinterSupplyEmpty", IssueSeverity.Warning, printer.Identity.StableId);
                if (status == DeviceStatus.Available)
                {
                    status = DeviceStatus.Partial;
                }
            }
            else if (supply.IsLow)
            {
                issues.Add("IssuePrinterSupplyLow", IssueSeverity.Warning, printer.Identity.StableId);
                if (status == DeviceStatus.Available)
                {
                    status = DeviceStatus.Partial;
                }
            }
        }

        var limitation = printer.LimitationCode;
        if (string.IsNullOrWhiteSpace(limitation) && printer.Supplies.Count == 0)
        {
            limitation = "supply_state_unavailable";
        }

        return printer with
        {
            JobCount = jobCount,
            Status = status,
            LimitationCode = limitation,
            Issues = issues.ToList(),
        };
    }

    private static ScannerRecord EvaluateScanner(ScannerRecord scanner)
    {
        var issues = new IssueCollector(scanner.Issues);
        var status = scanner.IsPresent ? DeviceStatus.Available : DeviceStatus.Unavailable;
        if (!scanner.IsPresent)
        {
            issues.Add("IssueSourceUnavailable", IssueSeverity.Warning, scanner.Identity.StableId);
        }

        return scanner with { Status = status, Issues = issues.ToList() };
    }
}
