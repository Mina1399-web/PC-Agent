using System;
using HostAgent.DeviceControlCenter.Localization;
using HostAgent.DeviceControlCenter.Services;

namespace HostAgent.Desktop;

public partial class MainWindow
{
    private DeviceCenterWindow? _deviceCenterWindow;

    private void OpenDeviceCenter()
    {
        if (_deviceCenterWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }

        var service = DeviceCenterService.CreateLive();
        var localization = new DeviceCenterLocalization(
            DeviceCenterLocalization.ResolveWindowsLanguage(Localization.Culture));
        var window = new DeviceCenterWindow(service.GetSnapshotAsync, localization) { Owner = this };
        _deviceCenterWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_deviceCenterWindow, window)) _deviceCenterWindow = null;
        };
        window.Show();
    }
}
