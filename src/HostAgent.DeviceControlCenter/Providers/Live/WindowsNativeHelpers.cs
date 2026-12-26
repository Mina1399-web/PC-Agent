using System.ComponentModel;
using System.Runtime.InteropServices;

namespace HostAgent.DeviceControlCenter.Providers.Live;

internal enum WindowsServiceState
{
    Running,
    Stopped,
    NotFound,
    AccessDenied,
    Unknown,
}

internal static class WindowsNativeHelpers
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const int ServiceRunning = 0x00000004;
    private const int ServiceStopped = 0x00000001;
    private const int ErrorAccessDenied = 5;
    private const int ErrorServiceDoesNotExist = 1060;
    private const int SmRemoteSession = 0x1000;

    public static WindowsServiceState QueryService(string serviceName)
    {
        var manager = OpenSCManagerW(IntPtr.Zero, IntPtr.Zero, ScManagerConnect);
        if (manager == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            return error == ErrorAccessDenied ? WindowsServiceState.AccessDenied : WindowsServiceState.Unknown;
        }

        try
        {
            var service = OpenServiceW(manager, serviceName, ServiceQueryStatus);
            if (service == IntPtr.Zero)
            {
                var error = Marshal.GetLastWin32Error();
                return error switch
                {
                    ErrorAccessDenied => WindowsServiceState.AccessDenied,
                    ErrorServiceDoesNotExist => WindowsServiceState.NotFound,
                    _ => WindowsServiceState.Unknown,
                };
            }

            try
            {
                var status = default(ServiceStatusProcess);
                if (!QueryServiceStatusEx(service, 0, ref status, (uint)Marshal.SizeOf<ServiceStatusProcess>(), out _))
                {
                    var error = Marshal.GetLastWin32Error();
                    return error == ErrorAccessDenied ? WindowsServiceState.AccessDenied : WindowsServiceState.Unknown;
                }

                return status.CurrentState switch
                {
                    ServiceRunning => WindowsServiceState.Running,
                    ServiceStopped => WindowsServiceState.Stopped,
                    _ => WindowsServiceState.Unknown,
                };
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    public static bool IsRemoteSession() => GetSystemMetrics(SmRemoteSession) != 0;

    public static bool IsAccessDenied(Exception exception) =>
        exception is UnauthorizedAccessException ||
        (exception is Win32Exception win32 && win32.NativeErrorCode == ErrorAccessDenied);

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
        public uint ProcessId;
        public uint ServiceFlags;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(IntPtr machineName, IntPtr databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr serviceControlManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatusEx(IntPtr service, int infoLevel, ref ServiceStatusProcess status, uint bufferSize, out uint bytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
