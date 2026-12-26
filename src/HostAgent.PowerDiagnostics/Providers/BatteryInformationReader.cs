using System.Runtime.InteropServices;
using System.Text;
using HostAgent.PowerDiagnostics.Models;
using HostAgent.PowerDiagnostics.Native;

namespace HostAgent.PowerDiagnostics.Providers;

internal static class BatteryInformationReader
{
    private const int StringBufferSize = 512;

    internal static BatteryHealthRaw Read() => Read(BatteryNativeAdapter.Instance);

    internal static BatteryHealthRaw Read(IBatteryNativeApi nativeApi)
    {
        ArgumentNullException.ThrowIfNull(nativeApi);

        var enumeration = nativeApi.EnumerateDevices();
        if (!enumeration.Succeeded)
            return Failed(0);

        if (enumeration.DevicePaths.Count == 0)
            return new BatteryHealthRaw(true, 0, false, null, null, null, null, null, false);

        if (enumeration.DevicePaths.Count > 1)
            return new BatteryHealthRaw(true, enumeration.DevicePaths.Count, false, null, null, null, null, null, false);

        using var device = nativeApi.OpenDevice(enumeration.DevicePaths[0]);
        if (device is null)
            return Failed(1);

        if (!device.TryQueryTag(0, out var tag, out _) || tag == 0)
            return Failed(1);

        var state = new QueryState(tag);
        if (!TryReadInformation(device, state, out var information))
            return Failed(1);

        var deviceName = TryReadString(device, BatteryNativeConstants.BatteryDeviceName, state);
        var manufacture = TryReadString(device, BatteryNativeConstants.BatteryManufactureName, state);
        var serialNumber = TryReadString(device, BatteryNativeConstants.BatterySerialNumber, state);
        var uniqueId = TryReadString(device, BatteryNativeConstants.BatteryUniqueId, state);

        var tagStillValid = device.TryQueryTag(0, out var finalTag, out _)
            && finalTag != 0
            && finalTag == state.InitialTag
            && state.Tag == state.InitialTag
            && !state.TagChanged
            && !state.IdentityMismatch;

        var identity = !string.IsNullOrWhiteSpace(uniqueId)
            ? uniqueId
            : !string.IsNullOrWhiteSpace(serialNumber)
                ? serialNumber
                : null;

        var relative = (information.Capabilities & BatteryNativeConstants.BatteryCapacityRelative) != 0;
        var sameBatteryVerified = tagStillValid
            && !relative
            && !string.IsNullOrWhiteSpace(identity);

        var designed = NormalizeCapacity(information.DesignedCapacity);
        var fullCharged = NormalizeCapacity(information.FullChargedCapacity);
        var cycles = NormalizeCycleCount(information.CycleCount);

        return new BatteryHealthRaw(
            true,
            1,
            sameBatteryVerified,
            deviceName,
            identity,
            designed,
            fullCharged,
            cycles,
            relative);
    }

    private static BatteryHealthRaw Failed(int deviceCount) =>
        new(false, deviceCount, false, null, null, null, null, null, false);

    private static bool TryReadInformation(IBatteryDeviceHandle device, QueryState state, out BatteryInformationRecord information)
    {
        information = default;
        var buffer = new byte[Marshal.SizeOf<BatteryInformationRecord>()];
        if (!TryQuery(device, BatteryNativeConstants.BatteryInformation, buffer, state, identityQuery: false, out var returned, out _))
            return false;
        if (returned < buffer.Length)
            return false;

        information = MemoryMarshal.Read<BatteryInformationRecord>(buffer);
        var validCapacity = information.DesignedCapacity is not (0 or BatteryNativeConstants.BatteryUnknownCapacity)
            && information.FullChargedCapacity is not (0 or BatteryNativeConstants.BatteryUnknownCapacity);
        var relative = (information.Capabilities & BatteryNativeConstants.BatteryCapacityRelative) != 0;
        if (!validCapacity || relative)
        {
            information.DesignedCapacity = BatteryNativeConstants.BatteryUnknownCapacity;
            information.FullChargedCapacity = BatteryNativeConstants.BatteryUnknownCapacity;
        }

        return true;
    }

    private static string? TryReadString(IBatteryDeviceHandle device, uint level, QueryState state)
    {
        var buffer = new byte[StringBufferSize];
        if (!TryQuery(device, level, buffer, state, identityQuery: true, out var returned, out _))
            return null;
        if (returned <= 0)
            return null;

        var length = Math.Min(returned, buffer.Length);
        if (length % 2 != 0)
            length--;
        if (length <= 0)
            return null;

        var value = Encoding.Unicode.GetString(buffer, 0, length).TrimEnd('\0');
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static bool TryQuery(
        IBatteryDeviceHandle device,
        uint informationLevel,
        byte[] buffer,
        QueryState state,
        bool identityQuery,
        out int bytesReturned,
        out uint error)
    {
        if (device.TryQueryInformation(state.Tag, informationLevel, buffer, out bytesReturned, out error))
            return true;

        if (error is not (BatteryNativeConstants.ErrorNoSuchDevice or BatteryNativeConstants.ErrorGenFailure))
            return false;

        if (!device.TryQueryTag(0, out var newTag, out _) || newTag == 0 || newTag == state.Tag)
            return false;

        if (identityQuery)
            state.IdentityMismatch = true;
        state.TagChanged = true;
        state.Tag = newTag;
        return device.TryQueryInformation(state.Tag, informationLevel, buffer, out bytesReturned, out error);
    }

    private static uint? NormalizeCapacity(uint value) =>
        value is 0 or BatteryNativeConstants.BatteryUnknownCapacity ? null : value;

    private static uint? NormalizeCycleCount(uint value) =>
        value is 0 or BatteryNativeConstants.BatteryUnknownCapacity ? null : value;

    private sealed class QueryState
    {
        public QueryState(uint tag)
        {
            InitialTag = tag;
            Tag = tag;
        }

        public uint InitialTag { get; }

        public uint Tag { get; set; }

        public bool TagChanged { get; set; }

        public bool IdentityMismatch { get; set; }
    }
}