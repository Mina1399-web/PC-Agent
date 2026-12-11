using System.Management;
using System.Runtime.InteropServices;
using HostAgent.Core.Models.Security;

namespace HostAgent.Infrastructure.Collectors;

public sealed record DefenderStatus(
    string Source, DateTimeOffset ObservedAtUtc, string State, string? Reason,
    bool? AntimalwareServiceEnabled, string? RunningMode, bool? RealTimeProtectionEnabled,
    bool? OnAccessProtectionEnabled);

internal sealed record DefenderStatusProperties(
    object? AntimalwareServiceEnabled, object? RunningMode, object? RealTimeProtectionEnabled,
    object? OnAccessProtectionEnabled);

public sealed class WindowsDefenderStatusReader
{
    public const string Source = DefenderStatusEvidence.WindowsWmiSource;
    private const string Namespace = @"\\.\root\Microsoft\Windows\Defender";
    private const string StatusFields = "AMServiceEnabled, RealTimeProtectionEnabled, OnAccessProtectionEnabled";
    private static readonly TimeSpan MaximumWait = TimeSpan.FromSeconds(3);

    private readonly object _gate = new();
    private readonly Func<DefenderStatusProperties?> _readProperties;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _maximumWait;
    private Task<DefenderStatus>? _pending;

    public WindowsDefenderStatusReader() : this(ReadProperties, TimeProvider.System, MaximumWait) { }

    internal WindowsDefenderStatusReader(
        Func<DefenderStatusProperties?> readProperties, TimeProvider clock, TimeSpan maximumWait)
    {
        _readProperties = readProperties;
        _clock = clock;
        _maximumWait = maximumWait;
    }

    public async ValueTask<DefenderStatus> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var observedAt = _clock.GetUtcNow();
        Task<DefenderStatus> pending;
        lock (_gate)
        {
            // A timed-out caller does not release a worker that is still inside WMI.
            if (_pending is { IsCompleted: false })
                return Unavailable(observedAt, "busy");
            pending = _pending = Task.Run(() => ReadCore(observedAt));
        }

        try
        {
            return await pending.WaitAsync(_maximumWait, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return Unavailable(observedAt, "timeout");
        }
    }

    private DefenderStatus ReadCore(DateTimeOffset observedAt)
    {
        try
        {
            var properties = _readProperties();
            if (properties is null) return Unavailable(observedAt, "status_instance_missing");

            var service = properties.AntimalwareServiceEnabled as bool?;
            var realtime = properties.RealTimeProtectionEnabled as bool?;
            var onAccess = properties.OnAccessProtectionEnabled as bool?;
            var mode = properties.RunningMode switch
            {
                "Normal" => "active",
                "Passive Mode" => "passive",
                "SxS Passive Mode" => "side_by_side_passive",
                "EDR Block Mode" => "edr_block",
                _ => null
            };
            var complete = service is true && mode is not null && realtime is not null && onAccess is not null;
            var passive = mode is "passive" or "side_by_side_passive";
            var state = service is false
                ? "disabled"
                : complete && (passive || realtime is true && onAccess is true)
                    ? "available"
                    : service is not null || realtime is not null || onAccess is not null || mode is not null
                        ? "partial" : "unknown";
            return new(Source, observedAt, state,
                state is "available" or "disabled"
                    ? null
                    : realtime is false || onAccess is false
                        ? "protection_not_enabled"
                        : "status_fields_missing_or_invalid",
                service, mode, realtime, onAccess);
        }
        catch (Exception error) when (error is ManagementException or COMException or UnauthorizedAccessException
            or InvalidDataException)
        {
            var reason = error switch
            {
                UnauthorizedAccessException or ManagementException { ErrorCode: ManagementStatus.AccessDenied }
                    or COMException { HResult: unchecked((int)0x80070005) or unchecked((int)0x80041003) } => "access_denied",
                ManagementException { ErrorCode: ManagementStatus.InvalidNamespace or ManagementStatus.InvalidClass }
                    or COMException { HResult: unchecked((int)0x8004100E) or unchecked((int)0x80041010) } => "status_source_missing",
                COMException { HResult: unchecked((int)0x80070422) or unchecked((int)0x80070424)
                    or unchecked((int)0x80070426) or unchecked((int)0x800706BA) } => "service_unavailable",
                InvalidDataException => "ambiguous_status_instances",
                _ => "status_query_failed"
            };
            return Unavailable(observedAt, reason);
        }
    }

    private static DefenderStatus Unavailable(DateTimeOffset observedAt, string reason) =>
        new(Source, observedAt, "unavailable", reason, null, null, null, null);

    private static DefenderStatusProperties? ReadProperties()
    {
        try { return Query(includeMode: true); }
        catch (ManagementException error) when (error.ErrorCode == ManagementStatus.InvalidQuery)
        {
            // Older Defender schemas may lack AMRunningMode.
            return Query(includeMode: false);
        }
    }

    private static DefenderStatusProperties? Query(bool includeMode)
    {
        var fields = includeMode ? StatusFields + ", AMRunningMode" : StatusFields;
        using var search = new ManagementObjectSearcher(Namespace,
            "SELECT " + fields + " FROM MSFT_MpComputerStatus",
            new System.Management.EnumerationOptions { Timeout = MaximumWait, ReturnImmediately = true, Rewindable = false });
        using var results = search.Get();
        using var rows = results.GetEnumerator();
        if (!rows.MoveNext()) return null;
        using var row = rows.Current;
        var status = new DefenderStatusProperties(row["AMServiceEnabled"],
            includeMode ? row["AMRunningMode"] : null,
            row["RealTimeProtectionEnabled"], row["OnAccessProtectionEnabled"]);
        if (!rows.MoveNext()) return status;
        using var unexpectedRow = rows.Current;
        throw new InvalidDataException();
    }
}
