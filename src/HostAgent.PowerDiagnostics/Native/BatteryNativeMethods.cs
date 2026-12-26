using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HostAgent.PowerDiagnostics.Native;

internal interface IBatteryNativeApi
{
    BatteryDeviceEnumerationResult EnumerateDevices();

    IBatteryDeviceHandle? OpenDevice(string devicePath);
}

internal sealed record BatteryDeviceEnumerationResult(bool Succeeded, IReadOnlyList<string> DevicePaths, uint Error);

internal interface IBatteryDeviceHandle : IDisposable
{
    bool TryQueryTag(uint timeoutMilliseconds, out uint tag, out uint error);

    bool TryQueryInformation(uint tag, uint informationLevel, byte[] buffer, out int bytesReturned, out uint error);
}

internal static class BatteryNativeConstants
{
    internal const uint IoctlBatteryQueryTag = 0x294040;
    internal const uint IoctlBatteryQueryInformation = 0x294044;
    internal const uint IoctlBatteryQueryStatus = 0x29404C;

    internal const uint BatteryInformation = 0;
    internal const uint BatteryGranularityInformation = 1;
    internal const uint BatteryTemperature = 2;
    internal const uint BatteryEstimatedTime = 3;
    internal const uint BatteryDeviceName = 4;
    internal const uint BatteryManufactureDate = 5;
    internal const uint BatteryManufactureName = 6;
    internal const uint BatteryUniqueId = 7;
    internal const uint BatterySerialNumber = 8;

    internal const uint BatteryCapacityRelative = 0x40000000;
    internal const uint BatteryUnknownCapacity = 0xFFFFFFFF;
    internal const uint BatteryUnknownTime = 0xFFFFFFFF;
    internal const uint BatteryUnknownVoltage = 0xFFFFFFFF;
    internal const int BatteryUnknownRate = unchecked((int)0x80000000);

    internal const uint ErrorSuccess = 0;
    internal const uint ErrorInsufficientBuffer = 122;
    internal const uint ErrorNoMoreItems = 259;
    internal const uint ErrorNoSuchDevice = 433;
    internal const uint ErrorGenFailure = 31;

    internal const uint DigcfPresent = 0x00000002;
    internal const uint DigcfDeviceInterface = 0x00000010;
    internal const uint GenericRead = 0x80000000;
    internal const uint GenericWrite = 0x40000000;
    internal const uint FileShareRead = 0x00000001;
    internal const uint FileShareWrite = 0x00000002;
    internal const uint OpenExisting = 3;

    internal static Guid BatteryInterfaceGuid => new("72631e54-78a4-11d0-bcf7-00aa00b7b32a");
}

[StructLayout(LayoutKind.Sequential)]
internal struct BatteryQueryInformation
{
    public uint BatteryTag;
    public uint InformationLevel;
    public int AtRate;
}

[StructLayout(LayoutKind.Sequential)]
internal struct BatteryInformationRecord
{
    public uint Capabilities;
    public byte Technology;
    public byte Reserved0;
    public byte Reserved1;
    public byte Reserved2;
    public byte Chemistry0;
    public byte Chemistry1;
    public byte Chemistry2;
    public byte Chemistry3;
    public uint DesignedCapacity;
    public uint FullChargedCapacity;
    public uint DefaultAlert1;
    public uint DefaultAlert2;
    public uint CriticalBias;
    public uint CycleCount;
}

[StructLayout(LayoutKind.Sequential)]
internal struct BatteryWaitStatus
{
    public uint BatteryTag;
    public uint Timeout;
    public uint PowerState;
    public uint LowCapacity;
    public uint HighCapacity;
}

[StructLayout(LayoutKind.Sequential)]
internal struct BatteryStatusRecord
{
    public uint PowerState;
    public uint Capacity;
    public uint Voltage;
    public int Rate;
}

[StructLayout(LayoutKind.Sequential)]
internal struct SpDeviceInterfaceData
{
    public uint Size;
    public Guid InterfaceClassGuid;
    public uint Flags;
    public IntPtr Reserved;
}

internal sealed class BatteryNativeAdapter : IBatteryNativeApi
{
    internal static readonly BatteryNativeAdapter Instance = new();

    public BatteryDeviceEnumerationResult EnumerateDevices()
    {
        var interfaceGuid = BatteryNativeConstants.BatteryInterfaceGuid;
        var deviceInfoSet = SetupDiGetClassDevs(
            ref interfaceGuid,
            null,
            IntPtr.Zero,
            BatteryNativeConstants.DigcfPresent | BatteryNativeConstants.DigcfDeviceInterface);
        if (deviceInfoSet == IntPtr.Zero || deviceInfoSet == new IntPtr(-1))
        {
            var error = (uint)Marshal.GetLastWin32Error();
            if (deviceInfoSet == new IntPtr(-1))
                SetupDiDestroyDeviceInfoList(deviceInfoSet);
            return new BatteryDeviceEnumerationResult(false, [], error == 0 ? BatteryNativeConstants.ErrorGenFailure : error);
        }

        var paths = new List<string>();
        try
        {
            for (uint index = 0; ; index++)
            {
                var interfaceData = new SpDeviceInterfaceData { Size = (uint)Marshal.SizeOf<SpDeviceInterfaceData>() };
                if (!SetupDiEnumDeviceInterfaces(deviceInfoSet, IntPtr.Zero, ref interfaceGuid, index, ref interfaceData))
                {
                    var error = (uint)Marshal.GetLastWin32Error();
                    if (error == BatteryNativeConstants.ErrorNoMoreItems)
                        return new BatteryDeviceEnumerationResult(true, paths, BatteryNativeConstants.ErrorSuccess);
                    return new BatteryDeviceEnumerationResult(false, paths, error == 0 ? BatteryNativeConstants.ErrorGenFailure : error);
                }

                if (!TryGetInterfacePath(deviceInfoSet, ref interfaceData, out var path, out var pathError))
                    return new BatteryDeviceEnumerationResult(false, paths, pathError);
                if (!string.IsNullOrWhiteSpace(path))
                    paths.Add(path);
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(deviceInfoSet);
        }
    }

    public IBatteryDeviceHandle? OpenDevice(string devicePath)
    {
        var handle = CreateFileW(
            devicePath,
            BatteryNativeConstants.GenericRead | BatteryNativeConstants.GenericWrite,
            BatteryNativeConstants.FileShareRead | BatteryNativeConstants.FileShareWrite,
            IntPtr.Zero,
            BatteryNativeConstants.OpenExisting,
            0,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }

        return new BatteryDeviceHandle(handle);
    }

    private static bool TryGetInterfacePath(IntPtr deviceInfoSet, ref SpDeviceInterfaceData interfaceData, out string path, out uint error)
    {
        path = string.Empty;
        error = BatteryNativeConstants.ErrorSuccess;
        SetupDiGetDeviceInterfaceDetail(deviceInfoSet, ref interfaceData, IntPtr.Zero, 0, out var requiredSize, IntPtr.Zero);
        var firstError = (uint)Marshal.GetLastWin32Error();
        if (requiredSize == 0 || (firstError != BatteryNativeConstants.ErrorInsufficientBuffer && firstError != BatteryNativeConstants.ErrorSuccess))
        {
            error = firstError == 0 ? BatteryNativeConstants.ErrorGenFailure : firstError;
            return false;
        }

        var buffer = Marshal.AllocHGlobal((int)requiredSize);
        try
        {
            // cbSize is 6 on x86 and 8 on x64; DevicePath starts at offset 4 on both.
            var detailSize = (uint)(IntPtr.Size == 8 ? 8 : 6);
            Marshal.WriteInt32(buffer, (int)detailSize);
            if (!SetupDiGetDeviceInterfaceDetail(deviceInfoSet, ref interfaceData, buffer, requiredSize, out _, IntPtr.Zero))
            {
                error = (uint)Marshal.GetLastWin32Error();
                if (error == 0)
                    error = BatteryNativeConstants.ErrorGenFailure;
                return false;
            }

            path = Marshal.PtrToStringUni(buffer + 4) ?? string.Empty;
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(
        ref Guid classGuid,
        string? enumerator,
        IntPtr hwndParent,
        uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr deviceInfoSet,
        IntPtr deviceInfoData,
        ref Guid interfaceClassGuid,
        uint memberIndex,
        ref SpDeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(
        IntPtr deviceInfoSet,
        ref SpDeviceInterfaceData deviceInterfaceData,
        IntPtr deviceInterfaceDetailData,
        uint deviceInterfaceDetailDataSize,
        out uint requiredSize,
        IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint controlCode,
        byte[]? inBuffer,
        uint inBufferSize,
        byte[]? outBuffer,
        uint outBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);

    private sealed class BatteryDeviceHandle : IBatteryDeviceHandle
    {
        private readonly SafeFileHandle _handle;

        public BatteryDeviceHandle(SafeFileHandle handle) => _handle = handle;

        public bool TryQueryTag(uint timeoutMilliseconds, out uint tag, out uint error)
        {
            var input = new byte[sizeof(uint)];
            BitConverter.TryWriteBytes(input, timeoutMilliseconds);
            var output = new byte[sizeof(uint)];
            if (!DeviceIoControl(_handle, BatteryNativeConstants.IoctlBatteryQueryTag, input, (uint)input.Length, output, (uint)output.Length, out var returned, IntPtr.Zero)
                || returned < sizeof(uint))
            {
                tag = 0;
                error = (uint)Marshal.GetLastWin32Error();
                if (error == 0)
                    error = BatteryNativeConstants.ErrorGenFailure;
                return false;
            }

            tag = BitConverter.ToUInt32(output, 0);
            error = BatteryNativeConstants.ErrorSuccess;
            return tag != 0;
        }

        public bool TryQueryInformation(uint tag, uint informationLevel, byte[] buffer, out int bytesReturned, out uint error)
        {
            var input = new BatteryQueryInformation
            {
                BatteryTag = tag,
                InformationLevel = informationLevel,
                AtRate = 0
            };
            var inputBytes = new byte[Marshal.SizeOf<BatteryQueryInformation>()];
            MemoryMarshal.Write(inputBytes, in input);
            if (!DeviceIoControl(_handle, BatteryNativeConstants.IoctlBatteryQueryInformation, inputBytes, (uint)inputBytes.Length, buffer, (uint)buffer.Length, out var returned, IntPtr.Zero))
            {
                bytesReturned = 0;
                error = (uint)Marshal.GetLastWin32Error();
                if (error == 0)
                    error = BatteryNativeConstants.ErrorGenFailure;
                return false;
            }

            bytesReturned = (int)Math.Min(returned, (uint)buffer.Length);
            error = BatteryNativeConstants.ErrorSuccess;
            return bytesReturned > 0;
        }

        public void Dispose() => _handle.Dispose();
    }
}
