using System.Runtime.InteropServices;

namespace HostAgent.Infrastructure.Collectors;

// Metadata-only documented Windows TBS getter; no context, commands or identity data.
internal static partial class WindowsTbsDeviceInfoReader
{
    internal static uint? ReadVersion()
    {
        try
        {
            var info = new DeviceInfo();
            var result = GetDeviceInfo((uint)Marshal.SizeOf<DeviceInfo>(), ref info);
            return ProjectVersion(result, info.StructVersion, info.TpmVersion);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException
            or BadImageFormatException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    internal static uint? ProjectVersion(uint status, uint structureVersion, uint tpmVersion) =>
        status == 0 && structureVersion == 1 && tpmVersion is 1 or 2 ? tpmVersion : null;

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo
    {
        public uint StructVersion;
        public uint TpmVersion;
        public uint ReservedInterfaceType;
        public uint ReservedImplementationRevision;
    }

    [LibraryImport("tbs.dll", EntryPoint = "Tbsi_GetDeviceInfo")]
    private static partial uint GetDeviceInfo(uint size, ref DeviceInfo info);
}
