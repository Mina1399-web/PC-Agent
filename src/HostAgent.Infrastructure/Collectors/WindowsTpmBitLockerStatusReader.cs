using System.Management;
using System.Runtime.InteropServices;
using HostAgent.Core.Models.Security;

namespace HostAgent.Infrastructure.Collectors;

internal sealed record TpmStatusProperties(object? Enabled, object? Activated, object? Owned, object? SpecVersion);
internal sealed record BitLockerVolumeProperties(string? DriveLetter, uint? ProtectionReturn, uint? ProtectionStatus,
    uint? ConversionReturn, uint? ConversionStatus, uint? EncryptionPercentage, string? ErrorReason = null);

public sealed class WindowsTpmBitLockerStatusReader
{
    private const int MaximumVolumes = 64;
    private static readonly TimeSpan DefaultReadWait = TimeSpan.FromSeconds(8);
    private readonly object _gate = new();
    private readonly IWindowsTpmBitLockerProvider _provider;
    private readonly Func<uint?> _readTbsVersion;
    private readonly TimeSpan _readWait;
    private Task<TpmStatusEvidence>? _pendingTpm;
    private Task<BitLockerStatusEvidence>? _pendingBitLocker;
    private Task<TpmStatusEvidence?>? _pendingTbs;

    public WindowsTpmBitLockerStatusReader() : this(new WindowsTpmBitLockerProvider(),
        WindowsTbsDeviceInfoReader.ReadVersion) { }

    internal WindowsTpmBitLockerStatusReader(IWindowsTpmBitLockerProvider provider,
        Func<uint?>? readTbsVersion = null, TimeSpan? readWait = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _readTbsVersion = readTbsVersion ?? (() => null);
        _readWait = readWait ?? DefaultReadWait;
    }

    public async ValueTask<(TpmStatusEvidence Tpm, BitLockerStatusEvidence BitLocker)> ReadAsync(
        DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<TpmStatusEvidence>? tpm;
        Task<BitLockerStatusEvidence>? bitLocker;
        Task<TpmStatusEvidence?>? tbs;
        lock (_gate)
        {
            // Independent, single-flight bounded sources: a stalled WMI provider must
            // not erase a result from another source or accumulate native workers.
            tpm = StartIfIdle(ref _pendingTpm, () => ReadTpm(observedAtUtc));
            bitLocker = StartIfIdle(ref _pendingBitLocker, () => ReadBitLocker(observedAtUtc));
            tbs = StartIfIdle(ref _pendingTbs, () => ReadTbs(observedAtUtc));
        }

        var tpmWait = AwaitSource(tpm, TpmUnavailable(observedAtUtc, "busy"),
            TpmUnavailable(observedAtUtc, "read_timeout"), cancellationToken);
        var bitLockerWait = AwaitSource(bitLocker, BitLockerUnavailable(observedAtUtc, "busy"),
            BitLockerUnavailable(observedAtUtc, "read_timeout"), cancellationToken);
        var tbsWait = AwaitSource<TpmStatusEvidence?>(tbs, null, null, cancellationToken);
        await Task.WhenAll(tpmWait, bitLockerWait, tbsWait).ConfigureAwait(false);
        var wmi = await tpmWait.ConfigureAwait(false);
        var fallback = await tbsWait.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return (wmi.State is "available" or "partial" ? wmi : fallback ?? wmi,
            await bitLockerWait.ConfigureAwait(false));
    }

    public (TpmStatusEvidence Tpm, BitLockerStatusEvidence BitLocker) Read(DateTimeOffset observedAtUtc) =>
        ReadAsync(observedAtUtc).AsTask().GetAwaiter().GetResult();

    private static Task<T>? StartIfIdle<T>(ref Task<T>? pending, Func<T> read)
    {
        if (pending is { IsCompleted: false }) return null;
        return pending = Task.Run(read);
    }

    private async Task<T> AwaitSource<T>(Task<T>? task, T busy, T timeout, CancellationToken token)
    {
        if (task is null) return busy;
        try { return await task.WaitAsync(_readWait, token).ConfigureAwait(false); }
        catch (TimeoutException) { return timeout; }
    }

    private TpmStatusEvidence ReadTpm(DateTimeOffset at)
    {
        try { return ProjectTpm(at, _provider.ReadTpm()); }
        catch (Exception error) when (IsReadFailure(error)) { return TpmUnavailable(at, FailureReason(error)); }
    }

    private BitLockerStatusEvidence ReadBitLocker(DateTimeOffset at)
    {
        try
        {
            var read = _provider.ReadBitLocker(MaximumVolumes);
            return ProjectBitLocker(at, read.Volumes, read.Truncated);
        }
        catch (Exception error) when (IsReadFailure(error)) { return BitLockerUnavailable(at, FailureReason(error)); }
    }

    private TpmStatusEvidence? ReadTbs(DateTimeOffset at)
    {
        try { return ProjectTbsVersion(at, _readTbsVersion()); }
        catch (Exception error) when (IsReadFailure(error)) { return null; }
    }

    internal static TpmStatusEvidence? ProjectTbsVersion(DateTimeOffset at, uint? version)
    {
        var spec = version switch { 1u => "1.2", 2u => "2.0", _ => null };
        return spec is null ? null : new(TpmStatusEvidence.TbsSource, "partial", at,
            TpmStatusEvidence.TbsVersionOnlyReason, null, null, null, spec);
    }
    internal static TpmStatusEvidence ProjectTpm(DateTimeOffset observedAtUtc, IReadOnlyList<TpmStatusProperties> rows)
    {
        if (rows.Count == 0) return TpmUnavailable(observedAtUtc, "status_instance_missing");
        if (rows.Count != 1) return TpmUnavailable(observedAtUtc, "ambiguous_status_instances");
        var row = rows[0];
        var enabled = ReadBoolean(row.Enabled);
        var activated = ReadBoolean(row.Activated);
        var owned = ReadBoolean(row.Owned);
        var version = ReadText(row.SpecVersion, 64);
        var known = (enabled is null ? 0 : 1) + (activated is null ? 0 : 1) + (owned is null ? 0 : 1)
            + (version is null ? 0 : 1);
        var state = known == 0 ? "unknown" : known == 4 ? "available" : "partial";
        return new(TpmStatusEvidence.WmiSource, state, observedAtUtc,
            known == 0 ? "status_fields_missing_or_invalid" : known == 4 ? null : "status_fields_partial",
            enabled, activated, owned, version);
    }

    internal static BitLockerStatusEvidence ProjectBitLocker(DateTimeOffset observedAtUtc,
        IReadOnlyList<BitLockerVolumeProperties> rows, bool truncated = false)
    {
        if (rows.Count == 0) return BitLockerUnavailable(observedAtUtc, "no_volume_results");
        if (rows.Count > MaximumVolumes)
        {
            rows = rows.Take(MaximumVolumes).ToArray();
            truncated = true;
        }
        var volumes = rows.Select(ProjectVolume).ToArray();
        var state = truncated ? "partial"
            : volumes.All(volume => volume.State == "available") ? "available"
            : volumes.All(volume => volume.State == "access_denied") ? "access_denied"
            : volumes.All(volume => volume.State == "unavailable") ? "unavailable"
            : volumes.All(volume => volume.State == "unknown") ? "unknown"
            : "partial";
        return new(BitLockerStatusEvidence.WmiSource, state, observedAtUtc,
            truncated ? "volume_limit_reached" : state == "partial" ? "some_volume_status_unavailable"
                : state is "unknown" or "unavailable" ? "status_fields_missing_or_invalid" : null,
            Array.AsReadOnly(volumes));
    }

    internal static string FailureReason(Exception error) => error switch
    {
        UnauthorizedAccessException or System.Security.SecurityException
            or ManagementException { ErrorCode: ManagementStatus.AccessDenied }
            or COMException { HResult: unchecked((int)0x80070005) or unchecked((int)0x80041003) } => "access_denied",
        ManagementException { ErrorCode: ManagementStatus.InvalidNamespace or ManagementStatus.InvalidClass }
            or COMException { HResult: unchecked((int)0x8004100E) or unchecked((int)0x80041010) } => "unsupported",
        ManagementException { ErrorCode: ManagementStatus.Timedout } => "read_timeout",
        _ => "status_query_failed"
    };

    private static BitLockerVolumeEvidence ProjectVolume(BitLockerVolumeProperties row)
    {
        if (row.ErrorReason is not null)
            return new(row.DriveLetter, row.ErrorReason == "access_denied" ? "access_denied" : "unavailable",
                row.ErrorReason, null, null, null);
        if (row.ProtectionReturn is not 0 || row.ConversionReturn is not 0)
            return new(row.DriveLetter, "unavailable", "status_query_failed", null, null, null);
        var protectionValid = row.ProtectionStatus is 0 or 1 or 2;
        var conversionValid = row.ConversionStatus is >= 0 and <= 5;
        var percentageValid = row.EncryptionPercentage is <= 100;
        var known = (protectionValid ? 1 : 0) + (conversionValid ? 1 : 0) + (percentageValid ? 1 : 0);
        var state = known == 0 ? "unknown" : known == 3 ? "available" : "partial";
        return new(row.DriveLetter, state, known == 3 ? null : "status_fields_partial",
            protectionValid ? (int)row.ProtectionStatus!.Value : null,
            conversionValid ? (int)row.ConversionStatus!.Value : null,
            percentageValid ? (int)row.EncryptionPercentage!.Value : null);
    }

    internal static bool IsReadFailure(Exception error) => error is ManagementException or COMException
        or UnauthorizedAccessException or System.Security.SecurityException or IOException or InvalidOperationException;

    private static bool? ReadBoolean(object? value) => value switch
    {
        bool result => result,
        byte number when number is 0 or 1 => number == 1,
        int number when number is 0 or 1 => number == 1,
        _ => null
    };

    private static string? ReadText(object? value, int maximumLength) => value is string text
        && text.Length is > 0 && text.Length <= maximumLength && text.All(character => !char.IsControl(character))
            ? text : null;

    private static uint? ReadUInt32(object? value) => value switch
    {
        uint number => number,
        ushort number => number,
        byte number => number,
        int number when number >= 0 => (uint)number,
        long number when number is >= 0 and <= uint.MaxValue => (uint)number,
        _ => null
    };

    internal static TpmStatusEvidence TpmUnavailable(DateTimeOffset at, string reason) =>
        new(TpmStatusEvidence.WmiSource, reason is "access_denied" or "unsupported" ? reason : "unavailable",
            at, reason, null, null, null, null);

    internal static BitLockerStatusEvidence BitLockerUnavailable(DateTimeOffset at, string reason) =>
        new(BitLockerStatusEvidence.WmiSource, reason is "access_denied" or "unsupported" ? reason : "unavailable",
            at, reason, []);
}
