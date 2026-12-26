using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HostAgent.DeviceControlCenter.Diagnostics;
using HostAgent.DeviceControlCenter.Models;

namespace DeviceControlCenter.Demo;

public partial class MainWindow
{
    private string PrinterConnectionKey(PrinterConnectionType connection) => connection switch
    {
        PrinterConnectionType.Local => "PrintersConnectionLocal",
        PrinterConnectionType.Network => "PrintersConnectionNetwork",
        PrinterConnectionType.Virtual => "PrintersConnectionVirtual",
        _ => "PrintersConnectionUnknown",
    };

    private string PrinterAvailabilityKey(PrinterAvailability availability) => availability switch
    {
        PrinterAvailability.Available => "PrintersAvailable",
        PrinterAvailability.QueueOnly => "PrintersQueueOnly",
        PrinterAvailability.Offline => "PrintersOffline",
        PrinterAvailability.Error => "PrintersError",
        _ => "PrintersUnknown",
    };

    private string PrintJobStateKey(PrintJobState state) => state switch
    {
        PrintJobState.Normal => "PrintersJobNormal",
        PrintJobState.Paused => "PrintersJobPaused",
        PrintJobState.Error => "PrintersJobError",
        PrintJobState.Printing => "PrintersJobPrinting",
        PrintJobState.Spooling => "PrintersJobSpooling",
        PrintJobState.Deleting => "PrintersJobDeleting",
        PrintJobState.Completed => "PrintersJobCompleted",
        _ => "PrintersJobUnknown",
    };

    private string MonitorConnectionKey(MonitorConnectionType connection) => connection switch
    {
        MonitorConnectionType.Hdmi => "MonitorsConnectionHdmi",
        MonitorConnectionType.DisplayPort => "MonitorsConnectionDisplayPort",
        MonitorConnectionType.Internal => "MonitorsConnectionInternal",
        MonitorConnectionType.Miracast => "MonitorsConnectionMiracast",
        MonitorConnectionType.Usb => "MonitorsConnectionUsb",
        MonitorConnectionType.Dvi => "MonitorsConnectionDvi",
        MonitorConnectionType.Vga => "MonitorsConnectionVga",
        MonitorConnectionType.WirelessDock => "MonitorsConnectionWirelessDock",
        MonitorConnectionType.Indirect => "MonitorsConnectionIndirect",
        _ => "MonitorsConnectionUnknown",
    };

    private string MonitorTopologyKey(DisplayTopology topology) => topology switch
    {
        DisplayTopology.Internal => "MonitorsTopologyInternal",
        DisplayTopology.Clone => "MonitorsTopologyClone",
        DisplayTopology.Extend => "MonitorsTopologyExtend",
        DisplayTopology.External => "MonitorsTopologyExternal",
        _ => "MonitorsTopologyUnknown",
    };

    private string ProjectionSupportText(ProjectionSupportState state) => T(state switch
    {
        ProjectionSupportState.Supported => "MonitorsProjectionSupported",
        ProjectionSupportState.NotSupported => "MonitorsProjectionNotSupported",
        _ => "MonitorsProjectionUnknown",
    });

    private static DeviceStatus ProjectionStatus(ProjectionSupportState state) => state switch
    {
        ProjectionSupportState.Supported => DeviceStatus.Available,
        ProjectionSupportState.NotSupported => DeviceStatus.NotSupported,
        _ => DeviceStatus.Partial,
    };

    private string MonitorResolutionText(MonitorRecord monitor) =>
        monitor.Width is int width && monitor.Height is int height && width > 0 && height > 0
            ? $"{width.ToString(localization.Culture)} × {height.ToString(localization.Culture)}"
            : T("CommonNotAvailable");

    private string MonitorRefreshText(double? refreshRate) =>
        refreshRate is double rate && double.IsFinite(rate) && rate > 0
            ? rate.ToString("0.##", localization.Culture) + " Hz"
            : T("CommonNotAvailable");

    private string PeripheralCategoryKey(PeripheralCategory category) => category switch
    {
        PeripheralCategory.Usb => "PeripheralsCategoryUsb",
        PeripheralCategory.Keyboard => "PeripheralsCategoryKeyboard",
        PeripheralCategory.Mouse => "PeripheralsCategoryMouse",
        PeripheralCategory.Gamepad => "PeripheralsCategoryGamepad",
        PeripheralCategory.Webcam => "PeripheralsCategoryWebcam",
        PeripheralCategory.Dock => "PeripheralsCategoryDock",
        PeripheralCategory.Other => "PeripheralsCategoryOther",
        _ => "PeripheralsCategoryUnknown",
    };

    private string PeripheralPresenceKey(PeripheralPresence presence) => presence switch
    {
        PeripheralPresence.Present => "PeripheralsPresent",
        PeripheralPresence.Historical => "PeripheralsHistorical",
        PeripheralPresence.DriverOnly => "PeripheralsDriverOnly",
        _ => "PeripheralsPresenceUnknown",
    };

    private string PeripheralConnectionText(string? connection)
    {
        if (string.IsNullOrWhiteSpace(connection))
        {
            return T("PeripheralsConnectionUnknown");
        }

        var normalized = connection.Trim().ToUpperInvariant();
        return normalized switch
        {
            "USB" or "USBSTOR" or "WPD" => T("PeripheralsConnectionUsb"),
            "BLUETOOTH" or "BTH" => T("PeripheralsConnectionBluetooth"),
            "HID" => T("PeripheralsConnectionHid"),
            "INTERNAL" or "ROOT" or "ACPI" => T("PeripheralsConnectionInternal"),
            "SOFTWARE" or "SWD" => T("PeripheralsConnectionSoftware"),
            "UNKNOWN" => T("PeripheralsConnectionUnknown"),
            _ => connection.Trim(),
        };
    }

    private string SupplyText(PrinterSupplyInfo supply)
    {
        var kind = LocalizedOrCode(supply.KindCode);
        var state = supply.IsEmpty
            ? T("PrintersSupplyEmpty")
            : supply.IsLow
                ? T("PrintersSupplyLow")
                : !string.IsNullOrWhiteSpace(supply.LevelCode)
                    ? LocalizedOrCode(supply.LevelCode)
                    : T("PrintersSupplyUnknown");
        return $"{kind}: {state}";
    }

    private void BuildPrintersSection()
    {
        PrintersPanel.Children.Clear();
        if (snapshot is null)
        {
            AddLoadingCard(PrintersPanel);
            return;
        }

        var printers = snapshot.Printers;
        var before = displayedDeviceCount;
        AddSectionHeaderCard(
            PrintersPanel,
            SectionCodes.Printers,
            "SectionPrinters",
            actions => actions.Children.Add(CreateButton(T("PrintersOpenSettings"), () => OpenPrinterSettings(null))),
            body =>
            {
                var spoolerText = printers.SpoolerRunning is bool running
                    ? T(running ? "PrintersSpoolerRunning" : "PrintersSpoolerStopped")
                    : T("CommonUnknown");
                body.Children.Add(CreateText(
                    $"{T("CommonStatus")}: {spoolerText}",
                    13,
                    margin: new Thickness(0, 8, 0, 0)));
                if (printers.Issues.Count > 0)
                {
                    AddIssueList(body, printers.Issues, includeTitle: true);
                }
            });

        if (printers.Printers.Count == 0 && printers.Scanners.Count == 0)
        {
            AddEmptyNotice(PrintersPanel, "PrintersNoPrinters");
            return;
        }

        if (printers.Printers.Count > 0)
        {
            AddGroupTitle(PrintersPanel, "PrintersPrinters", printers.Printers.Count);
            foreach (var printer in printers.Printers)
            {
                AddPrinterCard(PrintersPanel, printer);
            }
        }
        else
        {
            AddMutedText(PrintersPanel, T("PrintersNoPrinters"));
        }

        if (printers.Scanners.Count > 0)
        {
            AddGroupTitle(PrintersPanel, "PrintersScanners", printers.Scanners.Count);
            foreach (var scanner in printers.Scanners)
            {
                AddScannerCard(PrintersPanel, scanner);
            }
        }
        else
        {
            AddMutedText(PrintersPanel, T("PrintersNoScanners"));
        }

        if (displayedDeviceCount == before)
        {
            AddEmptyNotice(PrintersPanel, "NoItems");
        }
    }

    private void AddMutedText(Panel parent, string text) =>
        parent.Children.Add(CreateText(
            text,
            13,
            foreground: FindBrush("MutedBrush", Brushes.Gray),
            margin: new Thickness(2, 4, 0, 6)));

    private void AddPrinterCard(Panel parent, PrinterRecord printer)
    {
        var connectionText = T(PrinterConnectionKey(printer.ConnectionType));
        var availabilityText = T(PrinterAvailabilityKey(printer.Availability));
        var jobCountText = printer.JobCount is int jobCount
            ? jobCount.ToString(localization.Culture)
            : T("CommonUnknown");
        var subtitle = $"{connectionText} • {availabilityText}" +
            (printer.IsDefault ? $" • {T("PrintersDefault")}" : string.Empty);
        var summary = new List<string>
        {
            $"{T("CommonStatus")}: {availabilityText}",
            $"{T("CommonConnection")}: {connectionText}",
            $"{T("CommonDefault")}: {YesNo(printer.IsDefault)}",
            $"{T("PrintersJobCount")}: {jobCountText}",
        };
        if (printer.IsQueueOnly)
        {
            summary.Add(T("PrintersQueueOnly"));
        }

        if (printer.Supplies.Count > 0)
        {
            summary.Add($"{T("CommonSupplies")}: {string.Join(", ", printer.Supplies.Select(SupplyText))}");
        }

        var details = new List<DeviceDetailLine>
        {
            new(T("CommonConnection"), connectionText),
            new(T("PrintersAvailability"), availabilityText),
            new(T("CommonDefault"), YesNo(printer.IsDefault)),
            new(T("PrintersJobCount"), jobCountText),
            new(T("PrintersDriver"), ValueOrNotAvailable(printer.DriverName)),
            new(T("PrintersPort"), ValueOrNotAvailable(printer.PortName)),
        };
        if (printer.Supplies.Count > 0)
        {
            foreach (var supply in printer.Supplies)
            {
                details.Add(new DeviceDetailLine(T("CommonSupplies"), SupplyText(supply)));
            }
        }

        var subtitleBrush = printer.IsQueueOnly || printer.Availability is PrinterAvailability.Offline or PrinterAvailability.Error
            ? FindBrush("WarningBrush", Brushes.Orange)
            : null;
        AddDeviceCard(
            parent,
            printer,
            subtitle,
            summary,
            details,
            addActions: actions =>
            {
                if (!printer.IsDefault)
                {
                    actions.Children.Add(CreateButton(T("PrintersSetDefault"), () => SetDefaultPrinter(printer)));
                }

                actions.Children.Add(CreateButton(T("PrintersOpenQueue"), () => OpenPrinterQueue(printer)));
                actions.Children.Add(CreateButton(T("PrintersOpenSettings"), () => OpenPrinterSettings(printer)));
            },
            addExtraBody: body => AddPrinterJobs(body, printer),
            subtitleBrush: subtitleBrush);
    }

    private void AddPrinterJobs(StackPanel body, PrinterRecord printer)
    {
        var container = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        container.Children.Add(CreateText(T("PrintersJobs"), 13, FontWeights.SemiBold, margin: new Thickness(0, 0, 0, 4)));
        if (printer.Jobs.Count == 0)
        {
            container.Children.Add(CreateText(
                T("PrintersNoJobs"),
                12,
                foreground: FindBrush("MutedBrush", Brushes.Gray)));
            body.Children.Add(container);
            return;
        }

        foreach (var job in printer.Jobs)
        {
            container.Children.Add(CreatePrintJobCard(printer, job));
        }

        body.Children.Add(container);
    }

    private Border CreatePrintJobCard(PrinterRecord printer, PrintJobRecord job)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10),
            Margin = new Thickness(0, 4, 0, 0),
        };
        card.SetResourceReference(Border.BackgroundProperty, "AlternateBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var content = new StackPanel();
        var header = new WrapPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(CreateText(
            $"{T("PrintersJobId")}: #{job.JobId.ToString(localization.Culture)}",
            13,
            FontWeights.SemiBold,
            margin: new Thickness(0, 0, 8, 4)));
        header.Children.Add(CreateInlineBadge(
            T(job.IsOwnedByCurrentUser ? "PrintersJobOwned" : "PrintersJobNotOwned"),
            job.IsOwnedByCurrentUser ? "GreenSurfaceBrush" : "WarningSurfaceBrush",
            job.IsOwnedByCurrentUser ? "GreenBrush" : "WarningBrush"));
        header.Children.Add(CreateInlineBadge(T(PrintJobStateKey(job.State))));
        content.Children.Add(header);

        if (job.PageCount is int pageCount)
        {
            content.Children.Add(CreateText($"{T("CommonPages")}: {pageCount.ToString(localization.Culture)}", 12));
        }

        if (job.SubmittedAt is DateTimeOffset submittedAt)
        {
            content.Children.Add(CreateText($"{T("CommonSubmitted")}: {FormatTime(submittedAt)}", 12));
        }

        if (!string.IsNullOrWhiteSpace(job.LimitationCode))
        {
            content.Children.Add(CreateText(
                $"{T("CommonLimitation")}: {LocalizedOrCode(job.LimitationCode)}",
                12,
                foreground: FindBrush("WarningBrush", Brushes.Orange)));
        }

        if (printer.JobsComplete &&
            job.JobId > 0 &&
            !string.IsNullOrWhiteSpace(job.IdentityFingerprint) &&
            job.IsOwnedByCurrentUser &&
            job.State is not (PrintJobState.Completed or PrintJobState.Deleting))
        {
            var actions = new WrapPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 8, 0, 0),
            };
            actions.Children.Add(job.State == PrintJobState.Paused
                ? CreateButton(T("PrintersResumeJob"), () => ResumePrintJob(printer, job))
                : CreateButton(T("PrintersPauseJob"), () => PausePrintJob(printer, job)));
            actions.Children.Add(CreateButton(T("PrintersCancelJob"), () => CancelPrintJob(printer, job)));
            content.Children.Add(actions);
        }

        card.Child = content;
        return card;
    }

    private void AddScannerCard(Panel parent, ScannerRecord scanner)
    {
        var presenceText = scanner.IsPresent ? T("PeripheralsPresent") : T("CommonUnknown");
        var summary = new List<string>
        {
            $"{T("PeripheralsPresence")}: {presenceText}",
        };
        var details = new List<DeviceDetailLine>
        {
            new(T("PeripheralsPresence"), presenceText),
        };
        AddDeviceCard(
            parent,
            scanner,
            $"{T("PrintersScanners")} • {presenceText}",
            summary,
            details);
    }

    private void BuildMonitorsSection()
    {
        MonitorsPanel.Children.Clear();
        if (snapshot is null)
        {
            AddLoadingCard(MonitorsPanel);
            return;
        }

        var monitors = snapshot.Monitors;
        var before = displayedDeviceCount;
        AddSectionHeaderCard(
            MonitorsPanel,
            SectionCodes.Monitors,
            "SectionMonitors",
            actions =>
            {
                var enabled = !monitors.Projection.IsRemoteSession;
                actions.Children.Add(CreateButton(T("MonitorsOpenDisplaySettings"), OpenDisplaySettings, enabled: enabled));
                actions.Children.Add(CreateButton(T("MonitorsOpenDisplaySwitch"), OpenDisplaySwitch, enabled: enabled));
                actions.Children.Add(CreateButton(T("MonitorsOpenProjection"), OpenProjectionSettings, enabled: enabled));
            },
            body =>
            {
                body.Children.Add(CreateText(
                    $"{T("MonitorsTopology")}: {T(MonitorTopologyKey(monitors.Topology))}",
                    13,
                    margin: new Thickness(0, 8, 0, 0)));
                if (monitors.Issues.Count > 0)
                {
                    AddIssueList(body, monitors.Issues, includeTitle: true);
                }
            });

        var projection = monitors.Projection;
        var projectionCard = CreateCard();
        var projectionContent = new StackPanel();
        projectionContent.Children.Add(CreateHeaderGrid(
            T("MonitorsProjectionCapability"),
            CreateBadge(ProjectionSupportText(projection.WirelessProjection), ProjectionStatus(projection.WirelessProjection))));
        AddLabeledRow(projectionContent, T("MonitorsProjectionCapability"), ProjectionSupportText(projection.WirelessProjection));
        AddLabeledRow(projectionContent, T("MonitorsWifiRadio"), ProjectionSupportText(projection.WifiRadioPresent));
        AddLabeledRow(projectionContent, T("MonitorsProjectionTarget"), YesNo(projection.ProjectionTargetAvailable));
        AddLabeledRow(projectionContent, T("CommonRemoteSession"), YesNo(projection.IsRemoteSession));
        AddLabeledRow(projectionContent, T("CommonSource"), projection.Source);
        if (!string.IsNullOrWhiteSpace(projection.LimitationCode))
        {
            AddLabeledRow(projectionContent, T("CommonLimitation"), LocalizedOrCode(projection.LimitationCode));
        }

        if (projection.IsRemoteSession)
        {
            projectionContent.Children.Add(CreateText(
                T("MonitorsRemoteSession"),
                13,
                FontWeights.SemiBold,
                FindBrush("WarningBrush", Brushes.Orange),
                new Thickness(0, 8, 0, 0)));
        }

        projectionCard.Child = projectionContent;
        MonitorsPanel.Children.Add(projectionCard);

        if (monitors.Monitors.Count == 0)
        {
            AddEmptyNotice(MonitorsPanel, "MonitorsNoMonitors");
            return;
        }

        AddGroupTitle(MonitorsPanel, "MonitorsMonitors", monitors.Monitors.Count);
        foreach (var monitor in monitors.Monitors)
        {
            AddMonitorCard(MonitorsPanel, monitor);
        }

        if (displayedDeviceCount == before)
        {
            AddEmptyNotice(MonitorsPanel, "NoItems");
        }
    }

    private void AddMonitorCard(Panel parent, MonitorRecord monitor)
    {
        var connectionText = T(MonitorConnectionKey(monitor.ConnectionType));
        var topologyText = T(MonitorTopologyKey(monitor.Topology));
        var resolutionText = MonitorResolutionText(monitor);
        var refreshText = MonitorRefreshText(monitor.RefreshRateHz);
        var subtitle = $"{connectionText} • {topologyText}" +
            (monitor.IsPrimary ? $" • {T("MonitorsPrimary")}" : string.Empty) +
            (monitor.IsProjectionTarget ? $" • {T("MonitorsProjectionTarget")}" : string.Empty);
        var summary = new List<string>
        {
            $"{T("CommonConnection")}: {connectionText}",
            $"{T("CommonResolution")}: {resolutionText}",
            $"{T("CommonRefreshRate")}: {refreshText}",
            $"{T("CommonTopology")}: {topologyText}",
            $"{T("CommonPrimary")}: {YesNo(monitor.IsPrimary)}",
            $"{T("MonitorsActive")}: {YesNo(monitor.IsActive)}",
            $"{T("MonitorsProjectionTarget")}: {YesNo(monitor.IsProjectionTarget)}",
        };
        var details = new List<DeviceDetailLine>
        {
            new(T("MonitorsGdiName"), ValueOrNotAvailable(monitor.GdiDeviceName)),
            new(T("MonitorsDevicePath"), ValueOrNotAvailable(monitor.DevicePath)),
            new(T("MonitorsPhysicalDisplay"), YesNo(monitor.IsPhysical)),
            new(T("MonitorsProjectionTarget"), YesNo(monitor.IsProjectionTarget)),
            new(T("MonitorsActive"), YesNo(monitor.IsActive)),
            new(T("CommonPrimary"), YesNo(monitor.IsPrimary)),
            new(T("CommonResolution"), resolutionText),
            new(T("CommonRefreshRate"), refreshText),
            new(T("CommonTopology"), topologyText),
            new(T("CommonConnection"), connectionText),
        };
        var subtitleBrush = monitor.IsProjectionTarget
            ? FindBrush("AccentBrush", Brushes.MediumPurple)
            : null;
        AddDeviceCard(
            parent,
            monitor,
            subtitle,
            summary,
            details,
            subtitleBrush: subtitleBrush);
    }

    private void BuildPeripheralsSection()
    {
        PeripheralsPanel.Children.Clear();
        if (snapshot is null)
        {
            AddLoadingCard(PeripheralsPanel);
            return;
        }

        var peripherals = snapshot.Peripherals;
        var before = displayedDeviceCount;
        AddSectionHeaderCard(
            PeripheralsPanel,
            SectionCodes.Peripherals,
            "SectionPeripherals",
            actions => actions.Children.Add(CreateButton(T("PeripheralsOpenSettings"), () => OpenPeripheralSettings(null))),
            body =>
            {
                if (peripherals.Issues.Count > 0)
                {
                    AddIssueList(body, peripherals.Issues, includeTitle: true);
                }
            });

        if (peripherals.Peripherals.Count == 0)
        {
            AddEmptyNotice(PeripheralsPanel, "PeripheralsNoDevices");
            return;
        }

        AddGroupTitle(PeripheralsPanel, "CommonDevices", peripherals.Peripherals.Count);
        foreach (var peripheral in peripherals.Peripherals)
        {
            AddPeripheralCard(PeripheralsPanel, peripheral);
        }

        if (displayedDeviceCount == before)
        {
            AddEmptyNotice(PeripheralsPanel, "NoItems");
        }
    }

    private void AddPeripheralCard(Panel parent, PeripheralRecord peripheral)
    {
        var categoryText = T(PeripheralCategoryKey(peripheral.Category));
        var presenceText = T(PeripheralPresenceKey(peripheral.Presence));
        var connectionText = PeripheralConnectionText(peripheral.ConnectionType);
        var summary = new List<string>
        {
            $"{T("CommonConnection")}: {connectionText}",
            $"{T("PeripheralsPresence")}: {presenceText}",
        };
        if (peripheral.ProblemCode is int problemCode && problemCode != 0)
        {
            summary.Add($"{T("PeripheralsProblemCode")}: {problemCode.ToString(localization.Culture)}");
        }

        if (!string.IsNullOrWhiteSpace(peripheral.Manufacturer))
        {
            summary.Add($"{T("CommonManufacturer")}: {peripheral.Manufacturer}");
        }

        if (!string.IsNullOrWhiteSpace(peripheral.Driver?.Version))
        {
            summary.Add($"{T("CommonVersion")}: {peripheral.Driver.Version}");
        }

        var details = new List<DeviceDetailLine>
        {
            new(T("PeripheralsCategory"), categoryText),
            new(T("PeripheralsConnection"), connectionText),
            new(T("PeripheralsPresence"), presenceText),
            new(T("CommonManufacturer"), ValueOrNotAvailable(peripheral.Manufacturer)),
            new(T("CommonDeviceClass"), ValueOrNotAvailable(peripheral.DeviceClass)),
            new(T("CommonEnumerator"), ValueOrNotAvailable(peripheral.EnumeratorName)),
            new(T("CommonInstanceId"), ValueOrNotAvailable(peripheral.InstanceId)),
            new(T("CommonContainerId"), ValueOrNotAvailable(peripheral.Identity.ContainerId)),
        };
        if (peripheral.ProblemCode is int code)
        {
            details.Add(new DeviceDetailLine(T("PeripheralsProblemCode"), code.ToString(localization.Culture)));
        }

        if (peripheral.Driver is null)
        {
            details.Add(new DeviceDetailLine(T("PeripheralsDriver"), T("CommonNotAvailable")));
        }
        else
        {
            details.Add(new DeviceDetailLine(T("PeripheralsDriverProvider"), ValueOrNotAvailable(peripheral.Driver.Provider)));
            details.Add(new DeviceDetailLine(T("PeripheralsDriverVersion"), ValueOrNotAvailable(peripheral.Driver.Version)));
            details.Add(new DeviceDetailLine(T("PeripheralsDriverDate"), ValueOrNotAvailable(peripheral.Driver.Date)));
            if (!string.IsNullOrWhiteSpace(peripheral.Driver.ServiceName))
            {
                details.Add(new DeviceDetailLine(T("CommonService"), peripheral.Driver.ServiceName));
            }
        }

        var subtitleBrush = peripheral.Presence == PeripheralPresence.Present
            ? null
            : FindBrush("WarningBrush", Brushes.Orange);
        AddDeviceCard(
            parent,
            peripheral,
            $"{categoryText} • {presenceText}",
            summary,
            details,
            addActions: actions => actions.Children.Add(CreateButton(
                T("PeripheralsOpenSettings"),
                () => OpenPeripheralSettings(peripheral))),
            subtitleBrush: subtitleBrush);
    }
}
