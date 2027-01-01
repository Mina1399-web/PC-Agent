using System;
using System.Threading;
using HostAgent.DeviceControlCenter.Localization;
using HostAgent.DeviceControlCenter.Services;

namespace HostAgent.Desktop;

public partial class MainWindow
{
    private DeviceCenterWindow? _deviceCenterWindow;

    // Called only on the permission contract's native worker. Ask the authenticated
    // ViewPipe for a new policy observation at every gate; never use cached UI
    // state, and require explicit fields rather than default bool values.
    private bool ReadFreshPrinterPolicy()
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var status = _controller.ReadAsync<PrinterPolicyStatus>("overview", new { }, timeout.Token)
                .AsTask().WaitAsync(timeout.Token).GetAwaiter().GetResult();
            return IsPrinterPolicyApproved(status, DateTimeOffset.UtcNow);
        }
        catch { return false; }
    }

    internal static bool IsPrinterPolicyApproved(PrinterPolicyStatus? status, DateTimeOffset now) =>
        status is { Mode: "Confirmation", ReadOnly: false, KillSwitch: false, Degraded: not null, PrinterControlReady: true, GeneratedAtUtc: { } generated } &&
        generated != default && generated <= now && now - generated <= TimeSpan.FromSeconds(30);

    internal sealed record PrinterPolicyStatus(DateTimeOffset? GeneratedAtUtc, string? Mode,
        bool? ReadOnly, bool? KillSwitch, bool? Degraded, bool? PrinterControlReady = null);


    private void OpenDeviceCenter()
    {
        if (_deviceCenterWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }

        var service = DeviceCenterService.CreateLive();
        var printerJobs = PrinterJobControl.CreateWindows(ReadFreshPrinterPolicy);
        var localization = new DeviceCenterLocalization(
            DeviceCenterLocalization.ResolveWindowsLanguage(Localization.Culture));
        var actions = new DeviceCenterWindowActions(
            service.Audio.OpenSoundSettingsAsync,
            service.Audio.SetEndpointMuteAsync,
            prompt => Messages.Show(this, prompt, T("Confirm"),
                System.Windows.MessageBoxButton.OKCancel, System.Windows.MessageBoxImage.Warning) ==
                System.Windows.MessageBoxResult.OK,
            service.Bluetooth.OpenSettingsAsync,
            token => service.Printers.OpenPrinterSettingsAsync(null, token),
            service.Monitors.OpenDisplaySettingsAsync,
            service.Monitors.OpenDisplaySwitchAsync,
            token => service.Peripherals.OpenDeviceSettingsAsync(null, token),
            service.Audio.SetEndpointVolumeAsync,
            prompt => Messages.Show(this, prompt, T("Confirm"),
                System.Windows.MessageBoxButton.OKCancel, System.Windows.MessageBoxImage.Warning) ==
                System.Windows.MessageBoxResult.OK,
            SetBluetoothRadio: service.Bluetooth.SetRadioAsync,
            ConfirmBluetoothRadio: prompt => Messages.Show(this, prompt, T("Confirm"),
                System.Windows.MessageBoxButton.OKCancel, System.Windows.MessageBoxImage.Warning) ==
                System.Windows.MessageBoxResult.OK,
            PreparePrinterJob: printerJobs.PrepareAsync,
            ConfirmPrinterJob: prompt => Messages.Show(this, prompt, T("Confirm"),
                System.Windows.MessageBoxButton.OKCancel, System.Windows.MessageBoxImage.Warning) ==
                System.Windows.MessageBoxResult.OK);
        var window = new DeviceCenterWindow(service.GetSnapshotAsync, localization, actions) { Owner = this };
        _deviceCenterWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_deviceCenterWindow, window)) _deviceCenterWindow = null;
        };
        window.Show();
    }
}
