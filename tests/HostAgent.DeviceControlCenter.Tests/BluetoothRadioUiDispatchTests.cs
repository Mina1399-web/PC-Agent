using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Providers;
using HostAgent.DeviceControlCenter.Providers.Live;
using HostAgent.DeviceControlCenter.Services;
using Windows.Devices.Radios;
using Xunit;

namespace HostAgent.DeviceControlCenter.Tests;

public sealed class BluetoothRadioUiDispatchTests
{
    private const string AdapterInformationId = "RADIO\\BT-01";
    private static readonly string AdapterStableId = WindowsBluetoothProvider.AdapterStableId(AdapterInformationId);
    private static readonly string AdapterFingerprint = WindowsBluetoothProvider.AdapterFingerprint(AdapterInformationId, "Bluetooth");

    [Fact]
    public async Task RadioAccess_IsRequestedAsynchronouslyThroughUiDispatcher_AndDeniedDoesNotChangeRadio()
    {
        var before = TestSnapshots.Bluetooth(adapters: [Adapter(BluetoothRadioState.On)]);
        var reads = 0;
        var radio = new FakeRadio(AdapterInformationId, "Bluetooth");
        var dispatcher = new FakeUiDispatcher();
        var access = new FakeRadioAccess(dispatcher);
        var provider = CreateProvider(
            () =>
            {
                reads++;
                return before;
            },
            dispatcher,
            [radio],
            access);

        var operation = provider.SetRadioAsync(
            AdapterStableId,
            AdapterFingerprint,
            enabled: false,
            confirmed: true,
            CancellationToken.None);

        await WaitUntilAsync(() => access.RequestStarted);

        Assert.False(operation.IsCompleted);
        Assert.Equal(1, dispatcher.Calls);
        Assert.True(access.ExecutedInDispatcherContext);
        Assert.Equal(0, radio.SetStateCalls);
        Assert.Equal(1, reads);

        access.Complete(RadioAccessStatus.DeniedByUser);
        var result = await operation;

        Assert.Equal(OperationOutcome.Rejected, result.Outcome);
        Assert.Equal("ErrAccessDenied", result.MessageCode);
        Assert.False(result.SystemMayHaveChanged);
        Assert.Equal(0, radio.SetStateCalls);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task RadioWrite_AllowedAccess_SetsStateAndConfirmsByReadback()
    {
        var before = TestSnapshots.Bluetooth(adapters: [Adapter(BluetoothRadioState.On)]);
        var after = TestSnapshots.Bluetooth(adapters: [Adapter(BluetoothRadioState.Off)]);
        var reads = 0;
        var radio = new FakeRadio(AdapterInformationId, "Bluetooth");
        var dispatcher = new FakeUiDispatcher();
        var access = new FakeRadioAccess(dispatcher, RadioAccessStatus.Allowed);
        var provider = CreateProvider(
            () =>
            {
                reads++;
                return reads == 1 ? before : after;
            },
            dispatcher,
            [radio],
            access);

        var result = await provider.SetRadioAsync(
            AdapterStableId,
            AdapterFingerprint,
            enabled: false,
            confirmed: true,
            CancellationToken.None);

        Assert.Equal(OperationOutcome.Confirmed, result.Outcome);
        Assert.Equal("Off", result.ReadbackSummary);
        Assert.True(result.SystemMayHaveChanged);
        Assert.Equal(1, dispatcher.Calls);
        Assert.True(access.ExecutedInDispatcherContext);
        Assert.Equal(1, access.RequestCount);
        Assert.Equal(1, radio.SetStateCalls);
        Assert.Equal(RadioState.Off, radio.LastState);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task RadioWrite_RequiresConfirmationAndVerifiedIdentity_BeforeRequestingAccess()
    {
        var before = TestSnapshots.Bluetooth(adapters: [Adapter(BluetoothRadioState.On)]);
        var radio = new FakeRadio(AdapterInformationId, "Bluetooth");
        var dispatcher = new FakeUiDispatcher();
        var access = new FakeRadioAccess(dispatcher, RadioAccessStatus.Allowed);
        var provider = CreateProvider(() => before, dispatcher, [radio], access);

        var unconfirmed = await provider.SetRadioAsync(
            AdapterStableId,
            AdapterFingerprint,
            enabled: false,
            confirmed: false,
            CancellationToken.None);
        var wrongIdentity = await provider.SetRadioAsync(
            AdapterStableId,
            "different-fingerprint",
            enabled: false,
            confirmed: true,
            CancellationToken.None);

        Assert.Equal(OperationOutcome.ConfirmationRequired, unconfirmed.Outcome);
        Assert.Equal(OperationOutcome.StaleIdentity, wrongIdentity.Outcome);
        Assert.Equal(0, dispatcher.Calls);
        Assert.Equal(0, access.RequestCount);
        Assert.Equal(0, radio.SetStateCalls);
    }

    [Fact]
    public async Task RadioWrite_AmbiguousAdapterEnumeration_IsRejectedBeforeAccess()
    {
        var before = TestSnapshots.Bluetooth(adapters: [Adapter(BluetoothRadioState.On)]);
        var first = new FakeRadio(AdapterInformationId, "Bluetooth");
        var second = new FakeRadio(AdapterInformationId, "Bluetooth");
        var dispatcher = new FakeUiDispatcher();
        var access = new FakeRadioAccess(dispatcher, RadioAccessStatus.Allowed);
        var provider = CreateProvider(() => before, dispatcher, [first, second], access);

        var result = await provider.SetRadioAsync(
            AdapterStableId,
            AdapterFingerprint,
            enabled: false,
            confirmed: true,
            CancellationToken.None);

        Assert.Equal(OperationOutcome.Rejected, result.Outcome);
        Assert.Equal("ErrAmbiguousIdentity", result.MessageCode);
        Assert.False(result.SystemMayHaveChanged);
        Assert.Equal(0, dispatcher.Calls);
        Assert.Equal(0, access.RequestCount);
        Assert.Equal(0, first.SetStateCalls);
        Assert.Equal(0, second.SetStateCalls);
    }

    [Fact]
    public async Task RadioWrite_CancellationBeforeSetState_ReturnsCancelledWithoutChangingRadio()
    {
        var before = TestSnapshots.Bluetooth(adapters: [Adapter(BluetoothRadioState.On)]);
        var reads = 0;
        var radio = new FakeRadio(AdapterInformationId, "Bluetooth");
        var dispatcher = new FakeUiDispatcher();
        var access = new FakeRadioAccess(dispatcher, cancel: true);
        var provider = CreateProvider(
            () =>
            {
                reads++;
                return before;
            },
            dispatcher,
            [radio],
            access);
        using var source = new CancellationTokenSource();

        var result = await provider.SetRadioAsync(
            AdapterStableId,
            AdapterFingerprint,
            enabled: false,
            confirmed: true,
            source.Token);

        Assert.Equal(OperationOutcome.Cancelled, result.Outcome);
        Assert.False(result.SystemMayHaveChanged);
        Assert.Equal(0, radio.SetStateCalls);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task RadioWrite_ExceptionAfterSetStateAttempt_RemainsUncertain()
    {
        var before = TestSnapshots.Bluetooth(adapters: [Adapter(BluetoothRadioState.On)]);
        var radio = new FakeRadio(
            AdapterInformationId,
            "Bluetooth",
            new OperationCanceledException("Simulated interruption after radio write."));
        var dispatcher = new FakeUiDispatcher();
        var access = new FakeRadioAccess(dispatcher, RadioAccessStatus.Allowed);
        var provider = CreateProvider(() => before, dispatcher, [radio], access);

        var result = await provider.SetRadioAsync(
            AdapterStableId,
            AdapterFingerprint,
            enabled: false,
            confirmed: true,
            CancellationToken.None);

        Assert.Equal(OperationOutcome.Cancelled, result.Outcome);
        Assert.True(result.SystemMayHaveChanged);
        Assert.Equal(1, radio.SetStateCalls);
    }

    private static WindowsBluetoothProvider CreateProvider(
        Func<BluetoothSnapshot> snapshotReader,
        FakeUiDispatcher dispatcher,
        IReadOnlyList<IWindowsRadioDevice> radios,
        IWindowsRadioAccess access) =>
        new(
            launcher: null,
            clock: new FixedTimeProvider(TestSnapshots.MeasuredAt),
            uiDispatcher: dispatcher,
            radioEnumerator: new FakeRadioEnumerator(radios),
            radioAccess: access,
            snapshotReader: _ => snapshotReader());

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("Condition was not reached in time.");
            }

            await Task.Delay(5);
        }
    }

    private static BluetoothAdapterRecord Adapter(BluetoothRadioState state) => new()
    {
        Identity = new DeviceIdentity("bluetooth-adapter", AdapterStableId),
        IdentityFingerprint = AdapterFingerprint,
        DisplayName = "Bluetooth",
        Address = string.Empty,
        RadioState = state,
        IsPresent = true,
        Status = state == BluetoothRadioState.On ? DeviceStatus.Available : DeviceStatus.Partial,
        MeasuredAt = TestSnapshots.MeasuredAt,
        Source = "test",
    };

    private sealed class FakeRadioEnumerator(IReadOnlyList<IWindowsRadioDevice> radios) : IWindowsRadioEnumerator
    {
        public Task<IReadOnlyList<IWindowsRadioDevice>> FindRadiosAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(radios);
        }
    }

    private sealed class FakeRadio(string informationId, string name, Exception? setException = null) : IWindowsRadioDevice
    {
        public string InformationId { get; } = informationId;

        public string? Name { get; } = name;

        public RadioKind Kind => RadioKind.Bluetooth;

        public int SetStateCalls { get; private set; }

        public RadioState? LastState { get; private set; }

        public Task<RadioAccessStatus> SetStateAsync(RadioState state, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SetStateCalls++;
            LastState = state;
            return setException is null
                ? Task.FromResult(RadioAccessStatus.Allowed)
                : Task.FromException<RadioAccessStatus>(setException);
        }
    }

    private sealed class FakeUiDispatcher : IUiDispatcher
    {
        public int Calls { get; private set; }

        public bool IsExecuting { get; private set; }

        public async Task<T> InvokeAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
        {
            Calls++;
            cancellationToken.ThrowIfCancellationRequested();
            IsExecuting = true;
            try
            {
                await Task.Yield();
                return await operation().ConfigureAwait(false);
            }
            finally
            {
                IsExecuting = false;
            }
        }
    }

    private sealed class FakeRadioAccess : IWindowsRadioAccess
    {
        private readonly FakeUiDispatcher dispatcher;
        private readonly TaskCompletionSource<RadioAccessStatus>? pending;
        private readonly RadioAccessStatus? immediateStatus;
        private readonly bool cancelImmediately;

        public FakeRadioAccess(FakeUiDispatcher dispatcher)
        {
            this.dispatcher = dispatcher;
            pending = new TaskCompletionSource<RadioAccessStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public FakeRadioAccess(FakeUiDispatcher dispatcher, RadioAccessStatus status)
        {
            this.dispatcher = dispatcher;
            immediateStatus = status;
        }

        public FakeRadioAccess(FakeUiDispatcher dispatcher, bool cancel)
        {
            this.dispatcher = dispatcher;
            cancelImmediately = cancel;
        }

        public int RequestCount { get; private set; }

        public bool RequestStarted { get; private set; }

        public bool ExecutedInDispatcherContext { get; private set; }

        public Task<RadioAccessStatus> RequestAccessAsync(CancellationToken cancellationToken)
        {
            RequestCount++;
            RequestStarted = true;
            ExecutedInDispatcherContext = dispatcher.IsExecuting;
            if (pending is not null)
            {
                return pending.Task.WaitAsync(cancellationToken);
            }

            if (cancelImmediately)
            {
                return Task.FromException<RadioAccessStatus>(new OperationCanceledException(cancellationToken));
            }

            return Task.FromResult(immediateStatus ?? RadioAccessStatus.Unspecified);
        }

        public void Complete(RadioAccessStatus status) => pending?.TrySetResult(status);
    }
}
