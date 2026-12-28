using System.Runtime.InteropServices;
using HostAgent.PowerDiagnostics.Native;
using HostAgent.PowerDiagnostics.Providers;
using Xunit;

namespace HostAgent.PowerDiagnostics.Tests;

public sealed class PowerCapabilitiesAbiTests
{
    [Fact]
    public void Power_capabilities_layout_matches_winnt_h_on_current_architecture()
    {
        if (!System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows)) return; if (!Environment.Is64BitProcess)
        {
            // The native layout is identical on x86 and x64 (no pointer-sized members).
            Assert.Equal(76, Marshal.SizeOf<PowerNativeMethods.PowerCapabilities>());
            return;
        }

        Assert.Equal(76, Marshal.SizeOf<PowerNativeMethods.PowerCapabilities>());
    }

    [Fact]
    public void Battery_reporting_scale_is_two_dwords()
    {
        Assert.Equal(8, Marshal.SizeOf<PowerNativeMethods.BatteryReportingScale>());
        Assert.Equal(0, Marshal.OffsetOf<PowerNativeMethods.BatteryReportingScale>(nameof(PowerNativeMethods.BatteryReportingScale.Granularity)).ToInt32());
        Assert.Equal(4, Marshal.OffsetOf<PowerNativeMethods.BatteryReportingScale>(nameof(PowerNativeMethods.BatteryReportingScale.Capacity)).ToInt32());
    }

    [Fact]
    public void Battery_scale_array_offsets_are_24_bytes()
    {
        Assert.Equal(32, Marshal.OffsetOf<PowerNativeMethods.PowerCapabilities>(nameof(PowerNativeMethods.PowerCapabilities.BatteryScale0)).ToInt32());
        Assert.Equal(40, Marshal.OffsetOf<PowerNativeMethods.PowerCapabilities>(nameof(PowerNativeMethods.PowerCapabilities.BatteryScale1)).ToInt32());
        Assert.Equal(48, Marshal.OffsetOf<PowerNativeMethods.PowerCapabilities>(nameof(PowerNativeMethods.PowerCapabilities.BatteryScale2)).ToInt32());
        Assert.Equal(56, Marshal.OffsetOf<PowerNativeMethods.PowerCapabilities>(nameof(PowerNativeMethods.PowerCapabilities.AcOnLineWake)).ToInt32());
    }

    [Fact]
    public void Boolean_and_spare_fields_have_expected_offsets()
    {
        Assert.Equal(0, Marshal.OffsetOf<PowerNativeMethods.PowerCapabilities>(nameof(PowerNativeMethods.PowerCapabilities.PowerButtonPresent)).ToInt32());
        Assert.Equal(17, Marshal.OffsetOf<PowerNativeMethods.PowerCapabilities>(nameof(PowerNativeMethods.PowerCapabilities.FastSystemS4)).ToInt32());
        Assert.Equal(18, Marshal.OffsetOf<PowerNativeMethods.PowerCapabilities>(nameof(PowerNativeMethods.PowerCapabilities.Hiberboot)).ToInt32());
        Assert.Equal(22, Marshal.OffsetOf<PowerNativeMethods.PowerCapabilities>(nameof(PowerNativeMethods.PowerCapabilities.HiberFileType)).ToInt32());
        Assert.Equal(23, Marshal.OffsetOf<PowerNativeMethods.PowerCapabilities>(nameof(PowerNativeMethods.PowerCapabilities.AoAcConnectivitySupported)).ToInt32());
        Assert.Equal(24, Marshal.OffsetOf<PowerNativeMethods.PowerCapabilities>(nameof(PowerNativeMethods.PowerCapabilities.Spare3a)).ToInt32());
        Assert.Equal(30, Marshal.OffsetOf<PowerNativeMethods.PowerCapabilities>(nameof(PowerNativeMethods.PowerCapabilities.SystemBatteriesPresent)).ToInt32());
        Assert.Equal(31, Marshal.OffsetOf<PowerNativeMethods.PowerCapabilities>(nameof(PowerNativeMethods.PowerCapabilities.BatteriesAreShortTerm)).ToInt32());
    }

    [Fact]
    public void Fast_system_s4_and_hiberboot_are_separate_flags()
    {
        var caps = new PowerNativeMethods.PowerCapabilities { FastSystemS4 = 1, Hiberboot = 0 };
        Assert.Equal(1, caps.FastSystemS4);
        Assert.Equal(0, caps.Hiberboot);

        caps = new PowerNativeMethods.PowerCapabilities { FastSystemS4 = 0, Hiberboot = 1 };
        Assert.Equal(0, caps.FastSystemS4);
        Assert.Equal(1, caps.Hiberboot);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Native_fast_system_s4_maps_to_hybrid_sleep_not_fast_startup(bool fastSystemS4, bool hiberboot)
    {
        var caps = new PowerNativeMethods.PowerCapabilities
        {
            FastSystemS4 = fastSystemS4 ? (byte)1 : (byte)0,
            Hiberboot = hiberboot ? (byte)1 : (byte)0
        };

        var mapped = WindowsPowerDataProvider.MapCapabilities(caps);

        Assert.Equal(fastSystemS4, mapped.HybridSleepSupported);
        Assert.Equal(hiberboot, mapped.Hiberboot);
    }
}
