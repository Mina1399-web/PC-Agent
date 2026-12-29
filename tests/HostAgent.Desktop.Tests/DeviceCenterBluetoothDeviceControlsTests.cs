using System;
using System.Threading;
using System.Threading.Tasks;
using HostAgent.DeviceControlCenter.Models;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class DeviceCenterBluetoothDeviceControlsTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private const string Id = "bt-id-synthetic";
    private const string Address = "AABBCCDDEEFF";
    private const string Fingerprint = Id + "|" + Address;

    [Theory]
    [InlineData(0, false, false, 2)] // Pair confirmed by readback
    [InlineData(1, true, false, 2)] // Remove confirmed by readback
    [InlineData(2, true, false, 1)] // Connect only opens Settings
    [InlineData(3, true, true, 1)] // Disconnect only opens Settings
    public async Task ConfirmedTargetDispatchesExactlyOnceWithExpectedFingerprint(int actionValue, bool paired, bool connected, int statusValue)
    {
        var action = (BluetoothDeviceAction)actionValue;
        var f = new Fake { Snapshot = Snapshot(Device(paired, connected)) };
        var adapter = f.Create();
        var intent = Assert.IsType<BluetoothDeviceIntent>(await adapter.CaptureIntentAsync(action, Id, default));
        Assert.Equal(action, f.ConfirmedAction);
        Assert.Equal("Synthetic headphones", f.ConfirmedPresentation!.DisplayName);
        Assert.Equal(paired, f.ConfirmedPresentation.IsPaired);
        Assert.Equal(connected, f.ConfirmedPresentation.IsConnected);
        Assert.DoesNotContain(Address, f.ConfirmedPresentation.ToString());
        Assert.DoesNotContain(Fingerprint, f.ConfirmedPresentation.ToString());
        Assert.DoesNotContain(Id, f.ConfirmedPresentation.ToString());
        Assert.Equal(0, f.Calls);
        Assert.Null(await adapter.CaptureIntentAsync(action, Id, default));

        var result = await adapter.ExecuteAsync(intent, default);
        Assert.Equal((BluetoothDeviceOperationStatus)statusValue, result.Status);
        Assert.Equal(action, f.DispatchedAction);
        Assert.Equal(Id, f.DispatchedId);
        Assert.Equal(Fingerprint, f.DispatchedFingerprint);
        Assert.True(f.DispatchedConfirmed);
        Assert.Equal(2, f.Reads);
        Assert.Equal(1, f.Calls);
        Assert.Equal(BluetoothDeviceOperationStatus.NoChange, (await adapter.ExecuteAsync(intent, default)).Status);
        Assert.Equal(1, f.Calls);
    }

    [Theory]
    [InlineData(0)] // null
    [InlineData(1)] // incomplete devices
    [InlineData(2)] // incomplete adapters
    [InlineData(3)] // stale snapshot
    [InlineData(4)] // future snapshot
    [InlineData(5)] // stale device
    [InlineData(6)] // future device
    [InlineData(7)] // unknown state
    [InlineData(8)] // contradictory paired state
    [InlineData(9)] // duplicate stable ID
    [InlineData(10)] // duplicate fingerprint
    [InlineData(11)] // missing fingerprint
    [InlineData(12)] // wrong kind
    [InlineData(13)] // wrong ID
    [InlineData(14)] // unavailable record
    [InlineData(15)] // blocking issue
    [InlineData(16)] // empty source
    public async Task InvalidSnapshotBlocksBothCaptureAndDispatch(int invalidCase)
    {
        var invalid = InvalidSnapshot(invalidCase);
        var f = new Fake { Snapshot = invalid };
        var adapter = f.Create();
        Assert.Null(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
        Assert.Equal(0, f.Confirmations);
        Assert.Equal(0, f.Calls);

        f.Snapshot = Snapshot(Device());
        var intent = Assert.IsType<BluetoothDeviceIntent>(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
        f.Snapshot = invalid;
        Assert.Equal(BluetoothDeviceOperationStatus.NoChange, (await adapter.ExecuteAsync(intent, default)).Status);
        f.Snapshot = Snapshot(Device());
        Assert.Equal(BluetoothDeviceOperationStatus.NoChange, (await adapter.ExecuteAsync(intent, default)).Status);
        Assert.Equal(0, f.Calls);
    }

    [Theory]
    [InlineData(0, true, false)]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(2, true, true)]
    [InlineData(3, true, false)]
    [InlineData(99, false, false)]
    public async Task IneligibleOrUnknownActionNeverPrompts(int actionValue, bool paired, bool connected)
    {
        var f = new Fake { Snapshot = Snapshot(Device(paired, connected)) };
        Assert.Null(await f.Create().CaptureIntentAsync((BluetoothDeviceAction)actionValue, Id, default));
        Assert.Equal(0, f.Confirmations);
    }

    [Theory]
    [InlineData(0)] // replacement fingerprint
    [InlineData(1)] // changed label
    [InlineData(2)] // changed connection although remove still eligible
    [InlineData(3)] // current selection different
    [InlineData(4)] // expired consent even if current snapshot refreshed
    [InlineData(5)] // clock rollback
    public async Task ConsentMustRemainCurrentAndExact(int change)
    {
        var f = new Fake { Snapshot = Snapshot(Device(true, false)) };
        var adapter = f.Create();
        var intent = Assert.IsType<BluetoothDeviceIntent>(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Remove, Id, default));
        switch (change)
        {
            case 0: f.Snapshot = Snapshot(Device(true, false) with { IdentityFingerprint = "replacement" }); break;
            case 1: f.Snapshot = Snapshot(Device(true, false) with { DisplayName = "Changed name" }); break;
            case 2: f.Snapshot = Snapshot(Device(true, true)); break;
            case 3: f.SelectedId = "other"; break;
            case 4:
                f.Time = Now.AddSeconds(31);
                f.Snapshot = Snapshot(Device(true, false) with { MeasuredAt = f.Time }) with { MeasuredAt = f.Time };
                break;
            case 5: f.Time = Now.AddSeconds(-1); break;
        }
        Assert.Equal(BluetoothDeviceOperationStatus.NoChange, (await adapter.ExecuteAsync(intent, default)).Status);
        Assert.Equal(0, f.Calls);
    }

    [Fact]
    public async Task SelectionChangedDuringReadPreventsDispatch()
    {
        var f = new Fake();
        var adapter = f.Create();
        var intent = Assert.IsType<BluetoothDeviceIntent>(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
        f.OnRead = () => f.SelectedId = "other";
        Assert.Equal(BluetoothDeviceOperationStatus.NoChange, (await adapter.ExecuteAsync(intent, default)).Status);
        Assert.Equal(0, f.Calls);
    }

    [Fact]
    public async Task DeclinedOrChangedSelectionDuringConfirmationNeverMintsConsent()
    {
        var f = new Fake { Confirm = () => Task.FromResult(false) };
        var adapter = f.Create();
        Assert.Null(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
        f.Confirm = () => { f.SelectedId = "other"; return Task.FromResult(true); };
        Assert.Null(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
        Assert.Equal(0, f.Calls);
    }

    [Fact]
    public async Task IntentReferenceCannotBeForgedAndCancellationConsumesRealIntent()
    {
        var f = new Fake();
        var adapter = f.Create();
        var intent = Assert.IsType<BluetoothDeviceIntent>(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
        var forged = intent with { };
        Assert.Equal(BluetoothDeviceOperationStatus.NoChange, (await adapter.ExecuteAsync(forged, default)).Status);
        Assert.Equal(BluetoothDeviceOperationStatus.NoChange, (await adapter.ExecuteAsync(intent, new CancellationToken(true))).Status);
        Assert.Equal(BluetoothDeviceOperationStatus.NoChange, (await adapter.ExecuteAsync(intent, default)).Status);
        Assert.Equal(0, f.Calls);
        var next = Assert.IsType<BluetoothDeviceIntent>(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
        adapter.DismissIntent(next);
        Assert.Equal(BluetoothDeviceOperationStatus.NoChange, (await adapter.ExecuteAsync(next, default)).Status);
        Assert.NotNull(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
    }

    [Fact]
    public async Task CaptureAndProviderFlightRemainExclusiveThroughSettlement()
    {
        var f = new Fake();
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Confirm = () => confirmation.Task;
        var adapter = f.Create();
        var capture = adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default);
        Assert.Null(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
        confirmation.SetResult(true);
        var intent = Assert.IsType<BluetoothDeviceIntent>(await capture);
        var settlement = new TaskCompletionSource<OperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Dispatch = _ => settlement.Task;
        var execute = adapter.ExecuteAsync(intent, default);
        Assert.Equal(1, f.Calls);
        Assert.False(execute.IsCompleted);
        Assert.Null(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
        Assert.Equal(BluetoothDeviceOperationStatus.NoChange, (await adapter.ExecuteAsync(intent, default)).Status);
        settlement.SetResult(Result(BluetoothDeviceAction.Pair));
        Assert.Equal(BluetoothDeviceOperationStatus.VerifiedStateChange, (await execute).Status);
        Assert.Equal(1, f.Calls);
        Assert.NotNull(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
    }

    [Fact]
    public async Task CustomFreshnessWindowIsAppliedToSnapshotAndIntent()
    {
        var f = new Fake { Snapshot = Snapshot(Device() with { MeasuredAt = Now.AddSeconds(-6) }) };
        var adapter = f.Create(TimeSpan.FromSeconds(5));
        Assert.Null(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
        f.Snapshot = Snapshot(Device()) with { MeasuredAt = Now.AddSeconds(-6) };
        Assert.Null(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
        f.Snapshot = Snapshot(Device());
        var intent = Assert.IsType<BluetoothDeviceIntent>(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
        f.Time = Now.AddSeconds(6);
        f.Snapshot = Snapshot(Device() with { MeasuredAt = f.Time }) with { MeasuredAt = f.Time };
        Assert.Equal(BluetoothDeviceOperationStatus.NoChange, (await adapter.ExecuteAsync(intent, default)).Status);
    }

    [Fact]
    public async Task FreshMonotonicAndUtcEvidenceDispatchesExactlyOnce()
    {
        var f = new Fake();
        var adapter = f.Create();
        var intent = Assert.IsType<BluetoothDeviceIntent>(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
        f.Clock.UtcNow = Now.AddSeconds(5);
        f.Clock.Elapsed = TimeSpan.FromSeconds(5);
        f.Snapshot = Snapshot(Device() with { MeasuredAt = f.Clock.UtcNow }) with { MeasuredAt = f.Clock.UtcNow };
        Assert.Equal(BluetoothDeviceOperationStatus.VerifiedStateChange, (await adapter.ExecuteAsync(intent, default)).Status);
        Assert.Equal(1, f.Calls);
        Assert.Equal(BluetoothDeviceOperationStatus.NoChange, (await adapter.ExecuteAsync(intent, default)).Status);
        Assert.Equal(1, f.Calls);
    }

    [Fact]
    public async Task ExpiredMonotonicEvidenceBlocksDispatchEvenWhenUtcAppearsFresh()
    {
        var f = new Fake();
        var adapter = f.Create();
        var intent = Assert.IsType<BluetoothDeviceIntent>(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
        f.Clock.Elapsed = TimeSpan.FromSeconds(31); // UTC, snapshot and intent still appear fresh
        Assert.Equal(BluetoothDeviceOperationStatus.NoChange, (await adapter.ExecuteAsync(intent, default)).Status);
        Assert.Equal(0, f.Calls);
    }

    [Fact]
    public async Task ExpiredMonotonicEvidenceBlocksDispatchWhenSnapshotWasRefreshed()
    {
        var f = new Fake();
        var adapter = f.Create();
        var intent = Assert.IsType<BluetoothDeviceIntent>(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
        f.Clock.UtcNow = Now.AddSeconds(31);
        f.Clock.Elapsed = TimeSpan.FromSeconds(31);
        f.Snapshot = Snapshot(Device() with { MeasuredAt = f.Clock.UtcNow }) with { MeasuredAt = f.Clock.UtcNow };
        Assert.Equal(BluetoothDeviceOperationStatus.NoChange, (await adapter.ExecuteAsync(intent, default)).Status);
        Assert.Equal(0, f.Calls);
    }

    [Fact]
    public async Task UtcRollbackWithinMonotonicIntervalBlocksDispatch()
    {
        var f = new Fake();
        var adapter = f.Create();
        var intent = Assert.IsType<BluetoothDeviceIntent>(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
        f.Clock.UtcNow = Now.AddSeconds(-1);
        f.Clock.Elapsed = TimeSpan.FromSeconds(1); // monotonic still inside the window
        Assert.Equal(BluetoothDeviceOperationStatus.NoChange, (await adapter.ExecuteAsync(intent, default)).Status);
        Assert.Equal(0, f.Calls);
    }

    [Fact]
    public async Task ClockAdvanceDuringAsynchronousReadBlocksDispatch()
    {
        var f = new Fake();
        var adapter = f.Create();
        var intent = Assert.IsType<BluetoothDeviceIntent>(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
        f.OnRead = () => f.Clock.Elapsed = TimeSpan.FromSeconds(31);
        Assert.Equal(BluetoothDeviceOperationStatus.NoChange, (await adapter.ExecuteAsync(intent, default)).Status);
        Assert.Equal(2, f.Reads);
        Assert.Equal(0, f.Calls);
    }

    [Theory]
    [InlineData(0, 0, false, 3)] // Accepted is not verified pairing
    [InlineData(0, 1, true, 2)] // Confirmed exact pair readback
    [InlineData(0, 2, false, 0)] // Rejected no mutation
    [InlineData(0, 2, true, 3)] // Rejected but possible mutation
    [InlineData(0, 6, false, 0)] // Cancelled no mutation
    [InlineData(0, 6, true, 3)] // Cancelled uncertain
    [InlineData(0, 7, true, 3)] // Readback failed
    [InlineData(1, 0, false, 3)] // Accepted is not verified removal
    [InlineData(1, 1, true, 2)] // Confirmed removal readback
    [InlineData(2, 0, false, 1)] // Accepted Settings handoff
    [InlineData(3, 0, false, 1)] // Accepted Settings handoff
    public async Task TypedProviderOutcomesRemainTruthful(int actionValue, int outcomeValue, bool mayHaveChanged, int statusValue)
    {
        var action = (BluetoothDeviceAction)actionValue;
        var f = new Fake { Snapshot = Snapshot(Device(action != BluetoothDeviceAction.Pair, action == BluetoothDeviceAction.Disconnect)) };
        var provider = Result(action) with { Outcome = (OperationOutcome)outcomeValue, SystemMayHaveChanged = mayHaveChanged };
        f.Dispatch = _ => Task.FromResult(provider);
        var adapter = f.Create();
        var intent = Assert.IsType<BluetoothDeviceIntent>(await adapter.CaptureIntentAsync(action, Id, default));
        var receipt = await adapter.ExecuteAsync(intent, default);
        Assert.Equal((BluetoothDeviceOperationStatus)statusValue, receipt.Status);
        Assert.Equal(provider.Outcome, receipt.ProviderOutcome);
        Assert.Equal(1, f.Calls);
    }

    [Theory]
    [InlineData(0)] // wrong target
    [InlineData(1)] // wrong action
    [InlineData(2)] // missing pairing readback
    [InlineData(3)] // provider exception after dispatch
    public async Task MalformedProviderResultOrDispatchFailureIsUncertain(int invalidCase)
    {
        var f = new Fake();
        f.Dispatch = _ => invalidCase switch
        {
            0 => Task.FromResult(Result(BluetoothDeviceAction.Pair) with { TargetId = "wrong" }),
            1 => Task.FromResult(Result(BluetoothDeviceAction.Pair) with { ActionCode = "ActionBluetoothRemove" }),
            2 => Task.FromResult(Result(BluetoothDeviceAction.Pair) with { ReadbackSummary = null }),
            _ => Task.FromException<OperationResult>(new InvalidOperationException()),
        };
        var adapter = f.Create();
        var intent = Assert.IsType<BluetoothDeviceIntent>(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
        Assert.Equal(BluetoothDeviceOperationStatus.Uncertain, (await adapter.ExecuteAsync(intent, default)).Status);
        Assert.Equal(1, f.Calls);
        Assert.Equal(BluetoothDeviceOperationStatus.NoChange, (await adapter.ExecuteAsync(intent, default)).Status);
    }

    [Fact]
    public async Task SettingsNoOpDoesNotClaimHandoffOrVerifiedMutation()
    {
        var f = new Fake { Snapshot = Snapshot(Device(true, false)) };
        f.Dispatch = _ => Task.FromResult(Result(BluetoothDeviceAction.Connect) with
        { Outcome = OperationOutcome.Confirmed, MessageCode = "OpNoOp", Detail = "already_connected" });
        var adapter = f.Create();
        var intent = Assert.IsType<BluetoothDeviceIntent>(await adapter.CaptureIntentAsync(BluetoothDeviceAction.Connect, Id, default));
        Assert.Equal(BluetoothDeviceOperationStatus.NoChange, (await adapter.ExecuteAsync(intent, default)).Status);
    }

    [Fact]
    public async Task ConfirmationElapsedOrRollbackCannotRestartFreshnessWindow()
    {
        var f = new Fake();
        f.Confirm = () => { f.Clock.Elapsed = TimeSpan.FromSeconds(31); return Task.FromResult(true); };
        Assert.Null(await f.Create().CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
        Assert.Equal(0, f.Calls);
        f = new Fake();
        f.Confirm = () => { f.Clock.UtcNow = Now.AddSeconds(-1); f.Clock.Elapsed = TimeSpan.FromSeconds(1); return Task.FromResult(true); };
        Assert.Null(await f.Create().CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default));
        Assert.Equal(0, f.Calls);
    }

    [Fact]
    public async Task ClockRollbackAfterInitialExecuteCheckAboveOriginalTimeFailsClosed()
    {
        var f = new Fake();
        var adapter = f.Create();
        var intent = await adapter.CaptureIntentAsync(BluetoothDeviceAction.Pair, Id, default);
        Assert.NotNull(intent);
        f.Clock.UtcNow = Now.AddSeconds(10);
        f.Clock.Elapsed = TimeSpan.FromSeconds(10);
        f.OnRead = () => { f.Clock.UtcNow = Now.AddSeconds(5); f.Clock.Elapsed = TimeSpan.FromSeconds(11); };
        Assert.Equal(BluetoothDeviceOperationStatus.NoChange, (await adapter.ExecuteAsync(intent, default)).Status);
        Assert.Equal(0, f.Calls);
    }

    private static BluetoothSnapshot? InvalidSnapshot(int invalidCase)
    {
        var d = Device();
        var s = Snapshot(d);
        return invalidCase switch
        {
            0 => null,
            1 => s with { DevicesComplete = false },
            2 => s with { AdaptersComplete = false },
            3 => s with { MeasuredAt = Now.AddSeconds(-31) },
            4 => s with { MeasuredAt = Now.AddSeconds(1) },
            5 => Snapshot(d with { MeasuredAt = Now.AddSeconds(-31) }),
            6 => Snapshot(d with { MeasuredAt = Now.AddSeconds(1) }),
            7 => Snapshot(d with { ConnectionState = BluetoothConnectionState.Unknown }),
            8 => Snapshot(d with { ConnectionState = BluetoothConnectionState.Paired }),
            9 => Snapshot(d, d with { IdentityFingerprint = "other" }),
            10 => Snapshot(d, d with { Identity = new DeviceIdentity("bluetooth-device", "other") }),
            11 => Snapshot(d with { IdentityFingerprint = null }),
            12 => Snapshot(d with { Identity = new DeviceIdentity("printer", Id) }),
            13 => Snapshot(d with { Identity = new DeviceIdentity("bluetooth-device", "other") }),
            14 => Snapshot(d with { Status = DeviceStatus.Unavailable }),
            15 => s with { Issues = [new DeviceIssue("blocked", IssueSeverity.Warning, IsBlocking: true)] },
            16 => s with { Source = "" },
            _ => throw new ArgumentOutOfRangeException(nameof(invalidCase)),
        };
    }

    private static BluetoothDeviceRecord Device(bool paired = false, bool connected = false) => new()
    {
        Identity = new DeviceIdentity("bluetooth-device", Id), IdentityFingerprint = Fingerprint,
        DisplayName = "Synthetic headphones", Address = Address,
        IsPaired = paired, IsConnected = connected,
        ConnectionState = connected ? BluetoothConnectionState.Connected : paired ? BluetoothConnectionState.Paired : BluetoothConnectionState.Disconnected,
        Status = connected ? DeviceStatus.Available : DeviceStatus.Partial, Source = "test", MeasuredAt = Now,
    };

    private static BluetoothSnapshot Snapshot(params BluetoothDeviceRecord[] devices) => new()
    { Source = "test", MeasuredAt = Now, Devices = devices };

    private static OperationResult Result(BluetoothDeviceAction action) => action switch
    {
        BluetoothDeviceAction.Pair => new(OperationOutcome.Confirmed, "ActionBluetoothPair", Id, Now, ReadbackSummary: "True") { SystemMayHaveChanged = true },
        BluetoothDeviceAction.Remove => new(OperationOutcome.Confirmed, "ActionBluetoothRemove", Id, Now, ReadbackSummary: "unpaired") { SystemMayHaveChanged = true },
        BluetoothDeviceAction.Connect => new(OperationOutcome.Accepted, "ActionBluetoothConnect", Id, Now, Detail: "system_dialog_opened"),
        BluetoothDeviceAction.Disconnect => new(OperationOutcome.Accepted, "ActionBluetoothDisconnect", Id, Now, Detail: "system_dialog_opened"),
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };

    private sealed class Fake
    {
        public BluetoothSnapshot? Snapshot { get; set; } = DeviceCenterBluetoothDeviceControlsTests.Snapshot(Device());
        public string? SelectedId { get; set; } = Id;
        public FakeTimeProvider Clock { get; } = new();
        public DateTimeOffset Time { get => Clock.UtcNow; set => Clock.UtcNow = value; }
        public Action? OnRead { get; set; }
        public Func<Task<bool>> Confirm { get; set; } = () => Task.FromResult(true);
        public Func<BluetoothDeviceAction, Task<OperationResult>> Dispatch { get; set; } = action => Task.FromResult(Result(action));
        public int Reads { get; private set; }
        public int Confirmations { get; private set; }
        public int Calls { get; private set; }
        public BluetoothDeviceAction? ConfirmedAction { get; private set; }
        public BluetoothDevicePresentation? ConfirmedPresentation { get; private set; }
        public BluetoothDeviceAction? DispatchedAction { get; private set; }
        public string? DispatchedId { get; private set; }
        public string? DispatchedFingerprint { get; private set; }
        public bool DispatchedConfirmed { get; private set; }

        public DeviceCenterBluetoothDeviceControls Create(TimeSpan? freshnessWindow = null) => new(
            _ => { Reads++; OnRead?.Invoke(); return Task.FromResult(Snapshot); }, () => SelectedId,
            (id, fingerprint, confirmed, _) => Run(BluetoothDeviceAction.Pair, id, fingerprint, confirmed),
            (id, fingerprint, confirmed, _) => Run(BluetoothDeviceAction.Remove, id, fingerprint, confirmed),
            (id, fingerprint, confirmed, _) => Run(BluetoothDeviceAction.Connect, id, fingerprint, confirmed),
            (id, fingerprint, confirmed, _) => Run(BluetoothDeviceAction.Disconnect, id, fingerprint, confirmed),
            (action, presentation) => { Confirmations++; ConfirmedAction = action; ConfirmedPresentation = presentation; return Confirm(); },
            Clock, freshnessWindow);

        private Task<OperationResult> Run(BluetoothDeviceAction action, string id, string? fingerprint, bool confirmed)
        {
            Calls++; DispatchedAction = action; DispatchedId = id; DispatchedFingerprint = fingerprint; DispatchedConfirmed = confirmed;
            return Dispatch(action);
        }
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = Now;
        public TimeSpan Elapsed { get; set; } = TimeSpan.Zero;
        public override DateTimeOffset GetUtcNow() => UtcNow;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
    }
}
