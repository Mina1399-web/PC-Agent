using System.Collections;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Printing;
using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Providers.Live;

public sealed partial class WindowsPrinterProvider : IPrinterProvider
{
    private const int ScannerLimit = 64;
    private const int JobLimit = 256;
    internal const int WiaDipDevDesc = 4;
    internal const int WiaDipDevName = 7;
    private readonly ISystemLauncher systemLauncher;
    private readonly TimeProvider timeProvider;

    public WindowsPrinterProvider(ISystemLauncher? launcher = null, TimeProvider? clock = null)
    {
        timeProvider = clock ?? TimeProvider.System;
        systemLauncher = launcher ?? new WindowsSystemLauncher(timeProvider);
    }

    public bool IsSimulated => false;

    public Task<PrinterSnapshot> ReadAsync(CancellationToken cancellationToken) =>
        Task.Run(() => ReadCore(cancellationToken, includeScanners: true), cancellationToken);

    private PrinterSnapshot ReadCore(CancellationToken cancellationToken, bool includeScanners)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var measuredAt = timeProvider.GetUtcNow();
        var issues = new List<DeviceIssue>();
        var serviceState = WindowsNativeHelpers.QueryService("Spooler");
        bool? spoolerRunning = serviceState switch
        {
            WindowsServiceState.Running => true,
            WindowsServiceState.Stopped or WindowsServiceState.NotFound => false,
            _ => null,
        };

        if (serviceState == WindowsServiceState.AccessDenied)
        {
            issues.Add(new DeviceIssue("IssueAccessDenied", IssueSeverity.Warning));
        }

        var printers = new List<PrinterRecord>();
        try
        {
            using var server = new LocalPrintServer();
            cancellationToken.ThrowIfCancellationRequested();
            var defaultFullName = TryReadDefaultFullName(server);
            var queues = server.GetPrintQueues([EnumeratedPrintQueueTypes.Local, EnumeratedPrintQueueTypes.Connections]);
            foreach (var queue in queues)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ReadQueue(queue, defaultFullName, measuredAt, printers, issues, cancellationToken, includeScanners);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            var denied = IsAccessDenied(exception);
            issues.Add(new DeviceIssue(denied ? "IssueAccessDenied" : "IssueProviderFailed", IssueSeverity.Error, null, true));
        }

        ScannerRecord[] scanners = [];
        string? scannerLimitation = null;
        if (includeScanners)
        {
            scanners = ReadScanners(measuredAt, cancellationToken, out scannerLimitation, out var scannerIssue);
            if (scannerIssue is not null)
            {
                issues.Add(scannerIssue);
            }
        }

        return new PrinterSnapshot
        {
            MeasuredAt = measuredAt,
            Source = "windows-printing",
            SpoolerRunning = spoolerRunning,
            Printers = printers,
            Scanners = scanners,
            Issues = issues,
            LimitationCode = scannerLimitation,
        };
    }

    private static void ReadQueue(
        PrintQueue queue,
        string? defaultFullName,
        DateTimeOffset measuredAt,
        List<PrinterRecord> printers,
        List<DeviceIssue> issues,
        CancellationToken cancellationToken,
        bool includeControlJobs)
    {
        string? fullName = null;
        try
        {
            fullName = queue.FullName;
            var name = queue.Name;
            var connection = ClassifyConnection(fullName, name, null, null);
            var driver = default(string);
            var port = default(string);
            var jobCount = default(int?);
            var status = PrintQueueStatus.None;
            var statusReadOk = false;
            var isOffline = false;
            var isPaused = false;
            var isInError = false;
            var isNotAvailable = false;
            var hasToner = false;
            var isTonerLow = false;
            var isOutOfPaper = false;
            var hasPaperProblem = false;
            var isPaperJammed = false;
            var detailsPartial = false;
            try
            {
                driver = queue.QueueDriver?.Name;
                port = queue.QueuePort?.Name;
                connection = ClassifyConnection(fullName, name, driver, port);
                jobCount = queue.NumberOfJobs;
                status = queue.QueueStatus;
                isOffline = queue.IsOffline;
                isPaused = queue.IsPaused;
                isInError = queue.IsInError;
                isNotAvailable = queue.IsNotAvailable;
                hasToner = queue.HasToner;
                isTonerLow = queue.IsTonerLow;
                isOutOfPaper = queue.IsOutOfPaper;
                hasPaperProblem = queue.HasPaperProblem;
                isPaperJammed = queue.IsPaperJammed;
                statusReadOk = true;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                detailsPartial = true;
            }

            var availability = statusReadOk
                ? DetermineAvailability(status, connection, isOffline, isPaused, isInError, isNotAvailable)
                : PrinterAvailability.Unknown;
            var supplies = ReadSupplies(statusReadOk, status, hasToner, isTonerLow, isOutOfPaper, hasPaperProblem, isPaperJammed);
            var jobResult = ReadJobs(fullName, connection, queue, jobCount, cancellationToken);
            IReadOnlyList<PrintJobRecord>? nativeControlJobs = null;
            if (includeControlJobs && jobResult.Complete && jobCount == jobResult.Jobs.Count && jobCount > 0)
            {
                try
                {
                    nativeControlJobs = new WinspoolJobPermissionNative().ReadControlJobs(fullName,
                        $"{fullName}|{port}", jobResult.Jobs.Select(job => job.JobId).ToArray(), measuredAt, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // Read-only native evidence unavailable. Leave legacy/display untouched.
                }
            }
            var limitation = detailsPartial ? "queue_details_partial" : jobResult.Limitation;
            var isDefault = defaultFullName is not null &&
                (string.Equals(fullName, defaultFullName, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(name, defaultFullName, StringComparison.OrdinalIgnoreCase));
            printers.Add(new PrinterRecord
            {
                Identity = new DeviceIdentity("printer", fullName),
                IdentityFingerprint = $"{fullName}|{port}",
                DisplayName = string.IsNullOrWhiteSpace(name) ? fullName : name,
                IsDefault = isDefault,
                Availability = availability,
                ConnectionType = connection,
                JobCount = jobCount,
                DriverName = driver,
                PortName = port,
                Supplies = supplies,
                Jobs = jobResult.Jobs,
                JobsComplete = jobResult.Complete,
                NativeControlJobs = nativeControlJobs,
                Status = availability == PrinterAvailability.Available ? DeviceStatus.Available : DeviceStatus.Partial,
                MeasuredAt = measuredAt,
                Source = "windows-printing",
                LimitationCode = limitation,
            });
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (string.IsNullOrWhiteSpace(fullName))
            {
                issues.Add(new DeviceIssue(IsAccessDenied(exception) ? "IssueAccessDenied" : "IssueProviderFailed", IssueSeverity.Warning));
                return;
            }

            printers.Add(new PrinterRecord
            {
                Identity = new DeviceIdentity("printer", fullName),
                IdentityFingerprint = fullName,
                DisplayName = fullName,
                Availability = PrinterAvailability.Unknown,
                ConnectionType = PrinterConnectionType.Unknown,
                Status = DeviceStatus.Partial,
                MeasuredAt = measuredAt,
                Source = "windows-printing",
                JobsComplete = false,
                LimitationCode = "queue_read_partial",
            });
        }
    }

    private static PrinterAvailability DetermineAvailability(
        PrintQueueStatus status,
        PrinterConnectionType connection,
        bool isOffline,
        bool isPaused,
        bool isInError,
        bool isNotAvailable)
    {
        if (isOffline || status.HasFlag(PrintQueueStatus.Offline))
        {
            return PrinterAvailability.Offline;
        }

        var hardError = isInError ||
            status.HasFlag(PrintQueueStatus.Error) ||
            status.HasFlag(PrintQueueStatus.PaperJam) ||
            status.HasFlag(PrintQueueStatus.PaperOut) ||
            status.HasFlag(PrintQueueStatus.NoToner) ||
            status.HasFlag(PrintQueueStatus.DoorOpen) ||
            status.HasFlag(PrintQueueStatus.UserIntervention) ||
            status.HasFlag(PrintQueueStatus.OutOfMemory) ||
            status.HasFlag(PrintQueueStatus.OutputBinFull);
        if (hardError)
        {
            return PrinterAvailability.Error;
        }

        if (isPaused || isNotAvailable || status.HasFlag(PrintQueueStatus.Paused) || status.HasFlag(PrintQueueStatus.NotAvailable))
        {
            return PrinterAvailability.QueueOnly;
        }

        return connection == PrinterConnectionType.Network ? PrinterAvailability.QueueOnly : PrinterAvailability.Available;
    }

    private static IReadOnlyList<PrinterSupplyInfo> ReadSupplies(
        bool statusReadOk,
        PrintQueueStatus status,
        bool hasToner,
        bool isTonerLow,
        bool isOutOfPaper,
        bool hasPaperProblem,
        bool isPaperJammed)
    {
        if (!statusReadOk)
        {
            return [];
        }

        var supplies = new List<PrinterSupplyInfo>();
        if (status.HasFlag(PrintQueueStatus.NoToner))
        {
            supplies.Add(new PrinterSupplyInfo("toner", "empty", false, true));
        }
        else if (isTonerLow || status.HasFlag(PrintQueueStatus.TonerLow))
        {
            supplies.Add(new PrinterSupplyInfo("toner", "low", true, false));
        }
        else if (hasToner)
        {
            supplies.Add(new PrinterSupplyInfo("toner", "present", false, false));
        }

        if (isOutOfPaper || status.HasFlag(PrintQueueStatus.PaperOut))
        {
            supplies.Add(new PrinterSupplyInfo("paper", "empty", false, true));
        }
        else if (hasPaperProblem || isPaperJammed || status.HasFlag(PrintQueueStatus.PaperProblem) || status.HasFlag(PrintQueueStatus.PaperJam))
        {
            supplies.Add(new PrinterSupplyInfo("paper", "problem", true, false));
        }

        return supplies;
    }

    private static JobReadResult ReadJobs(
        string printerFullName,
        PrinterConnectionType connection,
        PrintQueue queue,
        int? expectedJobCount,
        CancellationToken cancellationToken)
    {
        var jobs = new List<PrintJobRecord>();
        var complete = true;
        string? limitation = null;
        try
        {
            var seen = 0;
            foreach (var job in queue.GetPrintJobInfoCollection())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (seen >= JobLimit)
                {
                    complete = false;
                    limitation ??= "job_list_truncated";
                    break;
                }

                seen++;
                try
                {
                    var jobId = job.JobIdentifier;
                    var pages = job.NumberOfPages;
                    int? pageCount = pages > 0 ? pages : null;
                    var submitted = job.TimeJobSubmitted;
                    DateTimeOffset? submittedAt = submitted > DateTime.MinValue ? new DateTimeOffset(submitted) : null;
                    var submitter = job.Submitter;
                    var fingerprint = PrintJobIdentity.ComputeFingerprint(printerFullName, jobId, submittedAt, submitter);
                    var state = DetermineJobState(job);
                    if (fingerprint is null)
                    {
                        complete = false;
                        limitation ??= "job_identity_incomplete";
                    }

                    jobs.Add(new PrintJobRecord
                    {
                        JobId = jobId,
                        IdentityFingerprint = fingerprint,
                        IsOwnedByCurrentUser = IsOwnedByCurrentUser(submitter, connection),
                        State = state,
                        PageCount = pageCount,
                        SubmittedAt = submittedAt,
                        LimitationCode = fingerprint is null
                            ? "job_identity_incomplete"
                            : pageCount is null
                                ? "page_count_unknown"
                                : null,
                    });
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    complete = false;
                    limitation ??= "job_list_partial";
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            complete = false;
            limitation ??= "job_list_unavailable";
        }

        if (expectedJobCount is null)
        {
            complete = false;
            limitation ??= "job_count_unavailable";
        }
        else if (expectedJobCount.Value != jobs.Count)
        {
            complete = false;
            limitation ??= "job_list_partial";
        }

        return new JobReadResult(jobs, complete, limitation);
    }

    private sealed record JobReadResult(IReadOnlyList<PrintJobRecord> Jobs, bool Complete, string? Limitation);

    private static PrintJobState DetermineJobState(PrintSystemJobInfo job)
    {
        if (job.IsDeleting || job.IsDeleted)
        {
            return PrintJobState.Deleting;
        }

        if (job.IsCompleted || job.IsPrinted)
        {
            return PrintJobState.Completed;
        }

        if (job.IsInError || job.IsOffline || job.IsPaperOut)
        {
            return PrintJobState.Error;
        }

        if (job.IsPaused)
        {
            return PrintJobState.Paused;
        }

        if (job.IsPrinting)
        {
            return PrintJobState.Printing;
        }

        if (job.IsSpooling)
        {
            return PrintJobState.Spooling;
        }

        return PrintJobState.Normal;
    }

    private static ScannerRecord[] ReadScanners(
        DateTimeOffset measuredAt,
        CancellationToken cancellationToken,
        out string? limitation,
        out DeviceIssue? issue)
    {
        limitation = null;
        issue = null;
        try
        {
            var type = Type.GetTypeFromProgID("WIA.DeviceManager");
            if (type is null)
            {
                limitation = "wia_unavailable";
                issue = new DeviceIssue("IssueNotSupported", IssueSeverity.Info);
                return [];
            }

            var manager = Activator.CreateInstance(type)
                ?? throw new InvalidOperationException("WIA device manager unavailable.");
            return ReadWiaScannersFromManager(manager, measuredAt, cancellationToken, out limitation, out issue);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (IsAccessDenied(exception))
        {
            limitation = "scanner_access_denied";
            issue = new DeviceIssue("IssueAccessDenied", IssueSeverity.Warning);
            return [];
        }
        catch (Exception)
        {
            limitation = "scanner_enumeration_unavailable";
            return [];
        }
    }

    internal static ScannerRecord[] ReadWiaScannersFromManager(
        object manager,
        DateTimeOffset measuredAt,
        CancellationToken cancellationToken,
        out string? limitation,
        out DeviceIssue? issue)
    {
        limitation = null;
        issue = null;
        object? deviceInfos = null;
        IEnumerator? enumerator = null;
        try
        {
            var scanners = new List<ScannerRecord>();
            var processed = 0;
            dynamic managerDynamic = manager;
            deviceInfos = managerDynamic.DeviceInfos;
            if (deviceInfos is null)
            {
                limitation = "scanner_enumeration_unavailable";
                return [];
            }

            enumerator = ((IEnumerable)deviceInfos).GetEnumerator();
            while (enumerator.MoveNext())
            {
                cancellationToken.ThrowIfCancellationRequested();
                processed++;
                if (processed > ScannerLimit)
                {
                    limitation = "scanner_limit";
                    break;
                }

                var infoObject = enumerator.Current;
                if (infoObject is null)
                {
                    limitation = "scanner_partial";
                    continue;
                }

                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    dynamic info = infoObject;
                    var deviceType = Convert.ToInt32(info.Type, CultureInfo.InvariantCulture);
                    if (deviceType != 1)
                    {
                        continue;
                    }

                    var stableId = TryReadWiaDeviceId(info);
                    if (string.IsNullOrWhiteSpace(stableId))
                    {
                        limitation = "scanner_identity_unavailable";
                        continue;
                    }

                    object? properties = null;
                    try
                    {
                        properties = TryReadWiaProperties(info);
                        var name = ReadWiaName(properties);
                        var scanner = CreateScannerRecord(stableId, name, measuredAt);
                        if (scanner is not null)
                        {
                            scanners.Add(scanner);
                        }
                    }
                    finally
                    {
                        ReleaseWiaComObject(properties);
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    limitation = "scanner_partial";
                }
                finally
                {
                    ReleaseWiaComObject(infoObject);
                }
            }

            return scanners.ToArray();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (IsAccessDenied(exception))
        {
            limitation = "scanner_access_denied";
            issue = new DeviceIssue("IssueAccessDenied", IssueSeverity.Warning);
            return [];
        }
        catch (Exception)
        {
            limitation = "scanner_enumeration_unavailable";
            return [];
        }
        finally
        {
            if (enumerator is not null)
            {
                try
                {
                    (enumerator as IDisposable)?.Dispose();
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                }

                ReleaseWiaComObject(enumerator);
            }

            ReleaseWiaComObject(deviceInfos);
            ReleaseWiaComObject(manager);
        }
    }

    private static string? TryReadWiaDeviceId(dynamic info)
    {
        try
        {
            var deviceId = Convert.ToString(info.DeviceID, CultureInfo.InvariantCulture);
            return string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    internal static ScannerRecord? CreateScannerRecord(string? deviceId, string? name, DateTimeOffset measuredAt)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return null;
        }

        var stableId = deviceId.Trim();
        var displayName = string.IsNullOrWhiteSpace(name) ? "Scanner" : name.Trim();
        return new ScannerRecord
        {
            Identity = new DeviceIdentity("scanner", stableId),
            IdentityFingerprint = $"{stableId}|{displayName}",
            DisplayName = displayName,
            IsPresent = true,
            Status = DeviceStatus.Available,
            MeasuredAt = measuredAt,
            Source = "windows-wia",
        };
    }

    private static object? TryReadWiaProperties(dynamic info)
    {
        try
        {
            return info.Properties;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    private static string? ReadWiaName(object? properties)
    {
        if (properties is null)
        {
            return null;
        }

        return TryReadWiaProperty(properties, "Name", WiaDipDevName) ??
            TryReadWiaProperty(properties, "Description", WiaDipDevDesc);
    }

    private static string? TryReadWiaProperty(object properties, string propertyName, int propertyId)
    {
        var direct = TryReadWiaPropertyValue(properties, propertyName) ??
            TryReadWiaPropertyValue(properties, propertyId);
        if (direct is not null)
        {
            return direct;
        }

        try
        {
            dynamic collection = properties;
            var count = Convert.ToInt32(collection.Count, CultureInfo.InvariantCulture);
            for (var index = 1; index <= count; index++)
            {
                object? propertyObject = null;
                object? rawValue = null;
                try
                {
                    propertyObject = collection[index];
                    if (propertyObject is null)
                    {
                        continue;
                    }

                    dynamic property = propertyObject;
                    var currentName = Convert.ToString(property.Name, CultureInfo.InvariantCulture);
                    var currentId = TryConvertInt(property.PropertyID);
                    if (!string.Equals(currentName, propertyName, StringComparison.OrdinalIgnoreCase) &&
                        currentId != propertyId)
                    {
                        continue;
                    }

                    rawValue = property.Value;
                    var value = Convert.ToString(rawValue, CultureInfo.InvariantCulture);
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        return value.Trim();
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                }
                finally
                {
                    ReleaseWiaComObject(rawValue);
                    ReleaseWiaComObject(propertyObject);
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
        }

        return null;
    }

    private static string? TryReadWiaPropertyValue(object collection, object key)
    {
        object? propertyObject = null;
        object? rawValue = null;
        try
        {
            dynamic dynamicCollection = collection;
            propertyObject = dynamicCollection[key];
            if (propertyObject is null)
            {
                return null;
            }

            dynamic property = propertyObject;
            rawValue = property.Value;
            var value = Convert.ToString(rawValue, CultureInfo.InvariantCulture);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
        finally
        {
            ReleaseWiaComObject(rawValue);
            ReleaseWiaComObject(propertyObject);
        }
    }

    internal static void ReleaseWiaComObject(object? comObject)
    {
        if (comObject is null || !Marshal.IsComObject(comObject))
        {
            return;
        }

        try
        {
            Marshal.FinalReleaseComObject(comObject);
        }
        catch (ArgumentException)
        {
        }
        catch (InvalidComObjectException)
        {
        }
        catch (COMException)
        {
        }
    }

    private static int? TryConvertInt(object? value)
    {
        try
        {
            return value is null ? null : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    private static string? TryReadDefaultFullName(LocalPrintServer server)
    {
        try
        {
            return server.DefaultPrintQueue?.FullName;
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static PrinterConnectionType ClassifyConnection(string fullName, string? name, string? driver, string? port)
    {
        var text = $"{name} {driver} {port}".ToLowerInvariant();
        var virtualQueue = text.Contains("onenote", StringComparison.Ordinal) ||
            text.Contains("print to pdf", StringComparison.Ordinal) ||
            text.Contains("microsoft print to pdf", StringComparison.Ordinal) ||
            text.Contains("xps", StringComparison.Ordinal) ||
            text.Contains("fax", StringComparison.Ordinal) ||
            (port is not null && (port.Equals("nul:", StringComparison.OrdinalIgnoreCase) ||
                port.Equals("PORTPROMPT:", StringComparison.OrdinalIgnoreCase) ||
                port.StartsWith("FILE:", StringComparison.OrdinalIgnoreCase) ||
                port.StartsWith("XPSPort", StringComparison.OrdinalIgnoreCase)));
        if (virtualQueue)
        {
            return PrinterConnectionType.Virtual;
        }

        var normalizedPort = port ?? string.Empty;
        var network = fullName.StartsWith(@"\\", StringComparison.Ordinal) ||
            normalizedPort.StartsWith(@"\\", StringComparison.Ordinal) ||
            normalizedPort.StartsWith("WSD-", StringComparison.OrdinalIgnoreCase) ||
            normalizedPort.StartsWith("IP_", StringComparison.OrdinalIgnoreCase) ||
            (normalizedPort.Contains(':', StringComparison.Ordinal) &&
                !normalizedPort.StartsWith("COM", StringComparison.OrdinalIgnoreCase) &&
                !normalizedPort.StartsWith("LPT", StringComparison.OrdinalIgnoreCase));
        if (network)
        {
            return PrinterConnectionType.Network;
        }

        // Port names are used only to describe likely queue scope for display.
        // They do not prove queue origin or job ownership; unfamiliar monitors
        // remain Unknown, and no scope grants job-mutation authority.
        if (IsNumberedLocalPort(normalizedPort, "USB") ||
            IsNumberedLocalPort(normalizedPort, "COM") ||
            IsNumberedLocalPort(normalizedPort, "LPT"))
        {
            return PrinterConnectionType.Local;
        }

        return PrinterConnectionType.Unknown;
    }

    private static bool IsNumberedLocalPort(string port, string prefix)
    {
        if (!port.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var suffix = port.AsSpan(prefix.Length);
        if (suffix.IsEmpty)
        {
            return false;
        }

        foreach (var character in suffix)
        {
            if (character is < '0' or > '9')
            {
                return false;
            }
        }

        return int.TryParse(
            suffix,
            System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,
            out var number) && number > 0;
    }

    private static bool IsOwnedByCurrentUser(string? submitter, PrinterConnectionType queueScope) =>
        IsOwnedByCurrentUser(submitter, currentQualifiedName: null, queueScope);

    internal static bool IsOwnedByCurrentUser(string? submitter, string? currentQualifiedName, PrinterConnectionType queueScope)
    {
        // The spooler exposes Submitter as a display string, not an authenticated
        // owner identity. Neither a matching name nor a locally classified port
        // proves job ownership, so live queue-job mutations stay fail-closed.
        return false;
    }

    private static bool IsAccessDenied(Exception exception) =>
        exception is UnauthorizedAccessException ||
        exception.HResult == unchecked((int)0x80070005) ||
        WindowsNativeHelpers.IsAccessDenied(exception);
}
