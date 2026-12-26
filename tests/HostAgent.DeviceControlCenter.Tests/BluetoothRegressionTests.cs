using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Providers.Live;
using HostAgent.DeviceControlCenter.Providers.Simulated;
using HostAgent.DeviceControlCenter.Services;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Xunit;

namespace HostAgent.DeviceControlCenter.Tests;

public sealed class BluetoothRegressionTests
{
    [Fact]
    public void AdapterIdentity_IsDerivedFromDeviceId_NotDisplayNameOrDefaultAdapter()
    {
        var firstStable = WindowsBluetoothProvider.AdapterStableId("radio-id-a");
        var secondStable = WindowsBluetoothProvider.AdapterStableId("radio-id-b");
        var firstFingerprint = WindowsBluetoothProvider.AdapterFingerprint("radio-id-a", "Bluetooth");
        var secondFingerprint = WindowsBluetoothProvider.AdapterFingerprint("radio-id-b", "Bluetooth");

        Assert.Equal("bt-radio:radio-id-a", firstStable);
        Assert.NotEqual(firstStable, secondStable);
        Assert.NotEqual(firstFingerprint, secondFingerprint);
        Assert.Equal("bt-radio:radio-id-a|Bluetooth", firstFingerprint);
    }

    [Fact]
    public void LocateAdapter_DistinguishesTwoSameNamedRadios_AndRejectsAmbiguity()
    {
        var first = TestSnapshots.Adapter("bt-radio:id-a") with
        {
            DisplayName = "Bluetooth",
            IdentityFingerprint = WindowsBluetoothProvider.AdapterFingerprint("id-a", "Bluetooth"),
        };
        var second = TestSnapshots.Adapter("bt-radio:id-b") with
        {
            DisplayName = "Bluetooth",
            IdentityFingerprint = WindowsBluetoothProvider.AdapterFingerprint("id-b", "Bluetooth"),
        };
        var snapshot = TestSnapshots.Bluetooth(adapters: [first, second]);

        var locatedFirst = WindowsBluetoothProvider.LocateAdapter(snapshot, first.Identity.StableId);
        var locatedSecond = WindowsBluetoothProvider.LocateAdapter(snapshot, second.Identity.StableId);
        var duplicateSnapshot = TestSnapshots.Bluetooth(adapters: [first, second with { Identity = first.Identity }]);
        var duplicate = WindowsBluetoothProvider.LocateAdapter(duplicateSnapshot, first.Identity.StableId);
        var incomplete = WindowsBluetoothProvider.LocateAdapter(snapshot with { AdaptersComplete = false }, first.Identity.StableId);

        Assert.True(locatedFirst.Found);
        Assert.True(locatedSecond.Found);
        Assert.NotEqual(locatedFirst.CurrentFingerprint, locatedSecond.CurrentFingerprint);
        Assert.False(duplicate.Found);
        Assert.Equal(OperationOutcome.Rejected, duplicate.FailureOutcome);
        Assert.Equal("ErrAmbiguousIdentity", duplicate.FailureMessageCode);
        Assert.False(incomplete.Found);
        Assert.Equal(OperationOutcome.Rejected, incomplete.FailureOutcome);
        Assert.Equal("ErrEnumerationIncomplete", incomplete.FailureMessageCode);
    }

    [Fact]
    public void LocateDevice_DistinguishesSameNamedDevices_AndRejectsAmbiguityOrIncompleteEnumeration()
    {
        var first = TestSnapshots.BluetoothDevice("bt-id-a") with { DisplayName = "Headset" };
        var second = TestSnapshots.BluetoothDevice("bt-id-b") with { DisplayName = "Headset" };
        var snapshot = TestSnapshots.Bluetooth(devices: [first, second]);

        var locatedFirst = WindowsBluetoothProvider.LocateDevice(snapshot, first.Identity.StableId);
        var locatedSecond = WindowsBluetoothProvider.LocateDevice(snapshot, second.Identity.StableId);
        var duplicate = WindowsBluetoothProvider.LocateDevice(
            TestSnapshots.Bluetooth(devices: [first, second with { Identity = first.Identity }]),
            first.Identity.StableId);
        var incomplete = WindowsBluetoothProvider.LocateDevice(
            snapshot with { DevicesComplete = false },
            first.Identity.StableId);

        Assert.True(locatedFirst.Found);
        Assert.True(locatedSecond.Found);
        Assert.NotEqual(locatedFirst.CurrentFingerprint, locatedSecond.CurrentFingerprint);
        Assert.False(duplicate.Found);
        Assert.Equal("ErrAmbiguousIdentity", duplicate.FailureMessageCode);
        Assert.False(incomplete.Found);
        Assert.Equal("ErrEnumerationIncomplete", incomplete.FailureMessageCode);
    }

    [Fact]
    public async Task Removal_IsNeverConfirmed_WhenEnumerationIsIncomplete()
    {
        var paired = TestSnapshots.BluetoothDevice("bt-id-a", state: BluetoothConnectionState.Paired, paired: true, connected: false);
        var before = TestSnapshots.Bluetooth(devices: [paired]);
        var incompleteAfter = TestSnapshots.Bluetooth(devices: []) with { DevicesComplete = false };

        var readback = WindowsBluetoothProvider.VerifyRemoval(incompleteAfter, paired.Identity.StableId, paired.IdentityFingerprint);
        Assert.False(readback.Matches);
        Assert.Equal("ErrEnumerationIncomplete", readback.MessageCode);

        var writes = 0;
        var result = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(fingerprint: paired.IdentityFingerprint),
            _ => Task.FromResult(before),
            snapshot => WindowsBluetoothProvider.LocateDevice(snapshot, paired.Identity.StableId),
            (_, _, _) =>
            {
                writes++;
                return Task.FromResult(new OperationWriteAttempt(OperationOutcome.Accepted));
            },
            (_, _) => WindowsBluetoothProvider.VerifyRemoval(incompleteAfter, paired.Identity.StableId, paired.IdentityFingerprint),
            CancellationToken.None);

        Assert.Equal(1, writes);
        Assert.Equal(OperationOutcome.ReadbackFailed, result.Outcome);
        Assert.Equal("ErrEnumerationIncomplete", result.MessageCode);
        Assert.True(result.SystemMayHaveChanged);
    }

    [Fact]
    public void RemovalReadback_RequiresCompleteAbsenceOrUnpairedState()
    {
        var paired = TestSnapshots.BluetoothDevice("bt-id-a", paired: true, connected: false);
        var stableId = paired.Identity.StableId;
        var fingerprint = paired.IdentityFingerprint;

        var removed = WindowsBluetoothProvider.VerifyRemoval(TestSnapshots.Bluetooth(devices: []), stableId, fingerprint);
        var unpaired = WindowsBluetoothProvider.VerifyRemoval(
            TestSnapshots.Bluetooth(devices: [paired with { IsPaired = false }]),
            stableId,
            fingerprint);
        var stillPaired = WindowsBluetoothProvider.VerifyRemoval(
            TestSnapshots.Bluetooth(devices: [paired]),
            stableId,
            fingerprint);
        var recycled = WindowsBluetoothProvider.VerifyRemoval(
            TestSnapshots.Bluetooth(devices: [paired with { IdentityFingerprint = "bt-id-a|different-address" }]),
            stableId,
            fingerprint);

        Assert.True(removed.Matches);
        Assert.True(unpaired.Matches);
        Assert.False(stillPaired.Matches);
        Assert.Equal("ErrReadbackMismatch", stillPaired.MessageCode);
        Assert.False(recycled.Matches);
        Assert.Equal("ErrIdentityMismatch", recycled.MessageCode);
    }

    [Fact]
    public void RemovalReadback_DoesNotConfirm_WhenSameAddressRemainsPairedUnderAnotherTransport()
    {
        var target = TestSnapshots.BluetoothDevice("bt-classic-id", paired: true, connected: false) with
        {
            Address = "AABBCCDDEEFF",
            IdentityFingerprint = WindowsBluetoothProvider.DeviceFingerprint("bt-classic-id", "AABBCCDDEEFF"),
        };
        var bleRemainder = TestSnapshots.BluetoothDevice("bt-ble-id", paired: true, connected: false) with
        {
            Address = "AABBCCDDEEFF",
            IsLowEnergy = true,
            IdentityFingerprint = WindowsBluetoothProvider.DeviceFingerprint("bt-ble-id", "AABBCCDDEEFF"),
        };
        var snapshot = TestSnapshots.Bluetooth(devices: [bleRemainder]);

        var readback = WindowsBluetoothProvider.VerifyRemoval(snapshot, target.Identity.StableId, target.IdentityFingerprint);

        Assert.False(readback.Matches);
        Assert.Equal("ErrReadbackMismatch", readback.MessageCode);
    }

    [Fact]
    public void PairReadback_RequiresCompleteEnumerationAndIdentity()
    {
        var device = TestSnapshots.BluetoothDevice("bt-id-a", paired: false, connected: false);
        var snapshot = TestSnapshots.Bluetooth(devices: [device]);

        var missing = WindowsBluetoothProvider.VerifyPair(snapshot, device.Identity.StableId, "wrong-fingerprint");
        var incomplete = WindowsBluetoothProvider.VerifyPair(
            snapshot with { DevicesComplete = false },
            device.Identity.StableId,
            device.IdentityFingerprint);
        var paired = WindowsBluetoothProvider.VerifyPair(
            TestSnapshots.Bluetooth(devices: [device with { IsPaired = true }]),
            device.Identity.StableId,
            device.IdentityFingerprint);

        Assert.False(missing.Matches);
        Assert.Equal("ErrIdentityMismatch", missing.MessageCode);
        Assert.False(incomplete.Matches);
        Assert.Equal("ErrEnumerationIncomplete", incomplete.MessageCode);
        Assert.True(paired.Matches);
    }

    [Fact]
    public async Task PairReadbackFailure_AfterAcceptedWrite_IsUnverifiedAndMayHaveChanged()
    {
        var device = TestSnapshots.BluetoothDevice("bt-id-a", paired: false, connected: false);
        var before = TestSnapshots.Bluetooth(devices: [device]);
        var after = TestSnapshots.Bluetooth(devices: [device]);

        var result = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(fingerprint: device.IdentityFingerprint),
            _ => Task.FromResult(before),
            snapshot => WindowsBluetoothProvider.LocateDevice(snapshot, device.Identity.StableId),
            (_, _, _) => Task.FromResult(new OperationWriteAttempt(OperationOutcome.Accepted)),
            (_, _) => WindowsBluetoothProvider.VerifyPair(after, device.Identity.StableId, device.IdentityFingerprint),
            CancellationToken.None);

        Assert.Equal(OperationOutcome.ReadbackFailed, result.Outcome);
        Assert.Equal("ErrReadbackMismatch", result.MessageCode);
        Assert.True(result.SystemMayHaveChanged);
    }

    [Fact]
    public void RadioReadback_RequiresAdapterIdentityAndCompleteAdapterEnumeration()
    {
        var first = TestSnapshots.Adapter("bt-radio:id-a") with
        {
            DisplayName = "Bluetooth",
            RadioState = BluetoothRadioState.On,
            IdentityFingerprint = WindowsBluetoothProvider.AdapterFingerprint("id-a", "Bluetooth"),
        };
        var second = TestSnapshots.Adapter("bt-radio:id-b") with
        {
            DisplayName = "Bluetooth",
            RadioState = BluetoothRadioState.Off,
            IdentityFingerprint = WindowsBluetoothProvider.AdapterFingerprint("id-b", "Bluetooth"),
        };
        var snapshot = TestSnapshots.Bluetooth(adapters: [first, second]);

        var confirmed = WindowsBluetoothProvider.VerifyRadioState(snapshot, first.Identity.StableId, first.IdentityFingerprint, enabled: true);
        var wrongState = WindowsBluetoothProvider.VerifyRadioState(snapshot, first.Identity.StableId, first.IdentityFingerprint, enabled: false);
        var wrongIdentity = WindowsBluetoothProvider.VerifyRadioState(snapshot, first.Identity.StableId, second.IdentityFingerprint, enabled: true);
        var incomplete = WindowsBluetoothProvider.VerifyRadioState(
            snapshot with { AdaptersComplete = false },
            first.Identity.StableId,
            first.IdentityFingerprint,
            enabled: true);

        Assert.True(confirmed.Matches);
        Assert.False(wrongState.Matches);
        Assert.Equal("ErrReadbackMismatch", wrongState.MessageCode);
        Assert.False(wrongIdentity.Matches);
        Assert.Equal("ErrIdentityMismatch", wrongIdentity.MessageCode);
        Assert.False(incomplete.Matches);
        Assert.Equal("ErrEnumerationIncomplete", incomplete.MessageCode);
    }

    [Fact]
    public void RadioWrite_RemainsAvailable_WhenOnlyDeviceEnumerationIsIncomplete()
    {
        var adapter = TestSnapshots.Adapter("bt-radio:id-a") with
        {
            IdentityFingerprint = WindowsBluetoothProvider.AdapterFingerprint("id-a", "Bluetooth"),
        };
        var snapshot = TestSnapshots.Bluetooth(adapters: [adapter]) with { DevicesComplete = false };

        var lookup = WindowsBluetoothProvider.LocateAdapter(snapshot, adapter.Identity.StableId);

        Assert.True(lookup.Found);
        Assert.Equal(adapter.IdentityFingerprint, lookup.CurrentFingerprint);
        Assert.False(snapshot.EnumerationComplete);
    }

    [Fact]
    public async Task MissingAdapterFingerprint_IsRejectedBeforeWrite()
    {
        var adapter = TestSnapshots.Adapter("bt-radio:id-a") with { IdentityFingerprint = null };
        var snapshot = TestSnapshots.Bluetooth(adapters: [adapter]);
        var writes = 0;

        var result = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(fingerprint: "expected-fingerprint"),
            _ => Task.FromResult(snapshot),
            current => WindowsBluetoothProvider.LocateAdapter(current, adapter.Identity.StableId),
            (_, _, _) =>
            {
                writes++;
                return Task.FromResult(new OperationWriteAttempt(OperationOutcome.Accepted));
            },
            (_, _) => WindowsBluetoothProvider.VerifyRadioState(snapshot, adapter.Identity.StableId, "expected-fingerprint", enabled: true),
            CancellationToken.None);

        Assert.Equal(0, writes);
        Assert.Equal(OperationOutcome.StaleIdentity, result.Outcome);
        Assert.Equal("ErrIdentityMismatch", result.MessageCode);
        Assert.False(result.SystemMayHaveChanged);
    }

    [Fact]
    public void WriteResultMappings_AreDeterministic()
    {
        Assert.Null(WindowsBluetoothProvider.MapRadioAccessStatus(RadioAccessStatus.Allowed));
        Assert.Equal(OperationOutcome.Rejected, WindowsBluetoothProvider.MapRadioAccessStatus(RadioAccessStatus.DeniedByUser)!.Outcome);
        Assert.Equal("ErrAccessDenied", WindowsBluetoothProvider.MapRadioAccessStatus(RadioAccessStatus.DeniedByUser)!.MessageCode);
        Assert.Equal(OperationOutcome.Failed, WindowsBluetoothProvider.MapRadioAccessStatus(RadioAccessStatus.Unspecified)!.Outcome);

        Assert.Equal(OperationOutcome.Accepted, WindowsBluetoothProvider.MapRadioSetStatus(RadioAccessStatus.Allowed).Outcome);
        Assert.Equal(OperationOutcome.Accepted, WindowsBluetoothProvider.MapRadioSetStatus(RadioAccessStatus.Unspecified).Outcome);
        Assert.Equal("ErrAccessDenied", WindowsBluetoothProvider.MapRadioSetStatus(RadioAccessStatus.DeniedBySystem).MessageCode);

        Assert.Equal(OperationOutcome.Accepted, WindowsBluetoothProvider.MapPairingResult(DevicePairingResultStatus.Paired).Outcome);
        Assert.Equal(OperationOutcome.Accepted, WindowsBluetoothProvider.MapPairingResult(DevicePairingResultStatus.AlreadyPaired).Outcome);
        Assert.Equal("ErrAccessDenied", WindowsBluetoothProvider.MapPairingResult(DevicePairingResultStatus.AccessDenied).MessageCode);
        Assert.Equal(OperationOutcome.Cancelled, WindowsBluetoothProvider.MapPairingResult(DevicePairingResultStatus.PairingCanceled).Outcome);
        Assert.Equal(OperationOutcome.Unsupported, WindowsBluetoothProvider.MapPairingResult(DevicePairingResultStatus.NoSupportedProfiles).Outcome);
        Assert.Equal(OperationOutcome.Failed, WindowsBluetoothProvider.MapPairingResult(DevicePairingResultStatus.AuthenticationFailure).Outcome);

        Assert.Equal(OperationOutcome.Accepted, WindowsBluetoothProvider.MapUnpairingResult(DeviceUnpairingResultStatus.Unpaired).Outcome);
        Assert.Equal(OperationOutcome.Accepted, WindowsBluetoothProvider.MapUnpairingResult(DeviceUnpairingResultStatus.AlreadyUnpaired).Outcome);
        Assert.Equal("ErrAccessDenied", WindowsBluetoothProvider.MapUnpairingResult(DeviceUnpairingResultStatus.AccessDenied).MessageCode);
        Assert.Equal(OperationOutcome.Failed, WindowsBluetoothProvider.MapUnpairingResult(DeviceUnpairingResultStatus.Failed).Outcome);
    }

    [Theory]
    [InlineData("aa:bb:cc:dd:ee:ff", "AABBCCDDEEFF")]
    [InlineData("AABBCCDDEEFF", "AABBCCDDEEFF")]
    [InlineData("aa-bb-cc-dd-ee-ff", "AABBCCDDEEFF")]
    [InlineData("", null)]
    [InlineData("AABBCC", null)]
    [InlineData("AABBCCDDEEFF00", null)]
    [InlineData("ZZBBCCDDEEFF", null)]
    public void AddressNormalization_UsesIndependentExpectedValues(string input, string? expected)
    {
        Assert.Equal(expected, WindowsBluetoothProvider.NormalizeAddress(input));
    }

    [Fact]
    public async Task SimulatedBluetoothWrites_AreBlockedWithoutClaimingChange()
    {
        var provider = new SimulatedBluetoothProvider(new FixedTimeProvider(TestSnapshots.MeasuredAt));
        var snapshot = await provider.ReadAsync(CancellationToken.None);
        var adapter = snapshot.Adapters[0];
        var device = snapshot.Devices[0];

        var results = new[]
        {
            await provider.SetRadioAsync(adapter.Identity.StableId, adapter.IdentityFingerprint, false, confirmed: true, CancellationToken.None),
            await provider.PairAsync(device.Identity.StableId, device.IdentityFingerprint, confirmed: true, CancellationToken.None),
            await provider.ConnectAsync(device.Identity.StableId, device.IdentityFingerprint, confirmed: true, CancellationToken.None),
            await provider.DisconnectAsync(device.Identity.StableId, device.IdentityFingerprint, confirmed: true, CancellationToken.None),
            await provider.RemoveAsync(device.Identity.StableId, device.IdentityFingerprint, confirmed: true, CancellationToken.None),
        };

        Assert.All(results, result =>
        {
            Assert.Equal(OperationOutcome.SimulationBlocked, result.Outcome);
            Assert.False(result.SystemMayHaveChanged);
        });
    }
}
