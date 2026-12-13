using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using HostAgent.Core.Models.Incidents;
using HostAgent.Core.Models.Remediation;

namespace HostAgent.Infrastructure.Collectors;

public enum ProcessIdentityReadStatus
{
    Unknown = 0,
    Running = 1,
    Exited = 2,
    NotFound = 3,
    AccessDenied = 4
}

public sealed record ProcessIdentityReadObservation(ProcessIdentityReadStatus Status, long? StartTimeUtcTicks = null);

public interface IProcessIdentityReadbackSource
{
    ProcessIdentityReadObservation Read(int processId);
}

public interface IProcessIdentityReadbackReader
{
    ProcessIdentityReadback Observe(Guid requestId, HelperOperation operation, string incidentId, int processId,
        long startTimeUtcTicks, DateTimeOffset actionCompletedAtUtc);
}

/// <summary>Reads one exact process identity using a query-only process handle.</summary>
public sealed class WindowsProcessIdentityReadbackReader : IProcessIdentityReadbackReader
{
    private readonly TimeProvider _clock;
    private readonly IProcessIdentityReadbackSource _source;

    public WindowsProcessIdentityReadbackReader(TimeProvider? clock = null, IProcessIdentityReadbackSource? source = null)
    {
        _clock = clock ?? TimeProvider.System;
        _source = source ?? new WindowsProcessIdentityReadbackSource();
    }

    public ProcessIdentityReadback Observe(Guid requestId, HelperOperation operation, string incidentId, int processId,
        long startTimeUtcTicks, DateTimeOffset actionCompletedAtUtc)
    {
        var beforeReadUtc = _clock.GetUtcNow();
        if (requestId == Guid.Empty || operation != HelperOperation.TerminateProcess)
            return Unknown(requestId, operation, incidentId, processId, startTimeUtcTicks, actionCompletedAtUtc, beforeReadUtc, "invalid_operation_correlation");
        if (!Guid.TryParseExact(incidentId, "N", out var parsedIncident) || parsedIncident == Guid.Empty)
            return Unknown(requestId, operation, incidentId, processId, startTimeUtcTicks, actionCompletedAtUtc, beforeReadUtc, "invalid_incident");
        if (processId <= 4 || startTimeUtcTicks <= 0 || startTimeUtcTicks > DateTimeOffset.MaxValue.UtcTicks)
            return Unknown(requestId, operation, incidentId, processId, startTimeUtcTicks, actionCompletedAtUtc, beforeReadUtc, "invalid_target");
        if (actionCompletedAtUtc > beforeReadUtc)
            return Unknown(requestId, operation, incidentId, processId, startTimeUtcTicks, actionCompletedAtUtc, beforeReadUtc, "sample_not_after_action");

        ProcessIdentityReadObservation observation;
        try
        {
            observation = _source.Read(processId);
        }
        catch
        {
            observation = new(ProcessIdentityReadStatus.Unknown);
        }

        var sampledAtUtc = _clock.GetUtcNow();
        var state = ProcessIdentityReadbackState.Unknown;
        var reason = "readback_unavailable";

        if (actionCompletedAtUtc > sampledAtUtc || sampledAtUtc <= actionCompletedAtUtc)
            reason = "sample_not_after_action";
        else if (!Enum.IsDefined(observation.Status))
            reason = "readback_unavailable";
        else
        {
            switch (observation.Status)
            {
                case ProcessIdentityReadStatus.NotFound:
                    state = ProcessIdentityReadbackState.OriginalIdentityNotObserved;
                    reason = "process_not_found";
                    break;
                case ProcessIdentityReadStatus.AccessDenied:
                    reason = "access_denied";
                    break;
                case ProcessIdentityReadStatus.Running:
                case ProcessIdentityReadStatus.Exited:
                    if (observation.StartTimeUtcTicks is not { } observedTicks || observedTicks <= 0
                        || observedTicks > DateTimeOffset.MaxValue.UtcTicks)
                    {
                        reason = "identity_unavailable";
                    }
                    else if (observedTicks != startTimeUtcTicks)
                    {
                        state = ProcessIdentityReadbackState.OriginalIdentityNotObserved;
                        reason = "process_id_reused";
                    }
                    else if (observation.Status == ProcessIdentityReadStatus.Running)
                    {
                        state = ProcessIdentityReadbackState.Present;
                        reason = "same_identity_running";
                    }
                    else
                    {
                        state = ProcessIdentityReadbackState.OriginalIdentityNotObserved;
                        reason = "same_identity_exited";
                    }
                    break;
            }
        }

        return new(requestId, operation, incidentId, processId, startTimeUtcTicks, actionCompletedAtUtc, sampledAtUtc,
            state, reason, ProcessIdentityReadback.WindowsProcessHandleSource);
    }

    private static ProcessIdentityReadback Unknown(Guid requestId, HelperOperation operation, string incidentId,
        int processId, long startTimeUtcTicks, DateTimeOffset actionCompletedAtUtc, DateTimeOffset sampledAtUtc, string reason)
        => new(requestId, operation, incidentId, processId, startTimeUtcTicks, actionCompletedAtUtc, sampledAtUtc,
            ProcessIdentityReadbackState.Unknown, reason, ProcessIdentityReadback.WindowsProcessHandleSource);
}

internal sealed class WindowsProcessIdentityReadbackSource : IProcessIdentityReadbackSource
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidParameter = 87;

    public ProcessIdentityReadObservation Read(int processId)
    {
        using var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            return error switch
            {
                ErrorInvalidParameter => new(ProcessIdentityReadStatus.NotFound),
                ErrorAccessDenied => new(ProcessIdentityReadStatus.AccessDenied),
                _ => new(ProcessIdentityReadStatus.Unknown)
            };
        }

        if (!GetProcessTimes(handle, out var creationTime, out var exitTime, out _, out _))
        {
            var error = Marshal.GetLastWin32Error();
            return error == ErrorAccessDenied
                ? new(ProcessIdentityReadStatus.AccessDenied)
                : new(ProcessIdentityReadStatus.Unknown);
        }

        try
        {
            var startTicks = DateTime.FromFileTimeUtc(creationTime).Ticks;
            if (startTicks <= 0) return new(ProcessIdentityReadStatus.Unknown);
            return new(exitTime == 0 ? ProcessIdentityReadStatus.Running : ProcessIdentityReadStatus.Exited, startTicks);
        }
        catch (ArgumentOutOfRangeException)
        {
            return new(ProcessIdentityReadStatus.Unknown);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
}
