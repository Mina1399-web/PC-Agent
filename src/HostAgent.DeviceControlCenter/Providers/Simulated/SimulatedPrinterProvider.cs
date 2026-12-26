using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Providers.Simulated;

public sealed class SimulatedPrinterProvider(TimeProvider? clock = null) : IPrinterProvider
{
    private readonly TimeProvider timeProvider = clock ?? TimeProvider.System;

    public bool IsSimulated => true;

    public Task<PrinterSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var measuredAt = timeProvider.GetUtcNow();

        var office = new PrinterRecord
        {
            Identity = new DeviceIdentity("printer", "Simulated Office Printer"),
            IdentityFingerprint = "Simulated Office Printer|USB001",
            DisplayName = "Simulated Office Printer",
            Status = DeviceStatus.Available,
            MeasuredAt = measuredAt,
            Source = "simulated",
            IsDefault = true,
            Availability = PrinterAvailability.Available,
            ConnectionType = PrinterConnectionType.Local,
            JobCount = 2,
            DriverName = "Simulated Office Driver",
            PortName = "USB001",
            Supplies =
            [
                new PrinterSupplyInfo("toner", "present", false, false),
                new PrinterSupplyInfo("paper", "ok", false, false),
            ],
            Jobs =
            [
                new PrintJobRecord
                {
                    JobId = 101,
                    IdentityFingerprint = PrintJobIdentity.ComputeFingerprint(
                        "Simulated Office Printer",
                        101,
                        measuredAt.AddMinutes(-5),
                        "simulated-owner"),
                    IsOwnedByCurrentUser = true,
                    State = PrintJobState.Normal,
                    PageCount = 3,
                    SubmittedAt = measuredAt.AddMinutes(-5),
                },
                new PrintJobRecord
                {
                    JobId = 102,
                    IdentityFingerprint = PrintJobIdentity.ComputeFingerprint(
                        "Simulated Office Printer",
                        102,
                        measuredAt.AddMinutes(-2),
                        "simulated-other"),
                    IsOwnedByCurrentUser = false,
                    State = PrintJobState.Printing,
                    PageCount = 12,
                    SubmittedAt = measuredAt.AddMinutes(-2),
                },
            ],
        };

        var label = new PrinterRecord
        {
            Identity = new DeviceIdentity("printer", "Simulated Label Printer"),
            IdentityFingerprint = "Simulated Label Printer|USB002",
            DisplayName = "Simulated Label Printer",
            Status = DeviceStatus.Unavailable,
            MeasuredAt = measuredAt,
            Source = "simulated",
            Availability = PrinterAvailability.Offline,
            ConnectionType = PrinterConnectionType.Local,
            JobCount = 0,
            DriverName = "Simulated Label Driver",
            PortName = "USB002",
            Supplies = [new PrinterSupplyInfo("paper", "low", true, false)],
        };

        var network = new PrinterRecord
        {
            Identity = new DeviceIdentity("printer", "Simulated Network Queue"),
            IdentityFingerprint = "Simulated Network Queue|192.0.2.10:9100",
            DisplayName = "Simulated Network Queue",
            Status = DeviceStatus.Partial,
            MeasuredAt = measuredAt,
            Source = "simulated",
            Availability = PrinterAvailability.QueueOnly,
            ConnectionType = PrinterConnectionType.Network,
            JobCount = 0,
            DriverName = "Simulated Network Driver",
            PortName = "192.0.2.10:9100",
            LimitationCode = "queue_only",
        };

        var pdf = new PrinterRecord
        {
            Identity = new DeviceIdentity("printer", "Simulated PDF Queue"),
            IdentityFingerprint = "Simulated PDF Queue|PORTPROMPT:",
            DisplayName = "Simulated PDF Queue",
            Status = DeviceStatus.Partial,
            MeasuredAt = measuredAt,
            Source = "simulated",
            Availability = PrinterAvailability.QueueOnly,
            ConnectionType = PrinterConnectionType.Virtual,
            JobCount = 0,
            DriverName = "Simulated PDF Driver",
            PortName = "PORTPROMPT:",
        };

        var scanner = new ScannerRecord
        {
            Identity = new DeviceIdentity("scanner", "sim-scanner:flatbed"),
            IdentityFingerprint = "sim-scanner:flatbed|SIMWIA",
            DisplayName = "Simulated Flatbed Scanner",
            IsPresent = true,
            Status = DeviceStatus.Available,
            MeasuredAt = measuredAt,
            Source = "simulated",
        };

        return Task.FromResult(new PrinterSnapshot
        {
            MeasuredAt = measuredAt,
            Source = "simulated",
            SpoolerRunning = true,
            Printers = [office, label, network, pdf],
            Scanners = [scanner],
        });
    }

    public Task<OperationResult> SetDefaultPrinterAsync(string printerFullName, string? expectedFingerprint, bool confirmed, CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionPrinterDefaultSet", printerFullName));

    public Task<OperationResult> PauseJobAsync(string printerFullName, string? expectedJobFingerprint, int jobId, bool confirmed, CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionPrinterJobPaused", $"{printerFullName}#{jobId}"));

    public Task<OperationResult> ResumeJobAsync(string printerFullName, string? expectedJobFingerprint, int jobId, bool confirmed, CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionPrinterJobResumed", $"{printerFullName}#{jobId}"));

    public Task<OperationResult> CancelJobAsync(string printerFullName, string? expectedJobFingerprint, int jobId, bool confirmed, CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionPrinterJobCancelled", $"{printerFullName}#{jobId}"));

    public Task<OperationResult> OpenPrinterQueueAsync(string printerFullName, string? expectedFingerprint, CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionOpenSystemDialog", printerFullName));

    public Task<OperationResult> OpenPrinterSettingsAsync(string? printerFullName, CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionOpenSystemDialog", printerFullName ?? "printer-settings"));
}
