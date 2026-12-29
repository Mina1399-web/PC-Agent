using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.Desktop;

internal enum BluetoothDeviceAction { Pair, Remove, Connect, Disconnect }

// Only the friendly label and status belong in a confirmation dialog. Stable IDs and
// fingerprints may contain hardware addresses; keep them within the dispatch adapter.
internal sealed record BluetoothDevicePresentation(
    string DisplayName, DeviceStatus Status, BluetoothConnectionState ConnectionState,
    bool IsPaired, bool IsConnected, DateTimeOffset MeasuredAt);

internal sealed record BluetoothDeviceIntent(BluetoothDeviceAction Action, BluetoothDevicePresentation Presentation);

internal enum BluetoothDeviceOperationStatus { NoChange, SettingsHandoffOnly, VerifiedStateChange, Uncertain }

internal sealed record BluetoothDeviceOperationResult(
    BluetoothDeviceOperationStatus Status, OperationOutcome? ProviderOutcome = null, string? MessageCode = null);

internal sealed class DeviceCenterBluetoothDeviceControls
{
    private readonly object gate = new();
    private readonly Func<CancellationToken, Task<BluetoothSnapshot?>> readSnapshot;
    private readonly Func<string?> readSelectedDeviceId;
    private readonly Func<string, string?, bool, CancellationToken, Task<OperationResult>> pairAsync;
    private readonly Func<string, string?, bool, CancellationToken, Task<OperationResult>> removeAsync;
    private readonly Func<string, string?, bool, CancellationToken, Task<OperationResult>> connectAsync;
    private readonly Func<string, string?, bool, CancellationToken, Task<OperationResult>> disconnectAsync;
    private readonly Func<BluetoothDeviceAction, BluetoothDevicePresentation, Task<bool>> confirm;
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan freshnessWindow;
    private PendingBluetoothOperation? pending;
    private bool busy;

    public DeviceCenterBluetoothDeviceControls(
        Func<CancellationToken, Task<BluetoothSnapshot?>> readSnapshot,
        Func<string?> readSelectedDeviceId,
        Func<string, string?, bool, CancellationToken, Task<OperationResult>> pairAsync,
        Func<string, string?, bool, CancellationToken, Task<OperationResult>> removeAsync,
        Func<string, string?, bool, CancellationToken, Task<OperationResult>> connectAsync,
        Func<string, string?, bool, CancellationToken, Task<OperationResult>> disconnectAsync,
        Func<BluetoothDeviceAction, BluetoothDevicePresentation, Task<bool>> confirm,
        TimeProvider timeProvider,
        TimeSpan? freshnessWindow = null)
    {
        this.readSnapshot = readSnapshot ?? throw new ArgumentNullException(nameof(readSnapshot));
        // Supply a thread-safe current-selection projection; no WPF control is accessed here.
        this.readSelectedDeviceId = readSelectedDeviceId ?? throw new ArgumentNullException(nameof(readSelectedDeviceId));
        this.pairAsync = pairAsync ?? throw new ArgumentNullException(nameof(pairAsync));
        this.removeAsync = removeAsync ?? throw new ArgumentNullException(nameof(removeAsync));
        this.connectAsync = connectAsync ?? throw new ArgumentNullException(nameof(connectAsync));
        this.disconnectAsync = disconnectAsync ?? throw new ArgumentNullException(nameof(disconnectAsync));
        this.confirm = confirm ?? throw new ArgumentNullException(nameof(confirm));
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        if (freshnessWindow is { } window && window <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(freshnessWindow));
        this.freshnessWindow = freshnessWindow ?? TimeSpan.FromSeconds(30);
    }

    public async Task<BluetoothDeviceIntent?> CaptureIntentAsync(
        BluetoothDeviceAction action, string deviceId, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || string.IsNullOrWhiteSpace(deviceId))
            return null;
        lock (gate)
        {
            if (busy || pending is not null) return null;
            busy = true;
        }
        try
        {
            if (!SelectionMatches(deviceId)) return null;
            var snapshot = await readSnapshot(cancellationToken).ConfigureAwait(false);
            var observedAt = timeProvider.GetUtcNow();
            if (cancellationToken.IsCancellationRequested || !SelectionMatches(deviceId) ||
                !TryGetValidatedDevice(snapshot, deviceId, observedAt, out var device) || !IsEligible(action, device))
                return null;

            var presentation = CreatePresentation(device);
            if (!TryGetTimestamp(out var preparedTimestamp)) return null;
            var intent = new BluetoothDeviceIntent(action, presentation);
            var operation = new PendingBluetoothOperation(
                intent, deviceId, device.IdentityFingerprint!, observedAt, preparedTimestamp);
            if (!await confirm(action, presentation).ConfigureAwait(false) || cancellationToken.IsCancellationRequested ||
                !SelectionMatches(deviceId) || !IsConsentCurrent(operation, out _)) return null;

            lock (gate)
            {
                pending = operation;
                return intent;
            }
        }
        catch (Exception) { return null; } // No dispatch attempted; fail closed.
        finally { lock (gate) busy = false; }
    }

    public void DismissIntent(BluetoothDeviceIntent? intent)
    {
        lock (gate)
        {
            if (pending is not null && ReferenceEquals(intent, pending.Intent)) pending = null;
        }
    }

    public async Task<BluetoothDeviceOperationResult> ExecuteAsync(BluetoothDeviceIntent? intent, CancellationToken cancellationToken)
    {
        PendingBluetoothOperation operation;
        lock (gate)
        {
            if (busy || intent is null || pending is null || !ReferenceEquals(intent, pending.Intent))
                return NoChange();
            operation = pending;
            pending = null; // consume even if revalidation fails or the caller cancels
            busy = true;
        }

        var dispatchAttempted = false;
        try
        {
            if (cancellationToken.IsCancellationRequested || !SelectionMatches(operation.DeviceId) ||
                !IsConsentCurrent(operation, out _)) return NoChange();
            var snapshot = await readSnapshot(cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested || !SelectionMatches(operation.DeviceId) ||
                !IsConsentCurrent(operation, out var observedAt) ||
                !TryGetValidatedDevice(snapshot, operation.DeviceId, observedAt, out var device) ||
                !string.Equals(device.IdentityFingerprint, operation.Fingerprint, StringComparison.Ordinal) ||
                !HasSameConfirmedState(device, intent.Presentation) || !IsEligible(intent.Action, device))
                return NoChange();

            // Re-check the prepared evidence immediately before dispatch; no await may intervene.
            if (cancellationToken.IsCancellationRequested || !SelectionMatches(operation.DeviceId) ||
                !IsConsentCurrent(operation, out _))
                return NoChange();

            dispatchAttempted = true;
            var providerResult = await SelectDelegate(intent.Action)(
                operation.DeviceId, operation.Fingerprint, true, cancellationToken).ConfigureAwait(false);
            return Classify(providerResult, intent.Action, operation.DeviceId);
        }
        catch (Exception) { return dispatchAttempted ? Uncertain() : NoChange(); }
        finally { lock (gate) busy = false; }
    }

    private bool SelectionMatches(string id) => string.Equals(readSelectedDeviceId(), id, StringComparison.Ordinal);

    private Func<string, string?, bool, CancellationToken, Task<OperationResult>> SelectDelegate(BluetoothDeviceAction action) => action switch
    {
        BluetoothDeviceAction.Pair => pairAsync,
        BluetoothDeviceAction.Remove => removeAsync,
        BluetoothDeviceAction.Connect => connectAsync,
        BluetoothDeviceAction.Disconnect => disconnectAsync,
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };

    private bool TryGetValidatedDevice(BluetoothSnapshot? snapshot, string deviceId, DateTimeOffset now, out BluetoothDeviceRecord device)
    {
        device = null!;
        if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.Source) || !snapshot.EnumerationComplete ||
            snapshot.Adapters is null || snapshot.Devices is null || snapshot.Issues is null ||
            snapshot.Issues.Any(issue => issue is null || issue.IsBlocking) || !IsFresh(snapshot.MeasuredAt, now)) return false;

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var fingerprints = new HashSet<string>(StringComparer.Ordinal);
        BluetoothDeviceRecord? match = null;
        foreach (var candidate in snapshot.Devices)
        {
            if (candidate is null || candidate.Identity is null || candidate.Identity.Kind != "bluetooth-device" ||
                string.IsNullOrWhiteSpace(candidate.Source) || string.IsNullOrWhiteSpace(candidate.Identity.StableId) ||
                string.IsNullOrWhiteSpace(candidate.IdentityFingerprint) || string.IsNullOrWhiteSpace(candidate.DisplayName) ||
                candidate.Status is not (DeviceStatus.Available or DeviceStatus.Partial) || !KnownState(candidate) ||
                candidate.Issues is null || candidate.Issues.Any(issue => issue is null || issue.IsBlocking) ||
                !IsFresh(candidate.MeasuredAt, now) || !ids.Add(candidate.Identity.StableId) ||
                !fingerprints.Add(candidate.IdentityFingerprint)) return false;
            if (string.Equals(candidate.Identity.StableId, deviceId, StringComparison.Ordinal)) match = candidate;
        }

        if (match is null) return false;
        device = match;
        return true;
    }

    private bool IsFresh(DateTimeOffset measuredAt, DateTimeOffset now) =>
        measuredAt <= now && now - measuredAt <= freshnessWindow;

    private bool IsConsentCurrent(PendingBluetoothOperation operation, out DateTimeOffset now)
    {
        now = timeProvider.GetUtcNow();
        if (now < operation.LastObservedUtc || !IsFresh(operation.Intent.Presentation.MeasuredAt, now) ||
            !TryGetTimestamp(out var timestamp) || timestamp < operation.LastObservedTimestamp) return false;
        try
        {
            var elapsed = timeProvider.GetElapsedTime(operation.PreparedTimestamp, timestamp);
            if (elapsed < TimeSpan.Zero || elapsed > freshnessWindow) return false;
            operation.LastObservedUtc = now;
            operation.LastObservedTimestamp = timestamp;
            return true;
        }
        catch (Exception) { return false; }
    }

    private bool TryGetTimestamp(out long timestamp)
    {
        try { timestamp = timeProvider.GetTimestamp(); return true; }
        catch (Exception) { timestamp = 0; return false; }
    }

    // Live disconnected/paired rows legitimately have Partial status (e.g. unavailable battery);
    // only its explicit, internally consistent action state on a complete snapshot is usable.
    private static bool KnownState(BluetoothDeviceRecord d) => d.ConnectionState switch
    {
        BluetoothConnectionState.Connected => d.IsConnected,
        BluetoothConnectionState.Paired => d.IsPaired && !d.IsConnected,
        BluetoothConnectionState.Disconnected => !d.IsPaired && !d.IsConnected,
        _ => false,
    };

    private static bool IsEligible(BluetoothDeviceAction action, BluetoothDeviceRecord device) => action switch
    {
        BluetoothDeviceAction.Pair => !device.IsPaired && !device.IsConnected,
        BluetoothDeviceAction.Remove => device.IsPaired,
        BluetoothDeviceAction.Connect => device.IsPaired && !device.IsConnected,
        BluetoothDeviceAction.Disconnect => device.IsPaired && device.IsConnected,
        _ => false,
    };

    private static bool HasSameConfirmedState(BluetoothDeviceRecord device, BluetoothDevicePresentation presentation) =>
        string.Equals(device.DisplayName, presentation.DisplayName, StringComparison.Ordinal) &&
        device.Status == presentation.Status && device.ConnectionState == presentation.ConnectionState &&
        device.IsPaired == presentation.IsPaired && device.IsConnected == presentation.IsConnected;

    private static BluetoothDevicePresentation CreatePresentation(BluetoothDeviceRecord device) => new(
        device.DisplayName, device.Status, device.ConnectionState, device.IsPaired, device.IsConnected, device.MeasuredAt);

    private static BluetoothDeviceOperationResult Classify(OperationResult? result, BluetoothDeviceAction action, string id)
    {
        var actionCode = action switch
        {
            BluetoothDeviceAction.Pair => "ActionBluetoothPair",
            BluetoothDeviceAction.Remove => "ActionBluetoothRemove",
            BluetoothDeviceAction.Connect => "ActionBluetoothConnect",
            BluetoothDeviceAction.Disconnect => "ActionBluetoothDisconnect",
            _ => null,
        };
        if (result is null || actionCode is null || result.ActionCode != actionCode || result.TargetId != id) return Uncertain();

        var status = BluetoothDeviceOperationStatus.Uncertain;
        if (action is BluetoothDeviceAction.Pair or BluetoothDeviceAction.Remove)
        {
            // Pair and removal pass through OperationRunner and only Confirmed means readback matched.
            if (result.Outcome == OperationOutcome.Confirmed &&
                (action == BluetoothDeviceAction.Pair ? result.ReadbackSummary == "True" : result.ReadbackSummary is "removed" or "unpaired"))
                status = BluetoothDeviceOperationStatus.VerifiedStateChange;
        }
        else if (result.Outcome == OperationOutcome.Accepted && result.Detail == "system_dialog_opened" && !result.SystemMayHaveChanged)
            status = BluetoothDeviceOperationStatus.SettingsHandoffOnly;
        else if (result.Outcome == OperationOutcome.Confirmed && result.MessageCode == "OpNoOp" && !result.SystemMayHaveChanged)
            status = BluetoothDeviceOperationStatus.NoChange;

        if (status == BluetoothDeviceOperationStatus.Uncertain && !result.SystemMayHaveChanged &&
            result.Outcome is OperationOutcome.Rejected or OperationOutcome.Cancelled or OperationOutcome.Unsupported or
                OperationOutcome.StaleIdentity or OperationOutcome.ConfirmationRequired or OperationOutcome.SimulationBlocked or OperationOutcome.Failed)
            status = BluetoothDeviceOperationStatus.NoChange;
        return new(status, result.Outcome, result.MessageCode);
    }

    private static BluetoothDeviceOperationResult NoChange() => new(BluetoothDeviceOperationStatus.NoChange);
    private static BluetoothDeviceOperationResult Uncertain() => new(BluetoothDeviceOperationStatus.Uncertain);
    private sealed record PendingBluetoothOperation(
        BluetoothDeviceIntent Intent, string DeviceId, string Fingerprint,
        DateTimeOffset PreparedUtc, long PreparedTimestamp)
    {
        public DateTimeOffset LastObservedUtc { get; set; } = PreparedUtc;
        public long LastObservedTimestamp { get; set; } = PreparedTimestamp;
    }
}
