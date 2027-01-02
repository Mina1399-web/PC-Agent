using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace HostAgent.DeviceControlCenter.Models;

public enum PrinterConnectionType
{
    Local,
    Network,
    Virtual,
    Unknown,
}

public enum PrinterAvailability
{
    Available,
    QueueOnly,
    Offline,
    Error,
    Unknown,
}

public enum PrintJobState
{
    Unknown,
    Normal,
    Paused,
    Error,
    Printing,
    Spooling,
    Deleting,
    Completed,
}

public sealed record PrinterSupplyInfo(string KindCode, string? LevelCode, bool IsLow, bool IsEmpty);

public sealed record PrintJobRecord
{
    public required int JobId { get; init; }

    public string? IdentityFingerprint { get; init; }

    public bool IsOwnedByCurrentUser { get; init; }

    public PrintJobState State { get; init; } = PrintJobState.Unknown;

    public int? PageCount { get; init; }

    public DateTimeOffset? SubmittedAt { get; init; }

    public string? LimitationCode { get; init; }
}

public static class PrintJobIdentity
{
    public static string? ComputeFingerprint(string? printerFullName, int jobId, DateTimeOffset? submittedAt, string? submitter)
    {
        if (string.IsNullOrWhiteSpace(printerFullName) ||
            jobId <= 0 ||
            submittedAt is null ||
            string.IsNullOrWhiteSpace(submitter))
        {
            return null;
        }

        var normalizedSubmitter = submitter.Trim().ToUpperInvariant();
        var submitterHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedSubmitter)));
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{printerFullName.Trim()}|{jobId}|{submittedAt.Value.ToUniversalTime().Ticks}|{submitterHash}");
    }
}

public sealed record PrinterRecord : DeviceRecord
{
    public bool IsDefault { get; init; }

    public PrinterAvailability Availability { get; init; } = PrinterAvailability.Unknown;

    public PrinterConnectionType ConnectionType { get; init; } = PrinterConnectionType.Unknown;

    public int? JobCount { get; init; }

    public bool IsQueueOnly => Availability == PrinterAvailability.QueueOnly;

    public string? DriverName { get; init; }

    public string? PortName { get; init; }

    public IReadOnlyList<PrinterSupplyInfo> Supplies { get; init; } = [];

    public IReadOnlyList<PrintJobRecord> Jobs { get; init; } = [];

    public bool JobsComplete { get; init; } = true;

    // Separate read-only native evidence for pause/resume. Never use display/legacy jobs
    // as a substitute when this capture is unavailable or incomplete.
    public IReadOnlyList<PrintJobRecord>? NativeControlJobs { get; init; }
}

public sealed record ScannerRecord : DeviceRecord
{
    public bool IsPresent { get; init; } = true;
}

public sealed record PrinterSnapshot
{
    public required DateTimeOffset MeasuredAt { get; init; }

    public required string Source { get; init; }

    public bool? SpoolerRunning { get; init; }

    public IReadOnlyList<PrinterRecord> Printers { get; init; } = [];

    public IReadOnlyList<ScannerRecord> Scanners { get; init; } = [];

    public IReadOnlyList<DeviceIssue> Issues { get; init; } = [];

    public string? LimitationCode { get; init; }
}
