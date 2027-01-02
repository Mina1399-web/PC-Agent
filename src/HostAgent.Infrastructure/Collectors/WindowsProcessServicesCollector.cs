using System.ComponentModel;
using System.Diagnostics;
using HostAgent.Core.Contracts;
using HostAgent.Core.Models.Telemetry;
using System.ServiceProcess;

namespace HostAgent.Infrastructure.Collectors;

public sealed class WindowsProcessServicesCollector : ITelemetryCollector<ProcessServiceTelemetry>
{
    public const int MaximumProcesses = 4096;
    public const int MaximumServices = 2048;
    private readonly object _sync = new();
    private readonly ProcessCpuTracker _processCpu = new();
    private readonly Dictionary<string, HostServiceStatus> _previousServices = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset? _previousServiceSampleAtUtc;

    public string CollectorId => "process-services";

    public ValueTask<CollectorResult<ProcessServiceTelemetry>> CollectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;
        var warnings = new List<string>();
        var processStartedAt = DateTimeOffset.UtcNow;
        var processWarnings = new List<string>();
        var processes = ReadProcesses(processWarnings, cancellationToken, out var processesEnumerated,
            out var cpuIntervalsMeasured);
        var processCompletedAt = DateTimeOffset.UtcNow;
        warnings.AddRange(processWarnings);
        var serviceWarnings = new List<string>();
        var services = ReadServices(now, serviceWarnings, cancellationToken, out var changes, out var serviceCoverage);
        warnings.AddRange(serviceWarnings);
        var telemetry = new ProcessServiceTelemetry(processes, services, changes)
        {
            ServiceCoverage = serviceCoverage,
            ProcessCpuCoverage = new(
                ProcessCpuCoverage.WindowsProcessCpuSource,
                processStartedAt,
                processCompletedAt,
                processWarnings.Count == 0 ? "available" : "partial",
                processWarnings.FirstOrDefault(),
                processesEnumerated,
                cpuIntervalsMeasured)
        };

        return ValueTask.FromResult(warnings.Count == 0
            ? CollectorResult<ProcessServiceTelemetry>.Success(CollectorId, now, telemetry)
            : CollectorResult<ProcessServiceTelemetry>.Partial(CollectorId, now, telemetry, warnings));
    }

    private IReadOnlyList<ProcessTelemetry> ReadProcesses(
        ICollection<string> warnings,
        CancellationToken cancellationToken,
        out int processesEnumerated,
        out int cpuIntervalsMeasured)
    {
        processesEnumerated = 0;
        cpuIntervalsMeasured = 0;
        Process[] runningProcesses;
        try
        {
            runningProcesses = Process.GetProcesses();
        }
        catch (Win32Exception error)
        {
            _processCpu.Retain([]);
            warnings.Add(error.NativeErrorCode == 5 ? "process_list_access_denied" : "process_list_unavailable");
            return Array.Empty<ProcessTelemetry>();
        }

        processesEnumerated = runningProcesses.Length;
        var result = new List<ProcessTelemetry>(Math.Min(runningProcesses.Length, MaximumProcesses));
        var seen = new HashSet<int>();
        for (var index = 0; index < runningProcesses.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var process = runningProcesses[index];
            using (process)
            {
                if (index >= MaximumProcesses)
                {
                    continue;
                }

                int? knownProcessId = null;
                try
                {
                    var id = process.Id;
                    knownProcessId = id;
                    if (id <= 0) continue;
                    var observation = ReadProcessObservation(id,
                        () => new DateTimeOffset(process.StartTime.ToUniversalTime()),
                        () => process.ProcessName,
                        () => ProcessMetricFailure.WorkingSet(process, id, warnings),
                        () => WindowsProcessCpuSample.Read(id, warnings),
                        () => TryGetExecutablePath(process, warnings),
                        _processCpu, () => DateTimeOffset.UtcNow, Environment.ProcessorCount, warnings);
                    if (observation is null) continue;
                    seen.Add(id);
                    if (observation.CpuUsagePercent is not null) cpuIntervalsMeasured++;
                    result.Add(observation);
                }
                catch (Exception exception) when (
                    exception is Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    AddMetricWarning(exception, knownProcessId, ProcessMetricReadStage.Identity, warnings);
                }
            }
        }

        if (runningProcesses.Length > MaximumProcesses)
        {
            warnings.Add("process_list_truncated");
        }

        _processCpu.Retain(seen);

        return result.AsReadOnly();
    }

    // GetProcesses creates an enumeration snapshot. Its name and working set
    // are read together from the same Process instance (never a fresh PID lookup).
    // These are display observations only if cross-read creation time cannot be
    // proven; never attach CPU intervals, executable paths, or action identity.
    internal static ProcessTelemetry? ReadProcessObservation(
        int id, Func<DateTimeOffset> readStart, Func<string> readName,
        Func<long?> readEnumerationWorkingSet, Func<ProcessTimeSample> readSample,
        Func<string?> readPath, ProcessCpuTracker tracker, Func<DateTimeOffset> clock,
        int processorCount, ICollection<string> warnings)
    {
        var before = TryReadStart();
        string name;
        try { name = readName(); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            AddMetricWarning(error, id, ProcessMetricReadStage.Name, warnings);
            tracker.Record(id, default, clock(), processorCount);
            return null;
        }

        if (before is null) return ReadUnverified();
        ProcessTimeSample sample;
        try { sample = readSample(); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            AddMetricWarning(error, id, ProcessMetricReadStage.CpuTime, warnings);
            warnings.Add("some_process_start_times_unavailable");
            return ReadUnverified();
        }
        if (sample.Exited)
        {
            tracker.Record(id, default, clock(), processorCount);
            return null;
        }
        var after = TryReadStart();
        // A known changed PID identity invalidates the entire row rather than
        // blending a replacement process with enumeration-snapshot fields.
        if ((after is { } end && end != before) ||
            (sample.StartedAt is { } nativeStart && nativeStart != before))
        {
            warnings.Add("some_process_start_times_unavailable");
            tracker.Record(id, default, clock(), processorCount);
            return null;
        }
        if (WindowsProcessCpuSample.VerifyEnumeratedIdentity(sample, before, after, warnings) is not { } identified)
            return ReadUnverified();

        var now = clock();
        if (identified.StartedAt is not { } start || start > now)
        {
            warnings.Add("some_process_start_times_unavailable");
            return ReadUnverified();
        }
        var measurement = tracker.Record(id, identified, now, processorCount);
        return new ProcessTelemetry(id, name, readPath(), measurement.CpuUsagePercent, identified.WorkingSetBytes, start)
        {
            CpuIdentityVerified = true,
            CpuIntervalFromUtc = measurement.IntervalFromUtc,
            CpuIntervalThroughUtc = measurement.IntervalThroughUtc
        };

        DateTimeOffset? TryReadStart()
        {
            try { return readStart(); }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException or NotSupportedException)
            {
                AddMetricWarning(error, id, ProcessMetricReadStage.StartTime, warnings);
                warnings.Add("some_process_start_times_unavailable");
                return null;
            }
        }
        ProcessTelemetry ReadUnverified()
        {
            tracker.Record(id, default, clock(), processorCount);
            var memory = readEnumerationWorkingSet();
            // No creation time means no action target, irrespective of display data.
            return new(id, name, null, null, memory is >= 0 ? memory : null, null);
        }
    }

    private static void AddMetricWarning(Exception error, int? id, ProcessMetricReadStage stage, ICollection<string> warnings)
    {
        if (ProcessMetricFailure.Classify(error, id) is { } warning) warnings.Add(warning);
        if (ProcessMetricFailure.ClassifyStage(error, id, stage) is { } detail) warnings.Add(detail);
    }

    private IReadOnlyList<ServiceTelemetry> ReadServices(
        DateTimeOffset now,
        ICollection<string> warnings,
        CancellationToken cancellationToken,
        out IReadOnlyList<ServiceStateChange> changes,
        out ServiceStateCoverage coverage)
    {
        ServiceController[] controllers;
        try
        {
            controllers = ServiceController.GetServices();
        }
        catch (Exception exception) when (
            exception is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            warnings.Add(exception is UnauthorizedAccessException or Win32Exception { NativeErrorCode: 5 }
                ? "service_catalog_access_denied" : "service_catalog_unavailable");
            changes = Array.Empty<ServiceStateChange>();
            ResetServiceBaseline();
            coverage = new(ServiceStateCoverage.ServiceControllerSource, now, false, false, null, null, 0,
                warnings.LastOrDefault());
            return Array.Empty<ServiceTelemetry>();
        }

        var services = new List<ServiceTelemetry>(Math.Min(controllers.Length, MaximumServices));
        var stateChanges = new List<ServiceStateChange>();
        var currentStates = new Dictionary<string, HostServiceStatus>(StringComparer.OrdinalIgnoreCase);
        if (IsServiceCatalogTruncated(controllers.Length))
            warnings.Add("service_list_truncated");

        for (var index = 0; index < controllers.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var controller = controllers[index];
            using (controller)
            {
                if (index >= MaximumServices)
                    continue;

                try
                {
                    var status = MapStatus(controller.Status);
                    if (status == HostServiceStatus.Unknown)
                        warnings.Add("some_service_states_unavailable");
                    var startMode = HostServiceStartMode.Unknown;
                    try
                    {
                        startMode = MapStartMode(controller.StartType);
                    }
                    catch (Exception exception) when (
                        exception is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
                    {
                        warnings.Add("some_service_start_modes_unavailable");
                    }

                    var service = new ServiceTelemetry(
                        controller.ServiceName,
                        controller.DisplayName,
                        status,
                        startMode,
                        ReadTriggers(controller.ServiceName, warnings));
                    services.Add(service);
                    currentStates[service.ServiceName] = status;
                }
                catch (Exception exception) when (
                    exception is Win32Exception or InvalidOperationException)
                {
                    warnings.Add("some_service_states_unavailable");
                }
            }
        }

        var catalogComplete = controllers.Length <= MaximumServices
            && !warnings.Any(code => code is "service_catalog_access_denied" or "service_catalog_unavailable"
                or "service_list_truncated" or "some_service_states_unavailable")
            && services.Count == controllers.Length;
        var continuous = false;
        DateTimeOffset? windowFrom = null;
        lock (_sync)
        {
            if (catalogComplete && _previousServiceSampleAtUtc is { } previousAt
                && now > previousAt && now - previousAt <= ServiceStateCoverage.MaximumSampleGap)
            {
                continuous = true;
                windowFrom = previousAt;
                foreach (var (serviceName, currentStatus) in currentStates)
                {
                    if (_previousServices.TryGetValue(serviceName, out var previousStatus)
                        && previousStatus != currentStatus)
                    {
                        stateChanges.Add(new ServiceStateChange(
                            serviceName,
                            previousStatus,
                            currentStatus,
                            now));
                    }
                }
            }

            _previousServices.Clear();
            if (catalogComplete)
            {
                foreach (var (serviceName, status) in currentStates)
                    _previousServices.Add(serviceName, status);
                _previousServiceSampleAtUtc = now;
            }
            else
            {
                _previousServiceSampleAtUtc = null;
            }
        }

        changes = stateChanges.AsReadOnly();
        var reason = catalogComplete ? null : warnings.FirstOrDefault(code => code is "service_list_truncated"
            or "some_service_states_unavailable" or "service_catalog_access_denied" or "service_catalog_unavailable")
            ?? "service_catalog_incomplete";
        coverage = new(ServiceStateCoverage.ServiceControllerSource, now, catalogComplete, continuous,
            windowFrom, continuous ? now : null, services.Count, reason);
        return services.AsReadOnly();
    }

    private void ResetServiceBaseline()
    {
        lock (_sync)
        {
            _previousServices.Clear();
            _previousServiceSampleAtUtc = null;
        }
    }

    internal static bool IsServiceCatalogTruncated(int serviceCount) => serviceCount > MaximumServices;

    private static string? TryGetExecutablePath(Process process, ICollection<string> warnings)
    {
        try
        {
            return process.MainModule?.FileName;
        }
        catch (Exception exception) when (
            exception is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            warnings.Add("some_executable_paths_unavailable");
            return null;
        }
    }

    private static HostServiceStatus MapStatus(ServiceControllerStatus status) => status switch
    {
        ServiceControllerStatus.Stopped => HostServiceStatus.Stopped,
        ServiceControllerStatus.StartPending => HostServiceStatus.StartPending,
        ServiceControllerStatus.StopPending => HostServiceStatus.StopPending,
        ServiceControllerStatus.Running => HostServiceStatus.Running,
        ServiceControllerStatus.ContinuePending => HostServiceStatus.ContinuePending,
        ServiceControllerStatus.PausePending => HostServiceStatus.PausePending,
        ServiceControllerStatus.Paused => HostServiceStatus.Paused,
        _ => HostServiceStatus.Unknown
    };

    private static HostServiceStartMode MapStartMode(ServiceStartMode startMode) => startMode switch
    {
        ServiceStartMode.Automatic => HostServiceStartMode.Automatic,
        ServiceStartMode.Manual => HostServiceStartMode.Manual,
        ServiceStartMode.Disabled => HostServiceStartMode.Disabled,
        ServiceStartMode.Boot => HostServiceStartMode.Boot,
        ServiceStartMode.System => HostServiceStartMode.System,
        _ => HostServiceStartMode.Unknown
    };

    private static bool? ReadTriggers(string serviceName, ICollection<string> warnings)
    {
        var value = ServiceTriggerQuery.HasTriggers(serviceName);
        if (value is null) warnings.Add("some_service_triggers_unavailable");
        return value;
    }

}
