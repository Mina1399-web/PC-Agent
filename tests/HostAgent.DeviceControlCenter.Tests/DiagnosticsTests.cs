using HostAgent.DeviceControlCenter.Diagnostics;
using HostAgent.DeviceControlCenter.Models;
using Xunit;

namespace HostAgent.DeviceControlCenter.Tests;

public sealed class AudioDiagnosticsTests
{
    [Fact]
    public void MissingDefaultOutput_IsBlockingError_AndDoesNotPretendHealthy()
    {
        var snapshot = TestSnapshots.Audio(
            TestSnapshots.Playback("speaker", isDefault: false),
            TestSnapshots.Capture("mic"));

        var result = AudioDiagnostics.Evaluate(snapshot);

        Assert.Contains(result.Issues, issue => issue.Code == "IssueAudioNoDefaultOutput" && issue.IsBlocking && issue.Severity == IssueSeverity.Error);
        Assert.Equal("no_default_output", result.LimitationCode);
        Assert.True(result.Endpoints[0].Status == DeviceStatus.Available);
    }

    [Fact]
    public void NoDevices_AndServiceStates_AreReported()
    {
        var empty = AudioDiagnostics.Evaluate(TestSnapshots.Audio());
        Assert.Contains(empty.Issues, issue => issue.Code == "IssueAudioNoDevices");
        Assert.Contains(empty.Issues, issue => issue.Code == "IssueAudioNoDefaultOutput");

        var stopped = AudioDiagnostics.Evaluate(TestSnapshots.Audio() with { ServiceStatus = AudioServiceStatus.Stopped });
        Assert.Contains(stopped.Issues, issue => issue.Code == "IssueAudioServiceStopped" && issue.IsBlocking);

        var denied = AudioDiagnostics.Evaluate(TestSnapshots.Audio() with { ServiceStatus = AudioServiceStatus.AccessDenied });
        Assert.Contains(denied.Issues, issue => issue.Code == "IssueAudioServiceAccessDenied" && issue.IsBlocking);

        var unknown = AudioDiagnostics.Evaluate(TestSnapshots.Audio() with { ServiceStatus = AudioServiceStatus.Unknown });
        Assert.Contains(unknown.Issues, issue => issue.Code == "IssueSourceUnavailable");
    }

    [Fact]
    public void MutedDefault_AndMissingMixer_AndInvalidSessions_AreReported()
    {
        var shared = new AudioSessionRecord
        {
            SessionId = "s1",
            SessionInstanceId = "i1",
            Volume = 0.5f,
            Muted = false,
            State = AudioSessionState.Active,
            IsShared = true,
        };
        var expired = new AudioSessionRecord
        {
            SessionId = "s2",
            SessionInstanceId = "i2",
            Volume = 0.2f,
            Muted = false,
            State = AudioSessionState.Expired,
        };
        var unavailable = new AudioSessionRecord
        {
            SessionId = "s3",
            SessionInstanceId = "i3",
            State = AudioSessionState.Active,
        };
        var mutedDefault = TestSnapshots.Playback(
            "speaker",
            isDefault: true,
            muted: true,
            supportsMixer: false,
            sessions: [shared, expired, unavailable]);
        var unplugged = TestSnapshots.Playback("hdmi", state: AudioEndpointState.Unplugged);

        var result = AudioDiagnostics.Evaluate(TestSnapshots.Audio(mutedDefault, unplugged));

        Assert.Contains(result.Endpoints[0].Issues, issue => issue.Code == "IssueAudioDefaultOutputMuted");
        Assert.Contains(result.Endpoints[0].Issues, issue => issue.Code == "IssueAudioNoSessionMixer");
        Assert.Contains(result.Endpoints[0].Issues, issue => issue.Code == "IssueAudioSessionShared");
        Assert.Contains(result.Endpoints[0].Issues, issue => issue.Code == "IssueAudioSessionExpired");
        Assert.Contains(result.Endpoints[0].Issues, issue => issue.Code == "IssueAudioSessionUnavailable");
        Assert.Equal(DeviceStatus.Partial, result.Endpoints[0].Status);
        Assert.Equal(DeviceStatus.Unavailable, result.Endpoints[1].Status);
        Assert.Equal("session_volume_unavailable", result.Endpoints[0].Sessions[2].LimitationCode);
    }
}

public sealed class BluetoothDiagnosticsTests
{
    [Fact]
    public void NoAdapter_IsNotSupported_AndWarns()
    {
        var result = BluetoothDiagnostics.Evaluate(TestSnapshots.Bluetooth());

        Assert.Contains(result.Issues, issue => issue.Code == "IssueBluetoothNoAdapter" && issue.Severity == IssueSeverity.Warning);
        Assert.Equal("no_adapter", result.LimitationCode);
    }

    [Fact]
    public void RadioStates_AndDevices_AreClassified()
    {
        var off = TestSnapshots.Adapter("a1", BluetoothRadioState.Off);
        var disabled = TestSnapshots.Adapter("a2", BluetoothRadioState.Disabled);
        var missing = TestSnapshots.Adapter("a3", BluetoothRadioState.On, present: false);
        var paired = TestSnapshots.BluetoothDevice("d1", BluetoothConnectionState.Paired, paired: true, connected: false);
        var connected = TestSnapshots.BluetoothDevice(
            "d2",
            BluetoothConnectionState.Paired,
            paired: true,
            connected: true,
            battery: new BluetoothBatteryInfo(120, "test", TestSnapshots.MeasuredAt));
        var unknown = TestSnapshots.BluetoothDevice("d3", BluetoothConnectionState.Unknown, category: BluetoothDeviceCategory.Unknown);

        var result = BluetoothDiagnostics.Evaluate(TestSnapshots.Bluetooth([off, disabled, missing], [paired, connected, unknown]));

        Assert.Contains(result.Adapters[0].Issues, issue => issue.Code == "IssueBluetoothRadioOff");
        Assert.Contains(result.Adapters[1].Issues, issue => issue.Code == "IssueBluetoothRadioDisabled");
        Assert.Equal(DeviceStatus.Unavailable, result.Adapters[2].Status);
        Assert.Contains(result.Devices[0].Issues, issue => issue.Code == "IssueBluetoothPairedOnly");
        Assert.Equal(DeviceStatus.Available, result.Devices[1].Status);
        Assert.Null(result.Devices[1].Battery);
        Assert.Equal("battery_invalid", result.Devices[1].LimitationCode);
        Assert.Contains(result.Devices[2].Issues, issue => issue.Code == "IssueBluetoothDeviceUnknown");
    }
}

public sealed class PrinterDiagnosticsTests
{
    [Fact]
    public void SpoolerAndMissingPrinters_AreReported()
    {
        var stopped = PrinterDiagnostics.Evaluate(TestSnapshots.Printers(spoolerRunning: false));
        Assert.Contains(stopped.Issues, issue => issue.Code == "IssuePrinterSpoolerStopped" && issue.IsBlocking);
        Assert.Contains(stopped.Issues, issue => issue.Code == "IssuePrinterNoPrinters");
        Assert.Contains(stopped.Issues, issue => issue.Code == "IssuePrinterNoScanners");

        var unknown = PrinterDiagnostics.Evaluate(TestSnapshots.Printers(spoolerRunning: null));
        Assert.Contains(unknown.Issues, issue => issue.Code == "IssuePrinterSpoolerUnknown");
    }

    [Fact]
    public void Availability_JobsAndSupplies_AreMappedWithoutInventingValues()
    {
        var offline = TestSnapshots.Printer("offline", isDefault: true, availability: PrinterAvailability.Offline, jobCount: null);
        var error = TestSnapshots.Printer("error", availability: PrinterAvailability.Error, supplies: [new PrinterSupplyInfo("toner", "empty", false, true)]);
        var queue = TestSnapshots.Printer("queue", availability: PrinterAvailability.QueueOnly, supplies: []);
        var unknown = TestSnapshots.Printer("unknown", availability: PrinterAvailability.Unknown, supplies: [new PrinterSupplyInfo("paper", "low", true, false)]);
        var scanner = TestSnapshots.Scanner("scanner", present: false);

        var result = PrinterDiagnostics.Evaluate(TestSnapshots.Printers([offline, error, queue, unknown], [scanner]));

        Assert.Equal(DeviceStatus.Unavailable, result.Printers[0].Status);
        Assert.Contains(result.Printers[0].Issues, issue => issue.Code == "IssuePrinterOffline");
        Assert.Equal(DeviceStatus.Error, result.Printers[1].Status);
        Assert.Contains(result.Printers[1].Issues, issue => issue.Code == "IssuePrinterSupplyEmpty");
        Assert.Equal(DeviceStatus.Partial, result.Printers[2].Status);
        Assert.Equal("supply_state_unavailable", result.Printers[2].LimitationCode);
        Assert.Equal(DeviceStatus.Partial, result.Printers[3].Status);
        Assert.Equal(DeviceStatus.Unavailable, result.Scanners[0].Status);
    }

    [Fact]
    public void NoDefaultPrinter_AndPendingJobs_AreReported()
    {
        var printer = TestSnapshots.Printer(
            "p1",
            isDefault: false,
            jobCount: 2,
            jobs: [new PrintJobRecord { JobId = 1, IsOwnedByCurrentUser = true, State = PrintJobState.Normal }]);

        var result = PrinterDiagnostics.Evaluate(TestSnapshots.Printers([printer], [TestSnapshots.Scanner("s1")]));

        Assert.Contains(result.Issues, issue => issue.Code == "IssuePrinterNoDefault");
        Assert.Contains(result.Printers[0].Issues, issue => issue.Code == "IssuePrinterJobsPending");
    }
}

public sealed class MonitorDiagnosticsTests
{
    [Fact]
    public void EmptyMonitors_AndRemoteSession_AreReported()
    {
        var projection = new ProjectionCapability
        {
            WirelessProjection = ProjectionSupportState.Unknown,
            IsRemoteSession = true,
        };

        var result = MonitorDiagnostics.Evaluate(TestSnapshots.Monitors([], projection, DisplayTopology.Unknown));

        Assert.Contains(result.Issues, issue => issue.Code == "IssueMonitorNoMonitors");
        Assert.Contains(result.Issues, issue => issue.Code == "IssueMonitorRemoteSessionProtected" && issue.IsBlocking);
        Assert.Contains(result.Issues, issue => issue.Code == "IssueMonitorProjectionUnknown");
        Assert.Contains(result.Issues, issue => issue.Code == "IssueMonitorTopologyUnknown");
    }

    [Fact]
    public void ProjectionStates_AreNotAssumedSupported()
    {
        var unsupported = MonitorDiagnostics.Evaluate(TestSnapshots.Monitors(
            [TestSnapshots.Monitor("m1")],
            new ProjectionCapability { WirelessProjection = ProjectionSupportState.NotSupported }));
        Assert.Contains(unsupported.Issues, issue => issue.Code == "IssueMonitorProjectionUnsupported");

        var target = MonitorDiagnostics.Evaluate(TestSnapshots.Monitors(
            [TestSnapshots.Monitor("m2", projectionTarget: true, connection: MonitorConnectionType.Miracast)],
            new ProjectionCapability
            {
                WirelessProjection = ProjectionSupportState.Supported,
                ProjectionTargetAvailable = true,
            }));
        Assert.Contains(target.Issues, issue => issue.Code == "IssueMonitorProjectionTargetActive");
        Assert.Contains(target.Monitors[0].Issues, issue => issue.Code == "IssueMonitorProjectionTargetActive");
    }

    [Fact]
    public void InvalidResolutionAndRefresh_AreTreatedAsUnknown()
    {
        var monitor = TestSnapshots.Monitor("m1", width: 0, height: -1, refresh: 0);

        var result = MonitorDiagnostics.Evaluate(TestSnapshots.Monitors([monitor]));

        Assert.Null(result.Monitors[0].Width);
        Assert.Null(result.Monitors[0].Height);
        Assert.Null(result.Monitors[0].RefreshRateHz);
        Assert.Equal(DeviceStatus.Partial, result.Monitors[0].Status);
        Assert.Contains(result.Monitors[0].Issues, issue => issue.Code == "IssueMonitorDisplayConfigUnavailable");
        Assert.Contains(result.Monitors[0].Issues, issue => issue.Code == "IssueMonitorRefreshUnknown");
    }
}

public sealed class PeripheralDiagnosticsTests
{
    [Fact]
    public void EmptySnapshot_ReportsNoneFound()
    {
        var result = PeripheralDiagnostics.Evaluate(TestSnapshots.Peripherals());

        Assert.Contains(result.Issues, issue => issue.Code == "IssuePeripheralNoneFound");
    }

    [Fact]
    public void PresenceProblemsAndCategoryHints_AreMapped()
    {
        var present = TestSnapshots.Peripheral("p1", category: PeripheralCategory.Keyboard);
        var problem = TestSnapshots.Peripheral("p2", category: PeripheralCategory.Webcam, problemCode: 43);
        var historical = TestSnapshots.Peripheral("p3", PeripheralPresence.Historical);
        var driverOnly = TestSnapshots.Peripheral("p4", PeripheralPresence.DriverOnly);
        var unknown = TestSnapshots.Peripheral("p5", PeripheralPresence.Unknown, PeripheralCategory.Unknown);
        var dock = TestSnapshots.Peripheral("p6", category: PeripheralCategory.Dock);
        var gamepad = TestSnapshots.Peripheral("p7", category: PeripheralCategory.Gamepad);

        var result = PeripheralDiagnostics.Evaluate(TestSnapshots.Peripherals(present, problem, historical, driverOnly, unknown, dock, gamepad));

        Assert.Equal(DeviceStatus.Available, result.Peripherals[0].Status);
        Assert.Equal(DeviceStatus.Error, result.Peripherals[1].Status);
        Assert.Contains(result.Peripherals[1].Issues, issue => issue.Code == "IssuePeripheralProblemDetected");
        Assert.Contains(result.Peripherals[1].Issues, issue => issue.Code == "IssuePeripheralWebcamPresent");
        Assert.Equal(DeviceStatus.Unavailable, result.Peripherals[2].Status);
        Assert.Contains(result.Peripherals[2].Issues, issue => issue.Code == "IssuePeripheralHistoricalRecord");
        Assert.Contains(result.Peripherals[3].Issues, issue => issue.Code == "IssuePeripheralDriverOnly");
        Assert.Equal(DeviceStatus.Partial, result.Peripherals[4].Status);
        Assert.Contains(result.Peripherals[4].Issues, issue => issue.Code == "IssueSourceUnavailable");
        Assert.Contains(result.Peripherals[5].Issues, issue => issue.Code == "IssuePeripheralDockPresent");
        Assert.Contains(result.Peripherals[6].Issues, issue => issue.Code == "IssuePeripheralGamepadPresent");
    }
}

public sealed class OverviewBuilderTests
{
    [Fact]
    public void IncompleteAudioEnumeration_IsVisibleAsPartial()
    {
        var audio = AudioDiagnostics.Evaluate(TestSnapshots.Audio(
            TestSnapshots.Playback("spk", isDefault: false)) with { PlaybackEndpointsComplete = false });
        var bluetooth = BluetoothDiagnostics.Evaluate(TestSnapshots.Bluetooth());
        var printers = PrinterDiagnostics.Evaluate(TestSnapshots.Printers());
        var monitors = MonitorDiagnostics.Evaluate(TestSnapshots.Monitors());
        var peripherals = PeripheralDiagnostics.Evaluate(TestSnapshots.Peripherals());

        var overview = OverviewBuilder.Build(audio, bluetooth, printers, monitors, peripherals, TestSnapshots.MeasuredAt);
        var audioSection = Assert.Single(overview.Sections, section => section.SectionCode == SectionCodes.Audio);

        Assert.Equal(DeviceStatus.Partial, audioSection.Status);
        Assert.Contains(audioSection.Issues, issue => issue.Code == "IssueAudioEndpointEnumerationIncomplete");
        Assert.DoesNotContain(audio.Issues, issue => issue.Code == "IssueAudioNoDefaultOutput");
        Assert.DoesNotContain(audio.Issues, issue => issue.Code == "IssueAudioNoDevices");
        Assert.NotEqual("no_default_output", audio.LimitationCode);

        var incompleteEmpty = AudioDiagnostics.Evaluate(TestSnapshots.Audio() with
        {
            PlaybackEndpointsComplete = false,
            CaptureEndpointsComplete = false,
        });
        Assert.DoesNotContain(incompleteEmpty.Issues, issue => issue.Code == "IssueAudioNoDefaultOutput");
        Assert.DoesNotContain(incompleteEmpty.Issues, issue => issue.Code == "IssueAudioNoDevices");
        Assert.NotEqual("no_default_output", incompleteEmpty.LimitationCode);
        Assert.Null(incompleteEmpty.LimitationCode);
    }

    [Fact]
    public void EmptyBluetoothEnumeration_IsUnavailableWhenIncomplete_AndNotSupportedWhenComplete()
    {
        var audio = AudioDiagnostics.Evaluate(TestSnapshots.Audio());
        var printers = PrinterDiagnostics.Evaluate(TestSnapshots.Printers());
        var monitors = MonitorDiagnostics.Evaluate(TestSnapshots.Monitors());
        var peripherals = PeripheralDiagnostics.Evaluate(TestSnapshots.Peripherals());

        var incompleteBluetooth = BluetoothDiagnostics.Evaluate(
            TestSnapshots.Bluetooth() with { AdaptersComplete = false, DevicesComplete = false });
        var incompleteOverview = OverviewBuilder.Build(audio, incompleteBluetooth, printers, monitors, peripherals, TestSnapshots.MeasuredAt);
        var incompleteSection = Assert.Single(incompleteOverview.Sections, section => section.SectionCode == SectionCodes.Bluetooth);

        var completeBluetooth = BluetoothDiagnostics.Evaluate(TestSnapshots.Bluetooth());
        var completeOverview = OverviewBuilder.Build(audio, completeBluetooth, printers, monitors, peripherals, TestSnapshots.MeasuredAt);
        var completeSection = Assert.Single(completeOverview.Sections, section => section.SectionCode == SectionCodes.Bluetooth);

        Assert.Equal(DeviceStatus.Unavailable, incompleteSection.Status);
        Assert.DoesNotContain(incompleteBluetooth.Issues, issue => issue.Code == "IssueBluetoothNoAdapter");
        Assert.Null(incompleteBluetooth.LimitationCode);
        Assert.Equal(DeviceStatus.NotSupported, completeSection.Status);
        Assert.Contains(completeBluetooth.Issues, issue => issue.Code == "IssueBluetoothNoAdapter");
        Assert.Equal("no_adapter", completeBluetooth.LimitationCode);
    }

    [Fact]
    public void Overview_AggregatesAllSections_AndComputesStatus()
    {
        var audio = AudioDiagnostics.Evaluate(TestSnapshots.Audio(TestSnapshots.Playback("spk", isDefault: true)));
        var bluetooth = BluetoothDiagnostics.Evaluate(TestSnapshots.Bluetooth(
            [TestSnapshots.Adapter("bt")],
            [TestSnapshots.BluetoothDevice("hp", connected: true)]));
        var printers = PrinterDiagnostics.Evaluate(TestSnapshots.Printers(
            [TestSnapshots.Printer("p", isDefault: true)],
            [TestSnapshots.Scanner("s")]));
        var monitors = MonitorDiagnostics.Evaluate(TestSnapshots.Monitors([TestSnapshots.Monitor("m", primary: true)]));
        var peripherals = PeripheralDiagnostics.Evaluate(TestSnapshots.Peripherals(TestSnapshots.Peripheral("k")));

        var overview = OverviewBuilder.Build(audio, bluetooth, printers, monitors, peripherals, TestSnapshots.MeasuredAt);

        Assert.Equal(5, overview.Sections.Count);
        Assert.Equal(7, overview.DeviceCount);
        Assert.True(overview.DeviceCount > 0);
        Assert.Contains(overview.Sections, section => section.SectionCode == SectionCodes.Audio);
        Assert.Contains(overview.Sections, section => section.SectionCode == SectionCodes.Peripherals);
    }

    [Fact]
    public void ErrorsDominateOverallStatus()
    {
        var audio = AudioDiagnostics.Evaluate(TestSnapshots.Audio(TestSnapshots.Playback("spk", isDefault: true)));
        var bluetooth = BluetoothDiagnostics.Evaluate(TestSnapshots.Bluetooth([TestSnapshots.Adapter("bt")]));
        var printers = PrinterDiagnostics.Evaluate(TestSnapshots.Printers(
            [TestSnapshots.Printer("p", isDefault: true, availability: PrinterAvailability.Error)],
            [TestSnapshots.Scanner("s")]));
        var monitors = MonitorDiagnostics.Evaluate(TestSnapshots.Monitors([TestSnapshots.Monitor("m")]));
        var peripherals = PeripheralDiagnostics.Evaluate(TestSnapshots.Peripherals(TestSnapshots.Peripheral("k")));

        var overview = OverviewBuilder.Build(audio, bluetooth, printers, monitors, peripherals, TestSnapshots.MeasuredAt);

        Assert.Equal(DeviceStatus.Error, overview.Status);
        Assert.True(overview.ProblemCount > 0);
    }
}
