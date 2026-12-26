using System.Runtime.InteropServices;

namespace HostAgent.PowerDiagnostics.Native;

internal interface IPowerControlNativeApi
{
    uint GetActiveScheme(out Guid? schemeGuid);

    uint EnumerateSchemes(uint index, out Guid schemeGuid);

    uint ReadFriendlyName(Guid schemeGuid, out string? friendlyName);

    uint ReadValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, bool isAc, out uint value);

    uint WriteValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, bool isAc, uint value);

    uint SetActiveScheme(Guid schemeGuid);
}

internal sealed class PowerControlNativeAdapter : IPowerControlNativeApi
{
    internal const uint ErrorSuccess = 0;
    internal const uint ErrorMoreData = 234;
    internal const uint ErrorNoMoreItems = 259;
    internal const uint AccessScheme = 16;

    internal static readonly PowerControlNativeAdapter Instance = new();

    public uint GetActiveScheme(out Guid? schemeGuid)
    {
        var result = PowerNativeMethods.PowerGetActiveScheme(IntPtr.Zero, out var pointer);
        if (result != PowerNativeMethods.ErrorSuccess || pointer == IntPtr.Zero)
        {
            if (pointer != IntPtr.Zero)
                PowerNativeMethods.LocalFree(pointer);
            schemeGuid = null;
            return result == PowerNativeMethods.ErrorSuccess ? PowerNativeMethods.NoActiveScheme : result;
        }

        try
        {
            schemeGuid = Marshal.PtrToStructure<Guid>(pointer);
            return PowerNativeMethods.ErrorSuccess;
        }
        finally
        {
            PowerNativeMethods.LocalFree(pointer);
        }
    }

    public uint EnumerateSchemes(uint index, out Guid schemeGuid)
    {
        var buffer = new byte[16];
        var size = (uint)buffer.Length;
        var result = PowerNativeMethods.PowerEnumerate(
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, AccessScheme, index, buffer, ref size);
        if (result == ErrorMoreData || (result == PowerNativeMethods.ErrorSuccess && size > buffer.Length))
        {
            size = 16;
            result = PowerNativeMethods.PowerEnumerate(
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, AccessScheme, index, buffer, ref size);
        }

        if (result == PowerNativeMethods.ErrorSuccess && size == 0)
        {
            schemeGuid = Guid.Empty;
            return ErrorNoMoreItems;
        }

        schemeGuid = result == PowerNativeMethods.ErrorSuccess ? new Guid(buffer) : Guid.Empty;
        return result;
    }

    public uint ReadFriendlyName(Guid schemeGuid, out string? friendlyName)
    {
        friendlyName = null;
        uint size = 0;
        var result = PowerNativeMethods.PowerReadFriendlyName(
            IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size);
        if ((result != PowerNativeMethods.ErrorSuccess && result != ErrorMoreData) || size == 0 || size > 4096)
            return result == PowerNativeMethods.ErrorSuccess ? ErrorMoreData : result;

        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            result = PowerNativeMethods.PowerReadFriendlyName(
                IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, buffer, ref size);
            if (result != PowerNativeMethods.ErrorSuccess)
                return result;

            var name = Marshal.PtrToStringUni(buffer);
            friendlyName = string.IsNullOrWhiteSpace(name) ? null : name;
            return PowerNativeMethods.ErrorSuccess;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public uint ReadValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, bool isAc, out uint value)
    {
        var scheme = schemeGuid;
        var group = subGroupGuid;
        var setting = settingGuid;
        return isAc
            ? PowerNativeMethods.PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref group, ref setting, out value)
            : PowerNativeMethods.PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref group, ref setting, out value);
    }

    public uint WriteValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, bool isAc, uint value)
    {
        var scheme = schemeGuid;
        var group = subGroupGuid;
        var setting = settingGuid;
        return isAc
            ? PowerNativeMethods.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref group, ref setting, value)
            : PowerNativeMethods.PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref group, ref setting, value);
    }

    public uint SetActiveScheme(Guid schemeGuid)
    {
        var scheme = schemeGuid;
        return PowerNativeMethods.PowerSetActiveScheme(IntPtr.Zero, ref scheme);
    }
}