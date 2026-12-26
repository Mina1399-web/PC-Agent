using System.Globalization;
using System.Runtime.InteropServices;
using HostAgent.DeviceControlCenter.Localization;
using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Providers;
using HostAgent.DeviceControlCenter.Providers.Live;
using HostAgent.DeviceControlCenter.Services;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Xunit;

namespace HostAgent.DeviceControlCenter.Tests;

public sealed class BluetoothPairingOutcomeTests
{
    private const string DeviceId = "bt-device-a";
    private const string DeviceAddress = "AABBCCDDEEFF";
    private static readonly string ExpectedFingerprint = WindowsBluetoothProvider.DeviceFingerprint(DeviceId, DeviceAddress);

    [Fact]
    public async Task Pair_ExceptionAfterNativeInvocation_IsUncertainAndNotConfirmedWhenReadbackMismatches()
    {
        var current = Snapshot(Device(DeviceId, DeviceAddress, paired: false));
        var reads = 0;
        var pairing = new FakePairingDevice(
            DeviceId,
            DeviceAddress,
            pairHandler: () => Task.FromException<DevicePairingResultStatus>(new InvalidOperationException("simulated native failure")));
        var provider = CreateProvider(
            () =>
            {
                Interlocked.Increment(ref reads);
                return Volatile.Read(ref current);
            },
            new FakePairingAccess(pairing));

        var result = await WithTimeoutAsync(provider.PairAsync(DeviceId, ExpectedFingerprint, confirmed: true, CancellationToken.None));

        Assert.Equal(1, pairing.PairCalls);
        Assert.Equal(2, Volatile.Read(ref reads));
        Assert.Equal(OperationOutcome.ReadbackFailed, result.Outcome);
        Assert.Equal("ErrReadbackMismatch", result.MessageCode);
        Assert.Equal(nameof(InvalidOperationException), result.Detail);
        Assert.True(result.SystemMayHaveChanged);
        Assert.False(result.IsConfirmed);
        Assert.True(DeviceCenterViewLogic.RequiresRefreshAfterOperation(result));
        Assert.False(provider.IsTargetPending(DeviceId));
    }

    [Fact]
    public async Task Pair_ExceptionAfterNativeInvocation_ConfirmsOnlyWhenReadbackMatches()
    {
        var current = Snapshot(Device(DeviceId, DeviceAddress, paired: false));
        var reads = 0;
        var pairing = new FakePairingDevice(
            DeviceId,
            DeviceAddress,
            pairHandler: () =>
            {
                Volatile.Write(ref current, Snapshot(Device(DeviceId, DeviceAddress, paired: true)));
                return Task.FromException<DevicePairingResultStatus>(new InvalidOperationException("simulated native failure"));
            });
        var provider = CreateProvider(
            () =>
            {
                Interlocked.Increment(ref reads);
                return Volatile.Read(ref current);
            },
            new FakePairingAccess(pairing));

        var result = await WithTimeoutAsync(provider.PairAsync(DeviceId, ExpectedFingerprint, confirmed: true, CancellationToken.None));

        Assert.Equal(1, pairing.PairCalls);
        Assert.Equal(2, Volatile.Read(ref reads));
        Assert.Equal(OperationOutcome.Confirmed, result.Outcome);
        Assert.Equal("True", result.ReadbackSummary);
        Assert.True(result.SystemMayHaveChanged);
        Assert.True(result.IsConfirmed);
    }

    [Fact]
    public async Task Pair_SynchronousNativeThrow_IsTreatedAsPostDispatchUncertainty()
    {
        var current = Snapshot(Device(DeviceId, DeviceAddress, paired: false));
        var reads = 0;
        var pairing = new FakePairingDevice(
            DeviceId,
            DeviceAddress,
            pairHandler: () => throw new InvalidOperationException("simulated synchronous failure"));
        var provider = CreateProvider(
            () =>
            {
                Interlocked.Increment(ref reads);
                return Volatile.Read(ref current);
            },
            new FakePairingAccess(pairing));

        var result = await WithTimeoutAsync(provider.PairAsync(DeviceId, ExpectedFingerprint, confirmed: true, CancellationToken.None));

        Assert.Equal(1, pairing.PairCalls);
        Assert.Equal(2, Volatile.Read(ref reads));
        Assert.Equal(OperationOutcome.ReadbackFailed, result.Outcome);
        Assert.Equal("ErrReadbackMismatch", result.MessageCode);
        Assert.True(result.SystemMayHaveChanged);
        Assert.False(result.IsConfirmed);
    }

    [Fact]
    public async Task Remove_ExceptionAfterNativeInvocation_IsUncertainAndNotConfirmedWhenReadbackMismatches()
    {
        var current = Snapshot(Device(DeviceId, DeviceAddress, paired: true));
        var reads = 0;
        var pairing = new FakePairingDevice(
            DeviceId,
            DeviceAddress,
            unpairHandler: () => Task.FromException<DeviceUnpairingResultStatus>(new InvalidOperationException("simulated native failure")));
        var provider = CreateProvider(
            () =>
            {
                Interlocked.Increment(ref reads);
                return Volatile.Read(ref current);
            },
            new FakePairingAccess(pairing));

        var result = await WithTimeoutAsync(provider.RemoveAsync(DeviceId, ExpectedFingerprint, confirmed: true, CancellationToken.None));

        Assert.Equal(1, pairing.UnpairCalls);
        Assert.Equal(2, Volatile.Read(ref reads));
        Assert.Equal(OperationOutcome.ReadbackFailed, result.Outcome);
        Assert.Equal("ErrReadbackMismatch", result.MessageCode);
        Assert.Equal(nameof(InvalidOperationException), result.Detail);
        Assert.True(result.SystemMayHaveChanged);
        Assert.False(result.IsConfirmed);
        Assert.False(provider.IsTargetPending(DeviceId));
    }

    [Fact]
    public async Task Pair_CancellationBeforeNativeDispatch_ReturnsCancelledWithoutMayHaveChangedOrNativeCall()
    {
        var current = Snapshot(Device(DeviceId, DeviceAddress, paired: false));
        var reads = 0;
        var pairing = new FakePairingDevice(DeviceId, DeviceAddress);
        using var source = new CancellationTokenSource();
        var access = new FakePairingAccess((_, _) =>
        {
            source.Cancel();
            return Task.FromResult<IWindowsBluetoothPairingDevice?>(pairing);
        });
        var provider = CreateProvider(
            () =>
            {
                Interlocked.Increment(ref reads);
                return Volatile.Read(ref current);
            },
            access);

        var result = await WithTimeoutAsync(provider.PairAsync(DeviceId, ExpectedFingerprint, confirmed: true, source.Token));

        Assert.Equal(OperationOutcome.Cancelled, result.Outcome);
        Assert.Equal("OpCancelled", result.MessageCode);
        Assert.False(result.SystemMayHaveChanged);
        Assert.Equal(0, pairing.PairCalls);
        Assert.Equal(1, Volatile.Read(ref reads));
        Assert.Equal(1, access.ResolveCalls);
        Assert.False(provider.IsTargetPending(DeviceId));
    }

    [Fact]
    public async Task Pair_CancellationDuringResolution_ReturnsCancelledWithoutNativeCallOrReadback()
    {
        var current = Snapshot(Device(DeviceId, DeviceAddress, paired: false));
        var reads = 0;
        var pairing = new FakePairingDevice(DeviceId, DeviceAddress);
        var access = new FakePairingAccess((_, _) =>
            Task.FromException<IWindowsBluetoothPairingDevice?>(new OperationCanceledException()));
        var provider = CreateProvider(
            () =>
            {
                Interlocked.Increment(ref reads);
                return Volatile.Read(ref current);
            },
            access);

        var result = await WithTimeoutAsync(provider.PairAsync(DeviceId, ExpectedFingerprint, confirmed: true, CancellationToken.None));

        Assert.Equal(OperationOutcome.Cancelled, result.Outcome);
        Assert.Equal("OpCancelled", result.MessageCode);
        Assert.False(result.SystemMayHaveChanged);
        Assert.Equal(0, pairing.PairCalls);
        Assert.Equal(1, Volatile.Read(ref reads));
        Assert.Equal(1, access.ResolveCalls);
        Assert.False(provider.IsTargetPending(DeviceId));
    }

    [Fact]
    public async Task Pair_CancellationAfterDispatch_KeepsTargetPendingAndRejectsSameTargetUntilCompletion()
    {
        var current = Snapshot(Device(DeviceId, DeviceAddress, paired: false));
        var reads = 0;
        var pending = new TaskCompletionSource<DevicePairingResultStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pairing = new FakePairingDevice(DeviceId, DeviceAddress, pairHandler: () => pending.Task);
        var provider = CreateProvider(
            () =>
            {
                Interlocked.Increment(ref reads);
                return Volatile.Read(ref current);
            },
            new FakePairingAccess(pairing));
        using var source = new CancellationTokenSource();

        var operation = provider.PairAsync(DeviceId, ExpectedFingerprint, confirmed: true, source.Token);
        await WaitUntilAsync(() => pairing.PairCalls == 1);
        Assert.True(provider.IsTargetPending(DeviceId));

        source.Cancel();
        var result = await WithTimeoutAsync(operation);

        Assert.Equal(OperationOutcome.ReadbackFailed, result.Outcome);
        Assert.Equal("ErrReadbackMismatch", result.MessageCode);
        Assert.Equal("write_cancelled_uncertain", result.Detail);
        Assert.True(result.SystemMayHaveChanged);
        Assert.False(result.IsConfirmed);
        Assert.Equal(2, Volatile.Read(ref reads));
        Assert.Equal(1, pairing.PairCalls);
        Assert.True(provider.IsTargetPending(DeviceId));

        var sameTargetPair = await WithTimeoutAsync(provider.PairAsync(DeviceId, ExpectedFingerprint, confirmed: true, CancellationToken.None));
        Assert.Equal(OperationOutcome.Rejected, sameTargetPair.Outcome);
        Assert.Equal("ErrOperationPending", sameTargetPair.MessageCode);
        Assert.False(sameTargetPair.SystemMayHaveChanged);
        Assert.Equal(1, pairing.PairCalls);
        Assert.True(provider.IsTargetPending(DeviceId));

        var sameTargetRemove = await WithTimeoutAsync(provider.RemoveAsync(DeviceId, ExpectedFingerprint, confirmed: true, CancellationToken.None));
        Assert.Equal(OperationOutcome.Rejected, sameTargetRemove.Outcome);
        Assert.Equal("ErrOperationPending", sameTargetRemove.MessageCode);
        Assert.False(sameTargetRemove.SystemMayHaveChanged);
        Assert.Equal(0, pairing.UnpairCalls);

        Volatile.Write(ref current, Snapshot(Device(DeviceId, DeviceAddress, paired: true)));
        pending.SetResult(DevicePairingResultStatus.Paired);
        await WaitUntilAsync(() => !provider.IsTargetPending(DeviceId));

        var subsequent = await WithTimeoutAsync(provider.PairAsync(DeviceId, ExpectedFingerprint, confirmed: true, CancellationToken.None));
        Assert.Equal(OperationOutcome.Confirmed, subsequent.Outcome);
        Assert.True(subsequent.SystemMayHaveChanged);
        Assert.Equal(2, pairing.PairCalls);
    }

    [Fact]
    public async Task PairCancellation_ReservesTargetAcrossProvidersAndFingerprintChangeThroughReadbackAndNativeCompletion()
    {
        const string targetId = "cross-provider-bt-device";
        const string targetAddress = "223344556677";
        const string changedTargetAddress = "334455667788";
        var targetFingerprint = WindowsBluetoothProvider.DeviceFingerprint(targetId, targetAddress);
        var changedTargetFingerprint = WindowsBluetoothProvider.DeviceFingerprint(targetId, changedTargetAddress);
        var current = Snapshot(Device(targetId, targetAddress, paired: false));
        var readbackEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseReadback = new ManualResetEventSlim();
        var reads = 0;
        var pendingNative = new TaskCompletionSource<DevicePairingResultStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstPairing = new FakePairingDevice(targetId, targetAddress, pairHandler: () => pendingNative.Task);
        var firstProvider = CreateProvider(
            token =>
            {
                if (Interlocked.Increment(ref reads) == 1)
                {
                    return Volatile.Read(ref current);
                }

                readbackEntered.TrySetResult(true);
                releaseReadback.Wait(token);
                return Volatile.Read(ref current);
            },
            new FakePairingAccess(firstPairing));
        var secondPairing = new FakePairingDevice(
            targetId,
            changedTargetAddress,
            unpairHandler: () =>
            {
                Volatile.Write(ref current, Snapshot(Device(targetId, changedTargetAddress, paired: false)));
                return Task.FromResult(DeviceUnpairingResultStatus.Unpaired);
            });
        var secondProvider = CreateProvider(
            () => Volatile.Read(ref current),
            new FakePairingAccess(secondPairing));
        using var cancellation = new CancellationTokenSource();

        try
        {
            var firstOperation = firstProvider.PairAsync(targetId, targetFingerprint, confirmed: true, cancellation.Token);
            await WaitUntilAsync(() => firstPairing.PairCalls == 1);
            cancellation.Cancel();
            await readbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // The provider now reports the same stable ID with a changed fingerprint.
            // That must not create a second reservation while the original native call is pending.
            Volatile.Write(ref current, Snapshot(Device(targetId, changedTargetAddress, paired: false)));

            var blockedDuringReadback = await WithTimeoutAsync(
                secondProvider.RemoveAsync(targetId, changedTargetFingerprint, confirmed: true, CancellationToken.None));
            Assert.Equal(OperationOutcome.Rejected, blockedDuringReadback.Outcome);
            Assert.Equal("ErrOperationPending", blockedDuringReadback.MessageCode);
            Assert.Equal(0, secondPairing.UnpairCalls);

            pendingNative.SetResult(DevicePairingResultStatus.Paired);
            await WaitUntilAsync(() => !firstProvider.IsTargetNativePending(targetId));
            Assert.True(firstProvider.IsTargetPending(targetId));
            var blockedUntilReadbackCompletes = await WithTimeoutAsync(
                secondProvider.RemoveAsync(targetId, changedTargetFingerprint, confirmed: true, CancellationToken.None));
            Assert.Equal(OperationOutcome.Rejected, blockedUntilReadbackCompletes.Outcome);
            Assert.Equal(0, secondPairing.UnpairCalls);

            releaseReadback.Set();
            var firstResult = await WithTimeoutAsync(firstOperation);
            Assert.Equal(OperationOutcome.ReadbackFailed, firstResult.Outcome);
            Assert.True(firstResult.SystemMayHaveChanged);
            await WaitUntilAsync(() => !secondProvider.IsTargetPending(targetId));

            Volatile.Write(ref current, Snapshot(Device(targetId, changedTargetAddress, paired: true)));
            var secondResult = await WithTimeoutAsync(
                secondProvider.RemoveAsync(targetId, changedTargetFingerprint, confirmed: true, CancellationToken.None));
            Assert.Equal(OperationOutcome.Confirmed, secondResult.Outcome);
            Assert.Equal(1, secondPairing.UnpairCalls);
        }
        finally
        {
            releaseReadback.Set();
        }
    }

    [Fact]
    public async Task Pair_CancellationAfterDispatch_RemainsUnverifiedWhileNativeTaskIsPendingEvenWhenReadbackIsPaired()
    {
        var current = Snapshot(Device(DeviceId, DeviceAddress, paired: false));
        var reads = 0;
        var pending = new TaskCompletionSource<DevicePairingResultStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pairing = new FakePairingDevice(DeviceId, DeviceAddress, pairHandler: () => pending.Task);
        var provider = CreateProvider(
            () =>
            {
                Interlocked.Increment(ref reads);
                return Volatile.Read(ref current);
            },
            new FakePairingAccess(pairing));
        using var source = new CancellationTokenSource();

        var operation = provider.PairAsync(DeviceId, ExpectedFingerprint, confirmed: true, source.Token);
        await WaitUntilAsync(() => pairing.PairCalls == 1);

        Volatile.Write(ref current, Snapshot(Device(DeviceId, DeviceAddress, paired: true)));
        source.Cancel();
        var result = await WithTimeoutAsync(operation);

        Assert.Equal(OperationOutcome.ReadbackFailed, result.Outcome);
        Assert.Equal("ErrReadbackUnverified", result.MessageCode);
        Assert.Equal("True", result.ReadbackSummary);
        Assert.Equal("write_cancelled_uncertain", result.Detail);
        Assert.True(result.SystemMayHaveChanged);
        Assert.False(result.IsConfirmed);
        Assert.Equal(2, Volatile.Read(ref reads));
        Assert.True(provider.IsTargetPending(DeviceId));

        pending.SetResult(DevicePairingResultStatus.Paired);
        await WaitUntilAsync(() => !provider.IsTargetPending(DeviceId));
    }

    [Fact]
    public async Task Pair_PendingTarget_RejectsSameTargetWithoutHangingAndAllowsOtherTarget()
    {
        const string otherDeviceId = "bt-device-b";
        const string otherAddress = "112233445566";
        var otherFingerprint = WindowsBluetoothProvider.DeviceFingerprint(otherDeviceId, otherAddress);
        var pendingFirst = new TaskCompletionSource<DevicePairingResultStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstPaired = 0;
        var secondPaired = 0;
        var first = new FakePairingDevice(DeviceId, DeviceAddress, pairHandler: () => pendingFirst.Task);
        var second = new FakePairingDevice(
            otherDeviceId,
            otherAddress,
            pairHandler: () =>
            {
                Volatile.Write(ref secondPaired, 1);
                return Task.FromResult(DevicePairingResultStatus.Paired);
            });
        var provider = CreateProvider(
            () => TestSnapshots.Bluetooth(
                devices:
                [
                    Device(DeviceId, DeviceAddress, paired: Volatile.Read(ref firstPaired) == 1),
                    Device(otherDeviceId, otherAddress, paired: Volatile.Read(ref secondPaired) == 1),
                ]),
            new FakePairingAccess(first, second));

        var pendingOperation = provider.PairAsync(DeviceId, ExpectedFingerprint, confirmed: true, CancellationToken.None);
        await WaitUntilAsync(() => first.PairCalls == 1);
        Assert.True(provider.IsTargetPending(DeviceId));

        var blocked = await WithTimeoutAsync(provider.PairAsync(DeviceId, ExpectedFingerprint, confirmed: true, CancellationToken.None));
        Assert.Equal(OperationOutcome.Rejected, blocked.Outcome);
        Assert.Equal("ErrOperationPending", blocked.MessageCode);
        Assert.False(blocked.SystemMayHaveChanged);
        Assert.Equal(1, first.PairCalls);

        var other = await WithTimeoutAsync(provider.PairAsync(otherDeviceId, otherFingerprint, confirmed: true, CancellationToken.None));
        Assert.Equal(OperationOutcome.Confirmed, other.Outcome);
        Assert.True(other.SystemMayHaveChanged);
        Assert.Equal(1, second.PairCalls);
        Assert.True(provider.IsTargetPending(DeviceId));

        Volatile.Write(ref firstPaired, 1);
        pendingFirst.SetResult(DevicePairingResultStatus.Paired);
        var completed = await WithTimeoutAsync(pendingOperation);
        Assert.Equal(OperationOutcome.Confirmed, completed.Outcome);
        await WaitUntilAsync(() => !provider.IsTargetPending(DeviceId));
    }

    [Fact]
    public async Task Pair_PreWriteResolutionFailures_AreDefiniteWithoutNativeCallOrReadback()
    {
        var current = Snapshot(Device(DeviceId, DeviceAddress, paired: false));

        async Task<OperationResult> RunAsync(Func<Task<IWindowsBluetoothPairingDevice?>> resolver)
        {
            var reads = 0;
            var pairing = new FakePairingDevice(DeviceId, DeviceAddress);
            var access = new FakePairingAccess((_, _) => resolver());
            var provider = CreateProvider(
                () =>
                {
                    Interlocked.Increment(ref reads);
                    return Volatile.Read(ref current);
                },
                access);
            var result = await WithTimeoutAsync(provider.PairAsync(DeviceId, ExpectedFingerprint, confirmed: true, CancellationToken.None));

            Assert.Equal(1, access.ResolveCalls);
            Assert.Equal(0, pairing.PairCalls);
            Assert.Equal(1, Volatile.Read(ref reads));
            Assert.False(result.SystemMayHaveChanged);
            Assert.False(provider.IsTargetPending(DeviceId));
            return result;
        }

        var api = await RunAsync(() => Task.FromException<IWindowsBluetoothPairingDevice?>(new InvalidOperationException("simulated resolution failure")));
        Assert.Equal(OperationOutcome.Failed, api.Outcome);
        Assert.Equal("ErrApiFailure", api.MessageCode);

        var denied = await RunAsync(() => Task.FromException<IWindowsBluetoothPairingDevice?>(new UnauthorizedAccessException("simulated denial")));
        Assert.Equal(OperationOutcome.Failed, denied.Outcome);
        Assert.Equal("ErrAccessDenied", denied.MessageCode);

        var comDenied = await RunAsync(() => Task.FromException<IWindowsBluetoothPairingDevice?>(
            new COMException("simulated denial", unchecked((int)0x80070005))));
        Assert.Equal(OperationOutcome.Failed, comDenied.Outcome);
        Assert.Equal("ErrAccessDenied", comDenied.MessageCode);

        var missing = await RunAsync(() => Task.FromResult<IWindowsBluetoothPairingDevice?>(null));
        Assert.Equal(OperationOutcome.StaleIdentity, missing.Outcome);
        Assert.Equal("ErrIdentityMismatch", missing.MessageCode);

        var wrongIdentity = await RunAsync(() => Task.FromResult<IWindowsBluetoothPairingDevice?>(
            new FakePairingDevice(DeviceId, "001122334455")));
        Assert.Equal(OperationOutcome.StaleIdentity, wrongIdentity.Outcome);
        Assert.Equal("ErrIdentityMismatch", wrongIdentity.MessageCode);
    }

    [Fact]
    public async Task Pair_AmbiguityOrMissingFingerprint_FailsClosedBeforeNativeResolution()
    {
        var device = Device(DeviceId, DeviceAddress, paired: false);

        async Task<OperationResult> RunAsync(BluetoothSnapshot snapshot, string? expectedFingerprint)
        {
            var reads = 0;
            var pairing = new FakePairingDevice(DeviceId, DeviceAddress);
            var access = new FakePairingAccess(pairing);
            var provider = CreateProvider(
                () =>
                {
                    Interlocked.Increment(ref reads);
                    return snapshot;
                },
                access);
            var result = await WithTimeoutAsync(provider.PairAsync(DeviceId, expectedFingerprint, confirmed: true, CancellationToken.None));

            Assert.Equal(0, access.ResolveCalls);
            Assert.Equal(0, pairing.PairCalls);
            Assert.Equal(1, Volatile.Read(ref reads));
            Assert.False(result.SystemMayHaveChanged);
            Assert.False(provider.IsTargetPending(DeviceId));
            return result;
        }

        var ambiguous = await RunAsync(
            Snapshot(device, device with { Identity = new DeviceIdentity("bluetooth-device", DeviceId), DisplayName = "Duplicate" }),
            ExpectedFingerprint);
        Assert.Equal(OperationOutcome.Rejected, ambiguous.Outcome);
        Assert.Equal("ErrAmbiguousIdentity", ambiguous.MessageCode);

        var missingSnapshotFingerprint = await RunAsync(Snapshot(device with { IdentityFingerprint = null }), ExpectedFingerprint);
        Assert.Equal(OperationOutcome.StaleIdentity, missingSnapshotFingerprint.Outcome);
        Assert.Equal("ErrIdentityMismatch", missingSnapshotFingerprint.MessageCode);

        var changedFingerprint = await RunAsync(
            Snapshot(device with { IdentityFingerprint = WindowsBluetoothProvider.DeviceFingerprint(DeviceId, "001122334455") }),
            ExpectedFingerprint);
        Assert.Equal(OperationOutcome.StaleIdentity, changedFingerprint.Outcome);
        Assert.Equal("ErrIdentityMismatch", changedFingerprint.MessageCode);

        var missingExpectedFingerprint = await RunAsync(Snapshot(device), null);
        Assert.Equal(OperationOutcome.StaleIdentity, missingExpectedFingerprint.Outcome);
        Assert.Equal("ErrIdentityMismatch", missingExpectedFingerprint.MessageCode);
    }

    [Fact]
    public async Task PairAndRemove_NativeDenialStatus_IsRejectedWithoutReadbackOrMayHaveChanged()
    {
        var pairReads = 0;
        var pairAccess = new FakePairingAccess(new FakePairingDevice(
            DeviceId,
            DeviceAddress,
            pairHandler: () => Task.FromResult(DevicePairingResultStatus.AccessDenied)));
        var pairProvider = CreateProvider(
            () =>
            {
                Interlocked.Increment(ref pairReads);
                return Snapshot(Device(DeviceId, DeviceAddress, paired: false));
            },
            pairAccess);

        var pairResult = await WithTimeoutAsync(pairProvider.PairAsync(DeviceId, ExpectedFingerprint, confirmed: true, CancellationToken.None));

        Assert.Equal(OperationOutcome.Rejected, pairResult.Outcome);
        Assert.Equal("ErrAccessDenied", pairResult.MessageCode);
        Assert.False(pairResult.SystemMayHaveChanged);
        Assert.Equal(1, Volatile.Read(ref pairReads));
        Assert.False(pairProvider.IsTargetPending(DeviceId));

        var removeReads = 0;
        var removeAccess = new FakePairingAccess(new FakePairingDevice(
            DeviceId,
            DeviceAddress,
            unpairHandler: () => Task.FromResult(DeviceUnpairingResultStatus.AccessDenied)));
        var removeProvider = CreateProvider(
            () =>
            {
                Interlocked.Increment(ref removeReads);
                return Snapshot(Device(DeviceId, DeviceAddress, paired: true));
            },
            removeAccess);

        var removeResult = await WithTimeoutAsync(removeProvider.RemoveAsync(DeviceId, ExpectedFingerprint, confirmed: true, CancellationToken.None));

        Assert.Equal(OperationOutcome.Rejected, removeResult.Outcome);
        Assert.Equal("ErrAccessDenied", removeResult.MessageCode);
        Assert.False(removeResult.SystemMayHaveChanged);
        Assert.Equal(1, Volatile.Read(ref removeReads));
        Assert.False(removeProvider.IsTargetPending(DeviceId));
    }

    [Fact]
    public async Task Pair_PostDispatchAccessDeniedException_RemainsUncertainAndUnconfirmed()
    {
        var current = Snapshot(Device(DeviceId, DeviceAddress, paired: false));
        var reads = 0;
        var pairing = new FakePairingDevice(
            DeviceId,
            DeviceAddress,
            pairHandler: () => Task.FromException<DevicePairingResultStatus>(new UnauthorizedAccessException("simulated denial")));
        var provider = CreateProvider(
            () =>
            {
                Interlocked.Increment(ref reads);
                return Volatile.Read(ref current);
            },
            new FakePairingAccess(pairing));

        var result = await WithTimeoutAsync(provider.PairAsync(DeviceId, ExpectedFingerprint, confirmed: true, CancellationToken.None));

        Assert.Equal(OperationOutcome.ReadbackFailed, result.Outcome);
        Assert.Equal("ErrReadbackMismatch", result.MessageCode);
        Assert.Equal("write_failed_uncertain", result.Detail);
        Assert.True(result.SystemMayHaveChanged);
        Assert.False(result.IsConfirmed);
        Assert.Equal(1, pairing.PairCalls);
        Assert.Equal(2, Volatile.Read(ref reads));
    }

    [Fact]
    public async Task PairAndRemove_WithoutConfirmation_ReturnConfirmationRequiredBeforeReadOrNativeCall()
    {
        var reads = 0;
        var pairing = new FakePairingDevice(DeviceId, DeviceAddress);
        var access = new FakePairingAccess(pairing);
        var provider = CreateProvider(
            () =>
            {
                Interlocked.Increment(ref reads);
                return Snapshot(Device(DeviceId, DeviceAddress, paired: true));
            },
            access);

        var pair = await WithTimeoutAsync(provider.PairAsync(DeviceId, ExpectedFingerprint, confirmed: false, CancellationToken.None));
        var remove = await WithTimeoutAsync(provider.RemoveAsync(DeviceId, ExpectedFingerprint, confirmed: false, CancellationToken.None));

        Assert.Equal(OperationOutcome.ConfirmationRequired, pair.Outcome);
        Assert.Equal("ErrConfirmationRequired", pair.MessageCode);
        Assert.Equal(OperationOutcome.ConfirmationRequired, remove.Outcome);
        Assert.Equal("ErrConfirmationRequired", remove.MessageCode);
        Assert.False(pair.SystemMayHaveChanged);
        Assert.False(remove.SystemMayHaveChanged);
        Assert.Equal(0, Volatile.Read(ref reads));
        Assert.Equal(0, access.ResolveCalls);
        Assert.Equal(0, pairing.PairCalls);
        Assert.Equal(0, pairing.UnpairCalls);
    }

    [Fact]
    public void PendingRejection_IsLocalizedAndDoesNotRequestRefresh()
    {
        var result = new OperationResult(
            OperationOutcome.Rejected,
            "ActionBluetoothPair",
            DeviceId,
            TestSnapshots.MeasuredAt,
            "ErrOperationPending");

        Assert.True(DeviceCenterLocalization.HasKey("ErrOperationPending"));
        Assert.False(DeviceCenterViewLogic.RequiresRefreshAfterOperation(result));
        foreach (var language in DeviceCenterLocalization.Languages)
        {
            var localized = DeviceCenterLocalization.Text(CultureInfo.GetCultureInfo(language.Code), "ErrOperationPending");
            Assert.False(string.IsNullOrWhiteSpace(localized));
            Assert.NotEqual("ErrOperationPending", localized);
        }

        var english = new DeviceCenterLocalization("en");
        var described = DeviceCenterViewLogic.DescribeOperationResult(english, result);
        Assert.Contains(
            DeviceCenterLocalization.Text(CultureInfo.GetCultureInfo("en"), "ErrOperationPending"),
            described,
            StringComparison.Ordinal);
    }

    private static WindowsBluetoothProvider CreateProvider(Func<BluetoothSnapshot> snapshotReader, FakePairingAccess pairingAccess) =>
        new(
            launcher: null,
            clock: new FixedTimeProvider(TestSnapshots.MeasuredAt),
            uiDispatcher: InlineUiDispatcher.Instance,
            radioEnumerator: new EmptyRadioEnumerator(),
            radioAccess: new UnusedRadioAccess(),
            snapshotReader: _ => snapshotReader(),
            pairingAccess: pairingAccess);

    private static WindowsBluetoothProvider CreateProvider(Func<CancellationToken, BluetoothSnapshot> snapshotReader, FakePairingAccess pairingAccess) =>
        new(
            launcher: null,
            clock: new FixedTimeProvider(TestSnapshots.MeasuredAt),
            uiDispatcher: InlineUiDispatcher.Instance,
            radioEnumerator: new EmptyRadioEnumerator(),
            radioAccess: new UnusedRadioAccess(),
            snapshotReader: snapshotReader,
            pairingAccess: pairingAccess);

    private static BluetoothDeviceRecord Device(string id, string address, bool paired) =>
        TestSnapshots.BluetoothDevice(
            id,
            state: paired ? BluetoothConnectionState.Paired : BluetoothConnectionState.Disconnected,
            paired: paired,
            connected: false) with
        {
            Address = address,
            IdentityFingerprint = WindowsBluetoothProvider.DeviceFingerprint(id, address),
        };

    private static BluetoothSnapshot Snapshot(params BluetoothDeviceRecord[] devices) =>
        TestSnapshots.Bluetooth(devices: devices);

    private static async Task<T> WithTimeoutAsync<T>(Task<T> task) =>
        await task.WaitAsync(TimeSpan.FromSeconds(5));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("Condition was not reached in time.");
            }

            await Task.Delay(5);
        }
    }

    private sealed class EmptyRadioEnumerator : IWindowsRadioEnumerator
    {
        public Task<IReadOnlyList<IWindowsRadioDevice>> FindRadiosAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IWindowsRadioDevice>>([]);
    }

    private sealed class UnusedRadioAccess : IWindowsRadioAccess
    {
        public Task<RadioAccessStatus> RequestAccessAsync(CancellationToken cancellationToken) =>
            Task.FromResult(RadioAccessStatus.Allowed);
    }

    private sealed class FakePairingAccess : IWindowsBluetoothPairingAccess
    {
        private readonly Dictionary<string, FakePairingDevice> devices = new(StringComparer.Ordinal);
        private readonly Func<string, CancellationToken, Task<IWindowsBluetoothPairingDevice?>>? resolver;
        private int resolveCalls;

        public FakePairingAccess(params FakePairingDevice[] targets)
        {
            foreach (var target in targets)
            {
                devices[target.Id] = target;
            }
        }

        public FakePairingAccess(Func<string, CancellationToken, Task<IWindowsBluetoothPairingDevice?>> resolver) =>
            this.resolver = resolver;

        public int ResolveCalls => Volatile.Read(ref resolveCalls);

        public Task<IWindowsBluetoothPairingDevice?> ResolveDeviceAsync(string deviceId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref resolveCalls);
            if (resolver is not null)
            {
                return resolver(deviceId, cancellationToken);
            }

            return Task.FromResult<IWindowsBluetoothPairingDevice?>(devices.GetValueOrDefault(deviceId));
        }
    }

    private sealed class FakePairingDevice : IWindowsBluetoothPairingDevice
    {
        private readonly Func<Task<DevicePairingResultStatus>> pairHandler;
        private readonly Func<Task<DeviceUnpairingResultStatus>> unpairHandler;
        private int pairCalls;
        private int unpairCalls;

        public FakePairingDevice(
            string id,
            string? address,
            Func<Task<DevicePairingResultStatus>>? pairHandler = null,
            Func<Task<DeviceUnpairingResultStatus>>? unpairHandler = null)
        {
            Id = id;
            Address = address;
            this.pairHandler = pairHandler ?? (() => Task.FromResult(DevicePairingResultStatus.Paired));
            this.unpairHandler = unpairHandler ?? (() => Task.FromResult(DeviceUnpairingResultStatus.Unpaired));
        }

        public string Id { get; }

        public string? Address { get; }

        public int PairCalls => Volatile.Read(ref pairCalls);

        public int UnpairCalls => Volatile.Read(ref unpairCalls);

        public Task<DevicePairingResultStatus> PairAsync()
        {
            Interlocked.Increment(ref pairCalls);
            return pairHandler();
        }

        public Task<DeviceUnpairingResultStatus> UnpairAsync()
        {
            Interlocked.Increment(ref unpairCalls);
            return unpairHandler();
        }
    }
}
