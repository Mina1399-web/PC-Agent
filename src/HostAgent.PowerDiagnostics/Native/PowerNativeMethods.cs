using System.Runtime.InteropServices;

namespace HostAgent.PowerDiagnostics.Native;

internal static class PowerNativeMethods
{
    internal const uint ErrorSuccess = 0;
    internal const uint NoActiveScheme = 2;

    [StructLayout(LayoutKind.Sequential)]
    internal struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BatteryReportingScale
    {
        public uint Granularity;
        public uint Capacity;
    }

    // Exact winnt.h layout of SYSTEM_POWER_CAPABILITIES (all BOOLEAN fields are 1 byte,
    // followed by 6 spare bytes and BATTERY_REPORTING_SCALE[3], then 5 SYSTEM_POWER_STATE values).
    [StructLayout(LayoutKind.Sequential)]
    internal struct PowerCapabilities
    {
        public byte PowerButtonPresent;
        public byte SleepButtonPresent;
        public byte LidPresent;
        public byte SystemS1;
        public byte SystemS2;
        public byte SystemS3;
        public byte SystemS4;
        public byte SystemS5;
        public byte HiberFilePresent;
        public byte FullWake;
        public byte VideoDimPresent;
        public byte ApmPresent;
        public byte UpsPresent;
        public byte ThermalControl;
        public byte ProcessorThrottle;
        public byte ProcessorMinThrottle;
        public byte ProcessorMaxThrottle;
        public byte FastSystemS4;
        public byte Hiberboot;
        public byte WakeAlarmPresent;
        public byte AoAc;
        public byte DiskSpinDown;
        public byte HiberFileType;
        public byte AoAcConnectivitySupported;
        public byte Spare3a;
        public byte Spare3b;
        public byte Spare3c;
        public byte Spare3d;
        public byte Spare3e;
        public byte Spare3f;
        public byte SystemBatteriesPresent;
        public byte BatteriesAreShortTerm;
        public BatteryReportingScale BatteryScale0;
        public BatteryReportingScale BatteryScale1;
        public BatteryReportingScale BatteryScale2;
        public uint AcOnLineWake;
        public uint SoftLidWake;
        public uint RtcWake;
        public uint MinDeviceWakeState;
        public uint DefaultLowLatencyWake;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    [DllImport("powrprof.dll")]
    internal static extern uint PowerGetActiveScheme(
        IntPtr userRootPowerKey,
        out IntPtr activePolicyGuid);

    [DllImport("kernel32.dll")]
    internal static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("powrprof.dll")]
    internal static extern uint PowerReadFriendlyName(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        IntPtr subGroupOfPowerSettingsGuid,
        IntPtr powerSettingGuid,
        IntPtr buffer,
        ref uint bufferSize);

    [DllImport("powrprof.dll")]
    internal static extern uint PowerReadACValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid,
        out uint acValueIndex);

    [DllImport("powrprof.dll")]
    internal static extern uint PowerReadDCValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid,
        out uint dcValueIndex);

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    internal static extern bool GetPwrCapabilities(out PowerCapabilities capabilities);

    [DllImport("powrprof.dll")]
    internal static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("powrprof.dll")]
    internal static extern uint PowerWriteACValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid,
        uint acValueIndex);

    [DllImport("powrprof.dll")]
    internal static extern uint PowerWriteDCValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid,
        uint dcValueIndex);

    [DllImport("powrprof.dll")]
    internal static extern uint PowerEnumerate(
        IntPtr rootPowerKey,
        IntPtr schemeGuid,
        IntPtr subGroupOfPowerSettingsGuid,
        uint accessFlags,
        uint index,
        byte[] buffer,
        ref uint bufferSize);

    internal static Guid SubSleep => new("238c9fa8-0aad-41ed-83f4-97be242c8f20");
    internal static Guid SubVideo => new("7516b95f-f776-4464-8c53-06167f40cc99");
    internal static Guid SleepIdleTimeout => new("29f6c1db-86da-48c5-9fdb-f2b67b1f44da");
    internal static Guid DisplayIdleTimeout => new("3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e");
}
