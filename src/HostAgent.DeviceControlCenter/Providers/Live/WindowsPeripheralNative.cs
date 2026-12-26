using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HostAgent.DeviceControlCenter.Providers.Live;

internal static class WindowsPeripheralNative
{
    internal const int DeviceLimit = 1024;
    internal const uint DigcfPresent = 0x00000002;
    internal const uint DigcfAllClasses = 0x00000004;
    internal const uint SpdrpDeviceDesc = 0x00000000;
    internal const uint SpdrpService = 0x00000004;
    internal const uint SpdrpClass = 0x00000007;
    internal const uint SpdrpMfg = 0x0000000B;
    internal const uint SpdrpFriendlyName = 0x0000000C;
    internal const int ErrorAccessDenied = 5;
    internal const int ErrorNoMoreItems = 259;
    internal const uint CrSuccess = 0;
    internal const uint CrNoSuchDevNode = 13;
    internal const uint DnHasProblem = 0x00000400;
    private const uint DevPropTypeGuid = 0x0000000D;
    private const uint DevPropTypeString = 0x00000012;
    internal const uint DevPropTypeFileTime = 0x00000010;
    private const uint RegSz = 1;
    private const uint RegExpandSz = 2;
    private const int PropertyBufferSize = 4096;
    private const int GuidBufferSize = 16;
    private const int FileTimeBufferSize = 8;
    private const int InstanceIdBufferSize = 512;
    private const int DisplayNameLimit = 256;

    internal static readonly DevicePropertyKey ContainerIdKey = new(new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2);
    internal static readonly DevicePropertyKey DriverDateKey = new(new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"), 2);
    internal static readonly DevicePropertyKey DriverVersionKey = new(new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"), 3);
    internal static readonly DevicePropertyKey DriverProviderKey = new(new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"), 9);
    internal static readonly DevicePropertyKey ServiceKey = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 6);
    internal static readonly DevicePropertyKey EnumeratorNameKey = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 24);

    internal static DeviceSetHandle OpenDeviceSet(uint flags)
    {
        var handle = SetupDiGetClassDevsW(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, flags);
        if (handle.IsInvalid)
        {
            throw CreateException(Marshal.GetLastWin32Error());
        }

        return handle;
    }

    internal static bool TryEnumerateDevice(DeviceSetHandle set, uint index, ref DeviceInfoData info)
    {
        if (SetupDiEnumDeviceInfo(set, index, ref info))
        {
            return true;
        }

        var error = Marshal.GetLastWin32Error();
        if (error == ErrorNoMoreItems)
        {
            return false;
        }

        throw CreateException(error);
    }

    internal static Exception CreateException(int error) => error == ErrorAccessDenied
        ? new UnauthorizedAccessException("Access to device information was denied.")
        : new Win32Exception(error);

    internal static bool TryGetInstanceId(DeviceSetHandle set, ref DeviceInfoData info, out string instanceId)
    {
        var buffer = new StringBuilder(InstanceIdBufferSize);
        if (SetupDiGetDeviceInstanceIdW(set, ref info, buffer, (uint)buffer.Capacity, out var required) &&
            required > 1 &&
            required <= InstanceIdBufferSize)
        {
            instanceId = buffer.ToString();
            return true;
        }

        instanceId = string.Empty;
        return false;
    }

    internal static string? ReadRegistryString(DeviceSetHandle set, ref DeviceInfoData info, uint property)
    {
        var buffer = new byte[PropertyBufferSize];
        if (!SetupDiGetDeviceRegistryPropertyW(
                set,
                ref info,
                property,
                out var propertyType,
                buffer,
                (uint)buffer.Length,
                out var required) ||
            (propertyType != RegSz && propertyType != RegExpandSz) ||
            required < 2 ||
            required > PropertyBufferSize ||
            (required & 1) != 0)
        {
            return null;
        }

        return Sanitize(Encoding.Unicode.GetString(buffer, 0, (int)required));
    }

    internal static string? ReadDeviceString(DeviceSetHandle set, ref DeviceInfoData info, DevicePropertyKey key)
    {
        var buffer = new byte[PropertyBufferSize];
        if (!SetupDiGetDevicePropertyW(
                set,
                ref info,
                ref key,
                out var propertyType,
                buffer,
                (uint)buffer.Length,
                out var required,
                0) ||
            propertyType != DevPropTypeString ||
            required < 2 ||
            required > PropertyBufferSize ||
            (required & 1) != 0)
        {
            return null;
        }

        return Sanitize(Encoding.Unicode.GetString(buffer, 0, (int)required));
    }

    internal static Guid? ReadDeviceGuid(DeviceSetHandle set, ref DeviceInfoData info, DevicePropertyKey key)
    {
        var buffer = new byte[GuidBufferSize];
        if (!SetupDiGetDevicePropertyW(
                set,
                ref info,
                ref key,
                out var propertyType,
                buffer,
                (uint)buffer.Length,
                out var required,
                0) ||
            propertyType != DevPropTypeGuid ||
            required < GuidBufferSize)
        {
            return null;
        }

        return new Guid(buffer.AsSpan(0, GuidBufferSize));
    }

    internal static string? ReadDriverDate(DeviceSetHandle set, ref DeviceInfoData info)
    {
        var buffer = new byte[FileTimeBufferSize];
        var key = DriverDateKey;
        if (!SetupDiGetDevicePropertyW(
                set,
                ref info,
                ref key,
                out var propertyType,
                buffer,
                (uint)buffer.Length,
                out var required,
                0) ||
            propertyType != DevPropTypeFileTime ||
            required != FileTimeBufferSize)
        {
            return null;
        }

        var fileTime = BitConverter.ToInt64(buffer, 0);
        if (fileTime <= 0)
        {
            return null;
        }

        try
        {
            return DateTime.FromFileTimeUtc(fileTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    internal static uint QueryStatus(uint deviceInstance, out uint flags, out uint problem) =>
        CM_Get_DevNode_Status(out flags, out problem, deviceInstance, 0);

    internal static string? Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var builder = new StringBuilder(Math.Min(value.Length, DisplayNameLimit));
        var pendingSpace = false;
        foreach (var character in value)
        {
            if (char.IsControl(character) || char.IsWhiteSpace(character))
            {
                if (builder.Length > 0)
                {
                    pendingSpace = true;
                }

                continue;
            }

            if (pendingSpace && builder.Length < DisplayNameLimit)
            {
                builder.Append(' ');
            }

            pendingSpace = false;
            if (builder.Length >= DisplayNameLimit)
            {
                break;
            }

            builder.Append(character);
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DeviceInfoData
    {
        public uint Size;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DevicePropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;

        public DevicePropertyKey(Guid formatId, uint propertyId)
        {
            FormatId = formatId;
            PropertyId = propertyId;
        }
    }

    internal sealed class DeviceSetHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => SetupDiDestroyDeviceInfoList(handle);
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern DeviceSetHandle SetupDiGetClassDevsW(IntPtr classGuid, IntPtr enumerator, IntPtr parent, uint flags);

    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(DeviceSetHandle set, uint index, ref DeviceInfoData info);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInstanceIdW(
        DeviceSetHandle set,
        ref DeviceInfoData info,
        StringBuilder instanceId,
        uint instanceIdSize,
        out uint requiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(
        DeviceSetHandle set,
        ref DeviceInfoData info,
        uint property,
        out uint propertyType,
        [Out] byte[] propertyBuffer,
        uint bufferSize,
        out uint requiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDevicePropertyW(
        DeviceSetHandle set,
        ref DeviceInfoData info,
        ref DevicePropertyKey propertyKey,
        out uint propertyType,
        [Out] byte[] propertyBuffer,
        uint propertyBufferSize,
        out uint requiredSize,
        uint flags);

    [DllImport("setupapi.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint deviceInstance, uint flags);
}
