using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Providers.Live;
using Xunit;

namespace HostAgent.DeviceControlCenter.Tests;

public sealed class PeripheralMonitorRegressionTests
{
    [Fact]
    public void DevPropTypeFileTime_MatchesWindowsSdkIndependentValue()
    {
        Assert.Equal(0x00000010u, WindowsPeripheralNative.DevPropTypeFileTime);
        Assert.Equal(new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"), WindowsPeripheralNative.DriverDateKey.FormatId);
        Assert.Equal(2u, WindowsPeripheralNative.DriverDateKey.PropertyId);
    }

    [Fact]
    public void DisplayTechnologyConstants_MatchWindowsSdkIndependentValues()
    {
        Assert.Equal(-1, WindowsMonitorProvider.TechnologyOther);
        Assert.Equal(0, WindowsMonitorProvider.TechnologyHd15);
        Assert.Equal(1, WindowsMonitorProvider.TechnologySVideo);
        Assert.Equal(2, WindowsMonitorProvider.TechnologyCompositeVideo);
        Assert.Equal(3, WindowsMonitorProvider.TechnologyComponentVideo);
        Assert.Equal(4, WindowsMonitorProvider.TechnologyDvi);
        Assert.Equal(5, WindowsMonitorProvider.TechnologyHdmi);
        Assert.Equal(6, WindowsMonitorProvider.TechnologyLvds);
        Assert.Equal(8, WindowsMonitorProvider.TechnologyDJpn);
        Assert.Equal(9, WindowsMonitorProvider.TechnologySdi);
        Assert.Equal(10, WindowsMonitorProvider.TechnologyDisplayPortExternal);
        Assert.Equal(11, WindowsMonitorProvider.TechnologyDisplayPortEmbedded);
        Assert.Equal(12, WindowsMonitorProvider.TechnologyUdiExternal);
        Assert.Equal(13, WindowsMonitorProvider.TechnologyUdiEmbedded);
        Assert.Equal(14, WindowsMonitorProvider.TechnologySdtvDongle);
        Assert.Equal(15, WindowsMonitorProvider.TechnologyMiracast);
        Assert.Equal(16, WindowsMonitorProvider.TechnologyIndirectWired);
        Assert.Equal(17, WindowsMonitorProvider.TechnologyIndirectVirtual);
        Assert.Equal(18, WindowsMonitorProvider.TechnologyDisplayPortUsbTunnel);
        Assert.Equal(-2147483648, WindowsMonitorProvider.TechnologyInternal);
    }

    [Theory]
    [InlineData(-1, MonitorConnectionType.Unknown)]
    [InlineData(0, MonitorConnectionType.Vga)]
    [InlineData(1, MonitorConnectionType.Unknown)]
    [InlineData(2, MonitorConnectionType.Unknown)]
    [InlineData(3, MonitorConnectionType.Unknown)]
    [InlineData(4, MonitorConnectionType.Dvi)]
    [InlineData(5, MonitorConnectionType.Hdmi)]
    [InlineData(6, MonitorConnectionType.Internal)]
    [InlineData(7, MonitorConnectionType.Unknown)]
    [InlineData(8, MonitorConnectionType.Unknown)]
    [InlineData(9, MonitorConnectionType.Unknown)]
    [InlineData(10, MonitorConnectionType.DisplayPort)]
    [InlineData(11, MonitorConnectionType.Internal)]
    [InlineData(12, MonitorConnectionType.DisplayPort)]
    [InlineData(13, MonitorConnectionType.Internal)]
    [InlineData(14, MonitorConnectionType.Unknown)]
    [InlineData(15, MonitorConnectionType.Miracast)]
    [InlineData(16, MonitorConnectionType.Indirect)]
    [InlineData(17, MonitorConnectionType.Indirect)]
    [InlineData(18, MonitorConnectionType.Usb)]
    [InlineData(19, MonitorConnectionType.Unknown)]
    [InlineData(-2147483648, MonitorConnectionType.Internal)]
    public void MapConnectionType_UsesDocumentedWindowsSdkValues(int technology, MonitorConnectionType expected)
    {
        Assert.Equal(expected, WindowsMonitorProvider.MapConnectionType(technology));
    }

    [Fact]
    public void IndirectWired_IsNotWirelessDock_AndEmbeddedConnectorsAreNotExternal()
    {
        Assert.Equal(MonitorConnectionType.Indirect, WindowsMonitorProvider.MapConnectionType(16));
        Assert.NotEqual(MonitorConnectionType.WirelessDock, WindowsMonitorProvider.MapConnectionType(16));

        Assert.Equal(MonitorConnectionType.Internal, WindowsMonitorProvider.MapConnectionType(6));
        Assert.Equal(MonitorConnectionType.Internal, WindowsMonitorProvider.MapConnectionType(11));
        Assert.Equal(MonitorConnectionType.Internal, WindowsMonitorProvider.MapConnectionType(13));
        Assert.Equal(MonitorConnectionType.Internal, WindowsMonitorProvider.MapConnectionType(-2147483648));
    }

    [Fact]
    public void ProjectionTarget_AndPhysicalDisplay_AreClassifiedSeparately()
    {
        Assert.True(WindowsMonitorProvider.IsProjectionTargetTechnology(15));
        Assert.False(WindowsMonitorProvider.IsPhysicalOutputTechnology(15));

        Assert.False(WindowsMonitorProvider.IsProjectionTargetTechnology(16));
        Assert.False(WindowsMonitorProvider.IsPhysicalOutputTechnology(16));
        Assert.False(WindowsMonitorProvider.IsProjectionTargetTechnology(17));
        Assert.False(WindowsMonitorProvider.IsPhysicalOutputTechnology(17));

        Assert.True(WindowsMonitorProvider.IsPhysicalOutputTechnology(5));
        Assert.True(WindowsMonitorProvider.IsPhysicalOutputTechnology(11));
    }
}
