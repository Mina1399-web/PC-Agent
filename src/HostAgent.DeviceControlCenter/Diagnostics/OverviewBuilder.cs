using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Diagnostics;

public static class SectionCodes
{
    public const string Audio = "audio";
    public const string Bluetooth = "bluetooth";
    public const string Printers = "printers";
    public const string Monitors = "monitors";
    public const string Peripherals = "peripherals";
}

public static class OverviewBuilder
{
    public static DeviceCenterOverview Build(
        AudioSnapshot audio,
        BluetoothSnapshot bluetooth,
        PrinterSnapshot printers,
        MonitorSnapshot monitors,
        PeripheralSnapshot peripherals,
        DateTimeOffset measuredAt)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(bluetooth);
        ArgumentNullException.ThrowIfNull(printers);
        ArgumentNullException.ThrowIfNull(monitors);
        ArgumentNullException.ThrowIfNull(peripherals);

        var audioIssues = Collect(audio.Issues, audio.Endpoints.SelectMany(endpoint => endpoint.Issues));
        var bluetoothIssues = Collect(
            bluetooth.Issues,
            bluetooth.Adapters.SelectMany(adapter => adapter.Issues).Concat(bluetooth.Devices.SelectMany(device => device.Issues)));
        var printerIssues = Collect(
            printers.Issues,
            printers.Printers.SelectMany(printer => printer.Issues).Concat(printers.Scanners.SelectMany(scanner => scanner.Issues)));
        var monitorIssues = Collect(monitors.Issues, monitors.Monitors.SelectMany(monitor => monitor.Issues));
        var peripheralIssues = Collect(peripherals.Issues, peripherals.Peripherals.SelectMany(peripheral => peripheral.Issues));

        var sections = new List<SectionSummary>
        {
            BuildSection(
                SectionCodes.Audio,
                audio.Endpoints.Select(endpoint => endpoint.Status).ToArray(),
                audioIssues),
            BuildSection(
                SectionCodes.Bluetooth,
                bluetooth.Adapters.Select(adapter => adapter.Status).Concat(bluetooth.Devices.Select(device => device.Status)).ToArray(),
                bluetoothIssues,
                notSupported: bluetooth.Adapters.Count == 0 && bluetooth.EnumerationComplete),
            BuildSection(
                SectionCodes.Printers,
                printers.Printers.Select(printer => printer.Status).Concat(printers.Scanners.Select(scanner => scanner.Status)).ToArray(),
                printerIssues),
            BuildSection(
                SectionCodes.Monitors,
                monitors.Monitors.Select(monitor => monitor.Status).ToArray(),
                monitorIssues),
            BuildSection(
                SectionCodes.Peripherals,
                peripherals.Peripherals.Select(peripheral => peripheral.Status).ToArray(),
                peripheralIssues),
        };

        var allIssues = SortIssues(Collect(sections.SelectMany(section => section.Issues)));
        var deviceCount = sections.Sum(section => section.TotalCount);
        var problemCount = sections.Sum(section => section.ProblemCount);

        return new DeviceCenterOverview
        {
            MeasuredAt = measuredAt,
            Status = ComputeOverallStatus(sections.Select(section => section.Status).ToArray()),
            Sections = sections.AsReadOnly(),
            Issues = allIssues,
            DeviceCount = deviceCount,
            ProblemCount = problemCount,
        };
    }

    private static SectionSummary BuildSection(
        string sectionCode,
        IReadOnlyList<DeviceStatus> deviceStatuses,
        IReadOnlyList<DeviceIssue> issues,
        bool notSupported = false)
    {
        var sortedIssues = SortIssues(Collect(issues));
        return new SectionSummary(
            sectionCode,
            ComputeSectionStatus(deviceStatuses, sortedIssues, notSupported),
            deviceStatuses.Count,
            sortedIssues.Count(issue => issue.Severity != IssueSeverity.Info),
            sortedIssues);
    }

    private static DeviceStatus ComputeSectionStatus(
        IReadOnlyList<DeviceStatus> devices,
        IReadOnlyList<DeviceIssue> issues,
        bool notSupported)
    {
        if (issues.Any(issue => issue.Severity == IssueSeverity.Error) || devices.Any(status => status == DeviceStatus.Error))
        {
            return DeviceStatus.Error;
        }

        if (devices.Any(status => status == DeviceStatus.Stale))
        {
            return DeviceStatus.Stale;
        }

        if (devices.Count == 0)
        {
            if (notSupported || issues.Any(issue => issue.Code == "IssueNotSupported"))
            {
                return DeviceStatus.NotSupported;
            }

            return DeviceStatus.Unavailable;
        }

        if (devices.All(status => status == DeviceStatus.NotSupported))
        {
            return DeviceStatus.NotSupported;
        }

        if (devices.All(status => status is DeviceStatus.Unavailable or DeviceStatus.NotSupported))
        {
            return devices.Any(status => status == DeviceStatus.Unavailable)
                ? DeviceStatus.Unavailable
                : DeviceStatus.NotSupported;
        }

        if (devices.Any(status => status == DeviceStatus.Partial) ||
            devices.Any(status => status == DeviceStatus.Unavailable) ||
            devices.Any(status => status == DeviceStatus.NotSupported) ||
            issues.Any(issue => issue.Severity == IssueSeverity.Warning))
        {
            return DeviceStatus.Partial;
        }

        return DeviceStatus.Available;
    }

    private static DeviceStatus ComputeOverallStatus(IReadOnlyList<DeviceStatus> statuses)
    {
        if (statuses.Any(status => status == DeviceStatus.Error))
        {
            return DeviceStatus.Error;
        }

        if (statuses.Any(status => status == DeviceStatus.Stale))
        {
            return DeviceStatus.Stale;
        }

        if (statuses.All(status => status == DeviceStatus.NotSupported))
        {
            return DeviceStatus.NotSupported;
        }

        if (statuses.Any(status => status == DeviceStatus.Partial))
        {
            return DeviceStatus.Partial;
        }

        if (statuses.Any(status => status == DeviceStatus.Unavailable))
        {
            return statuses.All(status => status is DeviceStatus.Unavailable or DeviceStatus.NotSupported)
                ? DeviceStatus.Unavailable
                : DeviceStatus.Partial;
        }

        return DeviceStatus.Available;
    }

    private static IReadOnlyList<DeviceIssue> Collect(params IEnumerable<DeviceIssue>[] sources) =>
        Collect(sources.SelectMany(source => source));

    private static IReadOnlyList<DeviceIssue> Collect(IEnumerable<DeviceIssue> issues)
    {
        var collector = new IssueCollector(issues);
        return collector.ToList();
    }

    private static IReadOnlyList<DeviceIssue> SortIssues(IEnumerable<DeviceIssue> issues) =>
        issues
            .OrderByDescending(issue => issue.Severity)
            .ThenByDescending(issue => issue.IsBlocking)
            .ThenBy(issue => issue.Code, StringComparer.Ordinal)
            .ThenBy(issue => issue.TargetId, StringComparer.Ordinal)
            .ToArray();
}
