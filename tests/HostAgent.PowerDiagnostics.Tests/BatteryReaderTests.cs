using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using HostAgent.PowerDiagnostics.Models;
using HostAgent.PowerDiagnostics.Native;
using HostAgent.PowerDiagnostics.Providers;
using Xunit;

namespace HostAgent.PowerDiagnostics.Tests;

public sealed class BatteryReaderTests
{
    private const uint ValidTag = 0x1234;

    [Fact]
    public void No_devices_returns_no_battery_without_opening_handles()
    {
        var api = new FakeBatteryNativeApi
        {
            Enumeration = new BatteryDeviceEnumerationResult(true, [], 0)
        };

        var result = BatteryInformationReader.Read(api);

        Assert.True(result.Succeeded);
        Assert.Equal(0, result.BatteryDeviceCount);
        Assert.False(result.SameBatteryVerified);
        Assert.Equal(0, api.OpenCount);
    }

    [Fact]
    public void Setupdi_failure_is_reported_as_failed_read()
    {
        var api = new FakeBatteryNativeApi
        {
            Enumeration = new BatteryDeviceEnumerationResult(false, [], 5)
        };

        var result = BatteryInformationReader.Read(api);

        Assert.False(result.Succeeded);
        Assert.False(result.SameBatteryVerified);
        Assert.Equal(0, api.OpenCount);
    }

    [Fact]
    public void Multiple_devices_are_not_merged_or_verified()
    {
        var api = new FakeBatteryNativeApi
        {
            Enumeration = new BatteryDeviceEnumerationResult(true, ["BAT0", "BAT1"], 0)
        };

        var result = BatteryInformationReader.Read(api);

        Assert.True(result.Succeeded);
        Assert.Equal(2, result.BatteryDeviceCount);
        Assert.False(result.SameBatteryVerified);
        Assert.Null(result.DesignCapacityMilliwattHours);
        Assert.Equal(0, api.OpenCount);
    }

    [Fact]
    public void Valid_same_battery_returns_identity_and_capacities()
    {
        var device = FakeBatteryDevice.Valid();
        var api = SingleDevice(device);

        var result = BatteryInformationReader.Read(api);

        Assert.True(result.Succeeded);
        Assert.Equal(1, result.BatteryDeviceCount);
        Assert.True(result.SameBatteryVerified);
        Assert.Equal("Simulated Battery", result.DeviceName);
        Assert.Equal("UNIQUE-001", result.DeviceIdentity);
        Assert.Equal(56000u, result.DesignCapacityMilliwattHours);
        Assert.Equal(49000u, result.FullChargedCapacityMilliwattHours);
        Assert.Equal(214u, result.CycleCount);
        Assert.False(result.CapacityIsRelative);
        Assert.Equal(2, device.TagQueries);
        Assert.Equal(new[] { 0u, 4u, 6u, 8u, 7u }, device.RequestedLevels);
        Assert.All(device.RequestedTags, queryTag => Assert.Equal(ValidTag, queryTag));
        Assert.Equal(0u, device.LastTagTimeoutMilliseconds);
    }

    [Fact]
    public void Relative_capacity_bit_marks_capacity_relative_and_not_verified()
    {
        var device = FakeBatteryDevice.Valid();
        device.UpdateInformation(record =>
        {
            record.Capabilities = BatteryNativeConstants.BatteryCapacityRelative;
            return record;
        });
        var api = SingleDevice(device);

        var result = BatteryInformationReader.Read(api);

        Assert.True(result.Succeeded);
        Assert.True(result.CapacityIsRelative);
        Assert.False(result.SameBatteryVerified);
        Assert.Null(result.DesignCapacityMilliwattHours);
        Assert.Null(result.FullChargedCapacityMilliwattHours);
    }

    [Fact]
    public void Missing_identity_prevents_verification()
    {
        var device = FakeBatteryDevice.Valid();
        device.UniqueId = null;
        device.SerialNumber = null;
        var api = SingleDevice(device);

        var result = BatteryInformationReader.Read(api);

        Assert.True(result.Succeeded);
        Assert.False(result.SameBatteryVerified);
        Assert.Null(result.DeviceIdentity);
    }

    [Fact]
    public void Unknown_capacity_sentinels_become_null()
    {
        var device = FakeBatteryDevice.Valid();
        device.UpdateInformation(record =>
        {
            record.DesignedCapacity = BatteryNativeConstants.BatteryUnknownCapacity;
            record.FullChargedCapacity = BatteryNativeConstants.BatteryUnknownCapacity;
            record.CycleCount = BatteryNativeConstants.BatteryUnknownCapacity;
            return record;
        });
        var api = SingleDevice(device);

        var result = BatteryInformationReader.Read(api);

        Assert.True(result.Succeeded);
        Assert.Null(result.DesignCapacityMilliwattHours);
        Assert.Null(result.FullChargedCapacityMilliwattHours);
        Assert.Null(result.CycleCount);
    }

    [Fact]
    public void Zero_cycle_count_is_not_reported_as_a_measurement()
    {
        var device = FakeBatteryDevice.Valid();
        device.UpdateInformation(record =>
        {
            record.CycleCount = 0;
            return record;
        });
        var api = SingleDevice(device);

        var result = BatteryInformationReader.Read(api);

        Assert.True(result.Succeeded);
        Assert.Null(result.CycleCount);
    }

    [Fact]
    public void Tag_change_invalidates_verification()
    {
        var device = FakeBatteryDevice.Valid();
        device.FinalTag = 0x9999;
        var api = SingleDevice(device);

        var result = BatteryInformationReader.Read(api);

        Assert.True(result.Succeeded);
        Assert.False(result.SameBatteryVerified);
    }

    [Fact]
    public void Query_with_stale_tag_retries_with_new_tag_and_marks_identity_mismatch()
    {
        var device = FakeBatteryDevice.Valid();
        device.ChangeTagAfterFirstIdentityQuery = true;
        var api = SingleDevice(device);

        var result = BatteryInformationReader.Read(api);

        Assert.True(result.Succeeded);
        Assert.False(result.SameBatteryVerified);
        Assert.True(device.SawTagChange);
    }

    [Fact]
    public void Information_query_failure_returns_failed_read()
    {
        var device = FakeBatteryDevice.Valid();
        device.FailInformationQuery = true;
        var api = SingleDevice(device);

        var result = BatteryInformationReader.Read(api);

        Assert.False(result.Succeeded);
        Assert.False(result.SameBatteryVerified);
    }

    [Fact]
    public void Missing_device_name_still_allows_identity_based_verification()
    {
        var device = FakeBatteryDevice.Valid();
        device.DeviceName = null;
        var api = SingleDevice(device);

        var result = BatteryInformationReader.Read(api);

        Assert.True(result.Succeeded);
        Assert.Null(result.DeviceName);
        Assert.True(result.SameBatteryVerified);
    }

    [Fact]
    public void Battery_query_contract_matches_windows_sdk_values()
    {
        Assert.Equal(0x294040u, BatteryNativeConstants.IoctlBatteryQueryTag);
        Assert.Equal(0x294044u, BatteryNativeConstants.IoctlBatteryQueryInformation);
        Assert.Equal(0x29404Cu, BatteryNativeConstants.IoctlBatteryQueryStatus);
        Assert.Equal(0u, BatteryNativeConstants.BatteryInformation);
        Assert.Equal(1u, BatteryNativeConstants.BatteryGranularityInformation);
        Assert.Equal(2u, BatteryNativeConstants.BatteryTemperature);
        Assert.Equal(3u, BatteryNativeConstants.BatteryEstimatedTime);
        Assert.Equal(4u, BatteryNativeConstants.BatteryDeviceName);
        Assert.Equal(5u, BatteryNativeConstants.BatteryManufactureDate);
        Assert.Equal(6u, BatteryNativeConstants.BatteryManufactureName);
        Assert.Equal(7u, BatteryNativeConstants.BatteryUniqueId);
        Assert.Equal(8u, BatteryNativeConstants.BatterySerialNumber);
        Assert.Equal(0x40000000u, BatteryNativeConstants.BatteryCapacityRelative);
        Assert.Equal(0xFFFFFFFFu, BatteryNativeConstants.BatteryUnknownCapacity);
        Assert.Equal(0xFFFFFFFFu, BatteryNativeConstants.BatteryUnknownTime);
        Assert.Equal(0xFFFFFFFFu, BatteryNativeConstants.BatteryUnknownVoltage);
        Assert.Equal(int.MinValue, BatteryNativeConstants.BatteryUnknownRate);
    }

    [Fact]
    public void Native_layouts_match_documented_battery_structures()
    {
        Assert.Equal(12, Marshal.SizeOf<BatteryQueryInformation>());
        Assert.Equal(0, Marshal.OffsetOf<BatteryQueryInformation>(nameof(BatteryQueryInformation.BatteryTag)).ToInt32());
        Assert.Equal(4, Marshal.OffsetOf<BatteryQueryInformation>(nameof(BatteryQueryInformation.InformationLevel)).ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<BatteryQueryInformation>(nameof(BatteryQueryInformation.AtRate)).ToInt32());
        Assert.Equal(20, Marshal.SizeOf<BatteryWaitStatus>());
        Assert.Equal(0, Marshal.OffsetOf<BatteryWaitStatus>(nameof(BatteryWaitStatus.BatteryTag)).ToInt32());
        Assert.Equal(4, Marshal.OffsetOf<BatteryWaitStatus>(nameof(BatteryWaitStatus.Timeout)).ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<BatteryWaitStatus>(nameof(BatteryWaitStatus.PowerState)).ToInt32());
        Assert.Equal(12, Marshal.OffsetOf<BatteryWaitStatus>(nameof(BatteryWaitStatus.LowCapacity)).ToInt32());
        Assert.Equal(16, Marshal.OffsetOf<BatteryWaitStatus>(nameof(BatteryWaitStatus.HighCapacity)).ToInt32());
        Assert.Equal(16, Marshal.SizeOf<BatteryStatusRecord>());
        Assert.Equal(0, Marshal.OffsetOf<BatteryStatusRecord>(nameof(BatteryStatusRecord.PowerState)).ToInt32());
        Assert.Equal(4, Marshal.OffsetOf<BatteryStatusRecord>(nameof(BatteryStatusRecord.Capacity)).ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<BatteryStatusRecord>(nameof(BatteryStatusRecord.Voltage)).ToInt32());
        Assert.Equal(12, Marshal.OffsetOf<BatteryStatusRecord>(nameof(BatteryStatusRecord.Rate)).ToInt32());
        Assert.Equal(36, Marshal.SizeOf<BatteryInformationRecord>());
        Assert.Equal(0, Marshal.OffsetOf<BatteryInformationRecord>(nameof(BatteryInformationRecord.Capabilities)).ToInt32());
        Assert.Equal(4, Marshal.OffsetOf<BatteryInformationRecord>(nameof(BatteryInformationRecord.Technology)).ToInt32());
        Assert.Equal(5, Marshal.OffsetOf<BatteryInformationRecord>(nameof(BatteryInformationRecord.Reserved0)).ToInt32());
        Assert.Equal(6, Marshal.OffsetOf<BatteryInformationRecord>(nameof(BatteryInformationRecord.Reserved1)).ToInt32());
        Assert.Equal(7, Marshal.OffsetOf<BatteryInformationRecord>(nameof(BatteryInformationRecord.Reserved2)).ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<BatteryInformationRecord>(nameof(BatteryInformationRecord.Chemistry0)).ToInt32());
        Assert.Equal(9, Marshal.OffsetOf<BatteryInformationRecord>(nameof(BatteryInformationRecord.Chemistry1)).ToInt32());
        Assert.Equal(10, Marshal.OffsetOf<BatteryInformationRecord>(nameof(BatteryInformationRecord.Chemistry2)).ToInt32());
        Assert.Equal(11, Marshal.OffsetOf<BatteryInformationRecord>(nameof(BatteryInformationRecord.Chemistry3)).ToInt32());
        Assert.Equal(12, Marshal.OffsetOf<BatteryInformationRecord>(nameof(BatteryInformationRecord.DesignedCapacity)).ToInt32());
        Assert.Equal(16, Marshal.OffsetOf<BatteryInformationRecord>(nameof(BatteryInformationRecord.FullChargedCapacity)).ToInt32());
        Assert.Equal(20, Marshal.OffsetOf<BatteryInformationRecord>(nameof(BatteryInformationRecord.DefaultAlert1)).ToInt32());
        Assert.Equal(24, Marshal.OffsetOf<BatteryInformationRecord>(nameof(BatteryInformationRecord.DefaultAlert2)).ToInt32());
        Assert.Equal(28, Marshal.OffsetOf<BatteryInformationRecord>(nameof(BatteryInformationRecord.CriticalBias)).ToInt32());
        Assert.Equal(32, Marshal.OffsetOf<BatteryInformationRecord>(nameof(BatteryInformationRecord.CycleCount)).ToInt32());
        Assert.Equal(IntPtr.Size == 8 ? 32 : 28, Marshal.SizeOf<SpDeviceInterfaceData>());
        Assert.Equal(24, Marshal.OffsetOf<SpDeviceInterfaceData>(nameof(SpDeviceInterfaceData.Reserved)).ToInt32());
    }

    private static FakeBatteryNativeApi SingleDevice(FakeBatteryDevice device) => new()
    {
        Enumeration = new BatteryDeviceEnumerationResult(true, ["\\\\?\\battery#0"], 0),
        Device = device
    };
}

internal sealed class FakeBatteryNativeApi : IBatteryNativeApi
{
    public BatteryDeviceEnumerationResult Enumeration { get; set; } = new(true, [], 0);

    public FakeBatteryDevice? Device { get; set; }

    public int OpenCount { get; private set; }

    public BatteryDeviceEnumerationResult EnumerateDevices() => Enumeration;

    public IBatteryDeviceHandle? OpenDevice(string devicePath)
    {
        OpenCount++;
        return Device;
    }
}

internal sealed class FakeBatteryDevice : IBatteryDeviceHandle
{
    public BatteryInformationRecord Information { get; set; } = new()
    {
        Capabilities = 0,
        DesignedCapacity = 56000,
        FullChargedCapacity = 49000,
        CycleCount = 214
    };

    public string? DeviceName { get; set; } = "Simulated Battery";

    public string? ManufactureName { get; set; } = "HostAgent Labs";

    public string? SerialNumber { get; set; } = "SN-001";

    public string? UniqueId { get; set; } = "UNIQUE-001";

    public uint InitialTag { get; set; } = 0x1234;

    public uint? FinalTag { get; set; }

    public bool ChangeTagAfterFirstIdentityQuery { get; set; }

    public bool FailInformationQuery { get; set; }

    public void UpdateInformation(Func<BatteryInformationRecord, BatteryInformationRecord> update) => Information = update(Information);

    public bool SawTagChange { get; private set; }

    public int TagQueries { get; private set; }

    public List<uint> RequestedLevels { get; } = [];

    public List<uint> RequestedTags { get; } = [];

    public uint? LastTagTimeoutMilliseconds { get; private set; }

    private uint _currentTag;

    public static FakeBatteryDevice Valid() => new();

    public bool TryQueryTag(uint timeoutMilliseconds, out uint tag, out uint error)
    {
        LastTagTimeoutMilliseconds = timeoutMilliseconds;
        TagQueries++;
        if (TagQueries == 1)
            _currentTag = InitialTag;
        else if (FinalTag is not null)
            _currentTag = FinalTag.Value;
        else if (ChangeTagAfterFirstIdentityQuery)
            _currentTag = 0x5678;

        tag = _currentTag;
        error = 0;
        return tag != 0;
    }

    public bool TryQueryInformation(uint tag, uint informationLevel, byte[] buffer, out int bytesReturned, out uint error)
    {
        bytesReturned = 0;
        error = 0;
        if (tag != _currentTag)
        {
            error = BatteryNativeConstants.ErrorNoSuchDevice;
            return false;
        }

        RequestedLevels.Add(informationLevel);
        RequestedTags.Add(tag);

        if (informationLevel == 0)
        {
            if (FailInformationQuery)
            {
                error = BatteryNativeConstants.ErrorGenFailure;
                return false;
            }

            var bytes = new byte[Marshal.SizeOf<BatteryInformationRecord>()];
            var info = Information;
            MemoryMarshal.Write(bytes, in info);
            Buffer.BlockCopy(bytes, 0, buffer, 0, bytes.Length);
            bytesReturned = bytes.Length;
            return true;
        }

        if (ChangeTagAfterFirstIdentityQuery && informationLevel is 6 or 8 or 7)
        {
            SawTagChange = true;
            _currentTag = 0x5678;
            error = BatteryNativeConstants.ErrorNoSuchDevice;
            return false;
        }

        var value = informationLevel switch
        {
            4 => DeviceName,
            6 => ManufactureName,
            8 => SerialNumber,
            7 => UniqueId,
            _ => null
        };
        if (value is null)
        {
            error = BatteryNativeConstants.ErrorGenFailure;
            return false;
        }

        var encoded = Encoding.Unicode.GetBytes(value + "\0");
        var length = Math.Min(encoded.Length, buffer.Length);
        Buffer.BlockCopy(encoded, 0, buffer, 0, length);
        bytesReturned = length;
        return true;
    }

    public void Dispose()
    {
    }
}
