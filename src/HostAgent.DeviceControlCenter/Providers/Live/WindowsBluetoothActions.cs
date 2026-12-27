using System.Collections.Concurrent;
using System.Globalization;
using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Services;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace HostAgent.DeviceControlCenter.Providers.Live;

public sealed partial class WindowsBluetoothProvider
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> RadioOperationReservations = new(StringComparer.Ordinal);

    public async Task<OperationResult> SetRadioAsync(string adapterId, string? expectedFingerprint, bool enabled, bool confirmed, CancellationToken cancellationToken)
    {
        var guard = new OperationGuard("ActionBluetoothRadio", adapterId, expectedFingerprint, IsSimulated, true, confirmed, timeProvider);

        Task<OperationResult> RunAsync() => OperationRunner.ExecuteAsync(
                guard,
                token => Task.Run(() => readSnapshotCore(token), token),
                snapshot => LocateAdapter(snapshot, adapterId),
                (snapshot, lookup, token) => WriteRadioStateAsync(adapterId, lookup.CurrentFingerprint, enabled, token),
                (snapshot, lookup) => VerifyRadioState(snapshot, adapterId, lookup.CurrentFingerprint, enabled),
                cancellationToken);

        if (guard.IsSimulated) return OperationRunner.Result(guard, OperationOutcome.SimulationBlocked, "ErrSimulationBlocked");
        if (guard.RequiresConfirmation && !guard.Confirmed)
            return OperationRunner.Result(guard, OperationOutcome.ConfirmationRequired, "ErrConfirmationRequired");
        if (cancellationToken.IsCancellationRequested)
            return OperationRunner.Result(guard, OperationOutcome.Cancelled, "OpCancelled");

        // Invalid targets are rejected by OperationRunner without adding attacker-controlled keys.
        if (string.IsNullOrWhiteSpace(adapterId)) return await RunAsync().ConfigureAwait(false);

        var reservation = RadioOperationReservations.GetOrAdd(adapterId, static _ => new SemaphoreSlim(1, 1));
        if (!reservation.Wait(0))
            return OperationRunner.Result(guard, OperationOutcome.Rejected, "ErrOperationInProgress", "same_radio_operation_in_progress");

        try
        {
            // WriteRadioStateAsync and its independent post-write readback complete before release.
            return await RunAsync().ConfigureAwait(false);
        }
        finally
        {
            reservation.Release();
        }
    }

    public Task<OperationResult> PairAsync(string deviceId, string? expectedFingerprint, bool confirmed, CancellationToken cancellationToken)
    {
        var guard = new OperationGuard("ActionBluetoothPair", deviceId, expectedFingerprint, IsSimulated, true, confirmed, timeProvider);
        return OperationRunner.ExecuteAsync(
            guard,
            token => Task.Run(() => ReadCore(token), token),
            snapshot => LocateDevice(snapshot, deviceId),
            (snapshot, lookup, token) => Task.Run(() => WritePair(deviceId, lookup.CurrentFingerprint, token), token),
            (snapshot, lookup) => VerifyPair(snapshot, deviceId, lookup.CurrentFingerprint),
            cancellationToken);
    }

    public Task<OperationResult> RemoveAsync(string deviceId, string? expectedFingerprint, bool confirmed, CancellationToken cancellationToken)
    {
        var guard = new OperationGuard("ActionBluetoothRemove", deviceId, expectedFingerprint, IsSimulated, true, confirmed, timeProvider);
        return OperationRunner.ExecuteAsync(
            guard,
            token => Task.Run(() => ReadCore(token), token),
            snapshot => LocateDevice(snapshot, deviceId),
            (snapshot, lookup, token) => Task.Run(() => WriteUnpair(deviceId, lookup.CurrentFingerprint, token), token),
            (snapshot, lookup) => VerifyRemoval(snapshot, deviceId, lookup.CurrentFingerprint),
            cancellationToken);
    }

    public Task<OperationResult> ConnectAsync(string deviceId, string? expectedFingerprint, bool confirmed, CancellationToken cancellationToken) =>
        CompleteWithSettingsDialogAsync("ActionBluetoothConnect", deviceId, expectedFingerprint, confirmed, disconnect: false, cancellationToken);

    public Task<OperationResult> DisconnectAsync(string deviceId, string? expectedFingerprint, bool confirmed, CancellationToken cancellationToken) =>
        CompleteWithSettingsDialogAsync("ActionBluetoothDisconnect", deviceId, expectedFingerprint, confirmed, disconnect: true, cancellationToken);

    public Task<OperationResult> OpenSettingsAsync(CancellationToken cancellationToken) =>
        systemLauncher.OpenAsync("ActionOpenSystemDialog", "bluetooth-settings", SystemLaunchTarget.BluetoothSettings, null, cancellationToken);

    private async Task<OperationResult> CompleteWithSettingsDialogAsync(
        string actionCode,
        string deviceId,
        string? expectedFingerprint,
        bool confirmed,
        bool disconnect,
        CancellationToken cancellationToken)
    {
        var guard = new OperationGuard(actionCode, deviceId, expectedFingerprint, IsSimulated, true, confirmed, timeProvider);
        if (!confirmed)
        {
            return OperationRunner.Result(guard, OperationOutcome.ConfirmationRequired, "ErrConfirmationRequired");
        }

        if (IsSimulated)
        {
            return OperationRunner.Result(guard, OperationOutcome.SimulationBlocked, "ErrSimulationBlocked");
        }

        try
        {
            var snapshot = await Task.Run(() => ReadCore(cancellationToken), cancellationToken).ConfigureAwait(false);
            var lookup = LocateDevice(snapshot, deviceId);
            if (!lookup.Found)
            {
                return OperationRunner.Result(guard, lookup.FailureOutcome, lookup.FailureMessageCode ?? "ErrIdentityMismatch");
            }

            if (OperationRunner.FingerprintMismatch(expectedFingerprint, lookup.CurrentFingerprint))
            {
                return OperationRunner.Result(guard, OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
            }

            var device = snapshot.Devices.First(candidate => candidate.Identity.StableId == deviceId);
            if (disconnect && !device.IsConnected)
            {
                return OperationRunner.Result(guard, OperationOutcome.Confirmed, "OpNoOp", "already_disconnected");
            }

            if (!disconnect && device.IsConnected)
            {
                return OperationRunner.Result(guard, OperationOutcome.Confirmed, "OpNoOp", "already_connected");
            }

            var dialog = await systemLauncher.OpenAsync(actionCode, deviceId, SystemLaunchTarget.BluetoothSettings, null, cancellationToken).ConfigureAwait(false);
            return dialog.IsAccepted
                ? OperationRunner.Result(guard, OperationOutcome.Accepted, null, "system_dialog_opened")
                : dialog with { ActionCode = actionCode, TargetId = deviceId };
        }
        catch (OperationCanceledException)
        {
            return OperationRunner.Result(guard, OperationOutcome.Cancelled, "OpCancelled");
        }
        catch (Exception exception)
        {
            return OperationRunner.Result(guard, OperationOutcome.Failed, exception is UnauthorizedAccessException ? "ErrAccessDenied" : "ErrApiFailure", exception.GetType().Name);
        }
    }

    internal static OperationTargetLookup LocateAdapter(BluetoothSnapshot snapshot, string adapterId)
    {
        if (string.IsNullOrWhiteSpace(adapterId))
        {
            return new OperationTargetLookup(false);
        }

        if (!snapshot.AdaptersComplete)
        {
            return new OperationTargetLookup(false, FailureOutcome: OperationOutcome.Rejected, FailureMessageCode: "ErrEnumerationIncomplete");
        }

        var matches = snapshot.Adapters
            .Where(candidate => string.Equals(candidate.Identity.StableId, adapterId, StringComparison.Ordinal))
            .ToArray();
        return matches.Length switch
        {
            0 => new OperationTargetLookup(false),
            > 1 => new OperationTargetLookup(false, FailureOutcome: OperationOutcome.Rejected, FailureMessageCode: "ErrAmbiguousIdentity"),
            _ => new OperationTargetLookup(true, matches[0].IdentityFingerprint),
        };
    }

    internal static OperationTargetLookup LocateDevice(BluetoothSnapshot snapshot, string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return new OperationTargetLookup(false);
        }

        if (!snapshot.DevicesComplete)
        {
            return new OperationTargetLookup(false, FailureOutcome: OperationOutcome.Rejected, FailureMessageCode: "ErrEnumerationIncomplete");
        }

        var matches = snapshot.Devices
            .Where(candidate => string.Equals(candidate.Identity.StableId, deviceId, StringComparison.Ordinal))
            .ToArray();
        return matches.Length switch
        {
            0 => new OperationTargetLookup(false),
            > 1 => new OperationTargetLookup(false, FailureOutcome: OperationOutcome.Rejected, FailureMessageCode: "ErrAmbiguousIdentity"),
            _ => new OperationTargetLookup(true, matches[0].IdentityFingerprint),
        };
    }

    internal async Task<OperationWriteAttempt> WriteRadioStateAsync(
        string adapterId,
        string? expectedFingerprint,
        bool enabled,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(expectedFingerprint))
        {
            return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        }

        IReadOnlyList<IWindowsRadioDevice> radioInformation;
        try
        {
            radioInformation = await radioEnumerator.FindRadiosAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new OperationWriteAttempt(OperationOutcome.Cancelled, "OpCancelled");
        }
        catch (Exception)
        {
            return new OperationWriteAttempt(OperationOutcome.Failed, "ErrApiFailure");
        }

        IWindowsRadioDevice? matchedRadio = null;
        string? matchedFingerprint = null;
        var matchCount = 0;
        foreach (var radio in radioInformation)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new OperationWriteAttempt(OperationOutcome.Cancelled, "OpCancelled");
            }

            if (!string.Equals(AdapterStableId(radio.InformationId), adapterId, StringComparison.Ordinal))
            {
                continue;
            }

            if (radio.Kind != RadioKind.Bluetooth)
            {
                continue;
            }

            matchCount++;
            if (matchCount > 1)
            {
                return new OperationWriteAttempt(OperationOutcome.Rejected, "ErrAmbiguousIdentity");
            }

            matchedRadio = radio;
            matchedFingerprint = AdapterFingerprint(radio.InformationId, radio.Name);
        }

        if (matchCount == 0 || matchedRadio is null)
        {
            return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        }

        if (!string.Equals(matchedFingerprint, expectedFingerprint, StringComparison.Ordinal))
        {
            return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        }

        RadioAccessStatus access;
        try
        {
            access = await uiDispatcher
                .InvokeAsync(() => radioAccess.RequestAccessAsync(cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new OperationWriteAttempt(OperationOutcome.Cancelled, "OpCancelled");
        }
        catch (Exception)
        {
            return new OperationWriteAttempt(OperationOutcome.Failed, "ErrApiFailure");
        }

        var accessFailure = MapRadioAccessStatus(access);
        if (accessFailure is not null)
        {
            return accessFailure;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return new OperationWriteAttempt(OperationOutcome.Cancelled, "OpCancelled");
        }

        // After the final pre-dispatch cancellation check, the radio API has no
        // supported cancellation path. Keep observing the native completion.
        var result = await matchedRadio
            .SetStateAsync(enabled ? RadioState.On : RadioState.Off, CancellationToken.None)
            .ConfigureAwait(false);
        return MapRadioSetStatus(result);
    }

    private static OperationWriteAttempt WritePair(string deviceId, string? expectedFingerprint, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(expectedFingerprint))
        {
            return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        }

        DeviceInformation? information;
        try
        {
            information = DeviceInformation.CreateFromIdAsync(deviceId, RequestedDeviceProperties)
                .AsTask()
                .WaitAsync(cancellationToken)
                .GetAwaiter()
                .GetResult();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return new OperationWriteAttempt(OperationOutcome.Failed, "ErrApiFailure");
        }

        if (information is null || !MatchesFingerprint(information, deviceId, expectedFingerprint))
        {
            return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        }

        var pairing = information.Pairing;
        if (pairing is null)
        {
            return new OperationWriteAttempt(OperationOutcome.Failed, "ErrApiFailure");
        }

        try
        {
            var result = pairing.PairAsync()
                .AsTask()
                .WaitAsync(cancellationToken)
                .GetAwaiter()
                .GetResult();
            return MapPairingResult(result.Status);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return new OperationWriteAttempt(OperationOutcome.Failed, "ErrApiFailure");
        }
    }

    private static OperationWriteAttempt WriteUnpair(string deviceId, string? expectedFingerprint, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(expectedFingerprint))
        {
            return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        }

        DeviceInformation? information;
        try
        {
            information = DeviceInformation.CreateFromIdAsync(deviceId, RequestedDeviceProperties)
                .AsTask()
                .WaitAsync(cancellationToken)
                .GetAwaiter()
                .GetResult();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return new OperationWriteAttempt(OperationOutcome.Failed, "ErrApiFailure");
        }

        if (information is null || !MatchesFingerprint(information, deviceId, expectedFingerprint))
        {
            return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        }

        var pairing = information.Pairing;
        if (pairing is null)
        {
            return new OperationWriteAttempt(OperationOutcome.Failed, "ErrApiFailure");
        }

        try
        {
            var result = pairing.UnpairAsync()
                .AsTask()
                .WaitAsync(cancellationToken)
                .GetAwaiter()
                .GetResult();
            return MapUnpairingResult(result.Status);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return new OperationWriteAttempt(OperationOutcome.Failed, "ErrApiFailure");
        }
    }

    private static bool MatchesFingerprint(DeviceInformation information, string deviceId, string? expectedFingerprint)
    {
        if (string.IsNullOrWhiteSpace(expectedFingerprint))
        {
            return false;
        }

        var currentId = string.IsNullOrWhiteSpace(information.Id) ? deviceId : information.Id.Trim();
        var address = NormalizeAddress(TryReadString(information, "System.Devices.Aep.DeviceAddress"));
        return string.Equals(DeviceFingerprint(currentId, address), expectedFingerprint, StringComparison.Ordinal);
    }

    internal static OperationReadback VerifyRadioState(
        BluetoothSnapshot snapshot,
        string adapterId,
        string? expectedFingerprint,
        bool enabled)
    {
        if (!snapshot.AdaptersComplete)
        {
            return new OperationReadback(true, false, Summary: "unverified", MessageCode: "ErrEnumerationIncomplete");
        }

        var matches = snapshot.Adapters
            .Where(candidate => string.Equals(candidate.Identity.StableId, adapterId, StringComparison.Ordinal))
            .ToArray();
        if (matches.Length == 0)
        {
            return new OperationReadback(false, false, Summary: "missing", MessageCode: "ErrDeviceDisconnected");
        }

        if (matches.Length > 1)
        {
            return new OperationReadback(true, false, Summary: "ambiguous", MessageCode: "ErrAmbiguousIdentity");
        }

        var adapter = matches[0];
        if (string.IsNullOrWhiteSpace(expectedFingerprint) ||
            string.IsNullOrWhiteSpace(adapter.IdentityFingerprint) ||
            !string.Equals(adapter.IdentityFingerprint, expectedFingerprint, StringComparison.Ordinal))
        {
            return new OperationReadback(true, false, Summary: "identity_mismatch", MessageCode: "ErrIdentityMismatch");
        }

        var expected = enabled ? BluetoothRadioState.On : BluetoothRadioState.Off;
        var matchesState = adapter.RadioState == expected;
        return new OperationReadback(
            true,
            matchesState,
            Summary: adapter.RadioState.ToString(),
            MessageCode: matchesState ? null : "ErrReadbackMismatch");
    }

    internal static OperationReadback VerifyPair(
        BluetoothSnapshot snapshot,
        string deviceId,
        string? expectedFingerprint)
    {
        if (!snapshot.DevicesComplete)
        {
            return new OperationReadback(true, false, Summary: "unverified", MessageCode: "ErrEnumerationIncomplete");
        }

        var matches = snapshot.Devices
            .Where(candidate => string.Equals(candidate.Identity.StableId, deviceId, StringComparison.Ordinal))
            .ToArray();
        if (matches.Length == 0)
        {
            return new OperationReadback(false, false, Summary: "missing", MessageCode: "ErrDeviceDisconnected");
        }

        if (matches.Length > 1)
        {
            return new OperationReadback(true, false, Summary: "ambiguous", MessageCode: "ErrAmbiguousIdentity");
        }

        var device = matches[0];
        if (string.IsNullOrWhiteSpace(expectedFingerprint) ||
            string.IsNullOrWhiteSpace(device.IdentityFingerprint) ||
            !string.Equals(device.IdentityFingerprint, expectedFingerprint, StringComparison.Ordinal))
        {
            return new OperationReadback(true, false, Summary: "identity_mismatch", MessageCode: "ErrIdentityMismatch");
        }

        return new OperationReadback(
            true,
            device.IsPaired,
            Summary: device.IsPaired.ToString(CultureInfo.InvariantCulture),
            MessageCode: device.IsPaired ? null : "ErrReadbackMismatch");
    }

    internal static OperationReadback VerifyRemoval(
        BluetoothSnapshot snapshot,
        string deviceId,
        string? expectedFingerprint)
    {
        if (!snapshot.DevicesComplete)
        {
            return new OperationReadback(true, false, Summary: "unverified", MessageCode: "ErrEnumerationIncomplete");
        }

        var matches = snapshot.Devices
            .Where(candidate => string.Equals(candidate.Identity.StableId, deviceId, StringComparison.Ordinal))
            .ToArray();
        if (matches.Length > 1)
        {
            return new OperationReadback(true, false, Summary: "ambiguous", MessageCode: "ErrAmbiguousIdentity");
        }

        var expectedAddress = ExtractAddress(expectedFingerprint);
        if (expectedAddress is not null &&
            snapshot.Devices.Any(candidate => candidate.IsPaired &&
                string.Equals(candidate.Address, expectedAddress, StringComparison.Ordinal)))
        {
            return new OperationReadback(true, false, Summary: "still_paired", MessageCode: "ErrReadbackMismatch");
        }

        if (matches.Length == 0)
        {
            return new OperationReadback(true, true, Summary: "removed");
        }

        var device = matches[0];
        if (string.IsNullOrWhiteSpace(expectedFingerprint) ||
            string.IsNullOrWhiteSpace(device.IdentityFingerprint) ||
            !string.Equals(device.IdentityFingerprint, expectedFingerprint, StringComparison.Ordinal))
        {
            return new OperationReadback(true, false, Summary: "identity_mismatch", MessageCode: "ErrIdentityMismatch");
        }

        return device.IsPaired
            ? new OperationReadback(true, false, Summary: "still_paired", MessageCode: "ErrReadbackMismatch")
            : new OperationReadback(true, true, Summary: "unpaired");
    }

    private static string? ExtractAddress(string? fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            return null;
        }

        var separator = fingerprint.LastIndexOf('|');
        return separator < 0 || separator == fingerprint.Length - 1
            ? null
            : NormalizeAddress(fingerprint[(separator + 1)..]);
    }

    internal static OperationWriteAttempt? MapRadioAccessStatus(RadioAccessStatus status) => status switch
    {
        RadioAccessStatus.Allowed => null,
        RadioAccessStatus.DeniedByUser or RadioAccessStatus.DeniedBySystem =>
            new OperationWriteAttempt(OperationOutcome.Rejected, "ErrAccessDenied"),
        _ => new OperationWriteAttempt(OperationOutcome.Failed, "ErrApiFailure", status.ToString()),
    };

    internal static OperationWriteAttempt MapRadioSetStatus(RadioAccessStatus status) => status switch
    {
        RadioAccessStatus.Allowed => new OperationWriteAttempt(OperationOutcome.Accepted),
        RadioAccessStatus.DeniedByUser or RadioAccessStatus.DeniedBySystem =>
            new OperationWriteAttempt(OperationOutcome.Rejected, "ErrAccessDenied"),
        _ => new OperationWriteAttempt(OperationOutcome.Accepted, Detail: "radio_set_uncertain"),
    };

    internal static OperationWriteAttempt MapPairingResult(DevicePairingResultStatus status) => status switch
    {
        DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired =>
            new OperationWriteAttempt(OperationOutcome.Accepted),
        DevicePairingResultStatus.AccessDenied =>
            new OperationWriteAttempt(OperationOutcome.Rejected, "ErrAccessDenied"),
        DevicePairingResultStatus.PairingCanceled =>
            new OperationWriteAttempt(OperationOutcome.Cancelled, "OpCancelled"),
        DevicePairingResultStatus.NoSupportedProfiles =>
            new OperationWriteAttempt(OperationOutcome.Unsupported, "ErrUnsupportedAction"),
        _ => new OperationWriteAttempt(OperationOutcome.Failed, "ErrApiFailure", status.ToString()),
    };

    internal static OperationWriteAttempt MapUnpairingResult(DeviceUnpairingResultStatus status) => status switch
    {
        DeviceUnpairingResultStatus.Unpaired or DeviceUnpairingResultStatus.AlreadyUnpaired =>
            new OperationWriteAttempt(OperationOutcome.Accepted),
        DeviceUnpairingResultStatus.AccessDenied =>
            new OperationWriteAttempt(OperationOutcome.Rejected, "ErrAccessDenied"),
        _ => new OperationWriteAttempt(OperationOutcome.Failed, "ErrApiFailure", status.ToString()),
    };
}
