using System.Windows;
using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Services;

namespace DeviceControlCenter.Demo;

public partial class MainWindow
{
    private bool ConfirmLive(string messageKey, string? targetName = null) =>
        service.IsSimulated || Confirm(messageKey, targetName);

    private bool Confirm(string messageKey, string? targetName)
    {
        var message = T(messageKey);
        if (!string.IsNullOrWhiteSpace(targetName))
        {
            message += Environment.NewLine + Environment.NewLine + targetName;
        }

        return ConfirmDialog.Show(this, T("AppTitle"), message, T("CommonYes"), T("CommonNo"));
    }

    private async Task RunOperationAsync(string fallbackActionCode, Func<CancellationToken, Task<OperationResult>> action)
    {
        if (isExecutingOperation || isRefreshing || modeSwitching)
        {
            return;
        }

        isExecutingOperation = true;
        lastOperationResult = null;
        var cts = new CancellationTokenSource();
        operationCts = cts;
        UpdateBusyState();
        UpdateStatusBar();

        OperationResult result;
        try
        {
            result = await action(cts.Token);
        }
        catch (OperationCanceledException)
        {
            result = new OperationResult(OperationOutcome.Cancelled, fallbackActionCode, null, TimeProvider.System.GetUtcNow(), "OpCancelled");
        }
        catch (UnauthorizedAccessException)
        {
            result = new OperationResult(OperationOutcome.Failed, fallbackActionCode, null, TimeProvider.System.GetUtcNow(), "ErrAccessDenied");
        }
        catch (Exception)
        {
            result = new OperationResult(OperationOutcome.Failed, fallbackActionCode, null, TimeProvider.System.GetUtcNow(), "ErrApiFailure");
        }
        finally
        {
            operationCts = null;
            cts.Dispose();
            isExecutingOperation = false;
        }

        lastOperationResult = result;
        UpdateBusyState();
        UpdateStatusBar();
        if (DeviceCenterViewLogic.RequiresRefreshAfterOperation(result))
        {
            await StartRefreshAsync(preserveOperationResult: true);
        }
    }

    private void OpenSoundSettings() =>
        _ = RunOperationAsync("ActionOpenSystemDialog", token => service.Audio.OpenSoundSettingsAsync(token));

    private void ApplyEndpointVolume(AudioEndpointRecord endpoint, float volume) =>
        _ = RunOperationAsync(
            "ActionAudioVolumeSet",
            token => service.Audio.SetEndpointVolumeAsync(endpoint.Identity.StableId, endpoint.IdentityFingerprint, volume, token));

    private void ApplyEndpointMute(AudioEndpointRecord endpoint, bool muted) =>
        _ = RunOperationAsync(
            "ActionAudioMuteSet",
            token => service.Audio.SetEndpointMuteAsync(endpoint.Identity.StableId, endpoint.IdentityFingerprint, muted, token));

    private void ApplySessionVolume(AudioEndpointRecord endpoint, AudioSessionRecord session, float volume) =>
        _ = RunOperationAsync(
            "ActionAudioSessionVolumeSet",
            token => service.Audio.SetSessionVolumeAsync(endpoint.Identity.StableId, session.SessionInstanceId, session.IdentityFingerprint, volume, token));

    private void ApplySessionMute(AudioEndpointRecord endpoint, AudioSessionRecord session, bool muted) =>
        _ = RunOperationAsync(
            "ActionAudioSessionMuteSet",
            token => service.Audio.SetSessionMuteAsync(endpoint.Identity.StableId, session.SessionInstanceId, session.IdentityFingerprint, muted, token));

    private void SetDefaultAudioEndpoint(AudioEndpointRecord endpoint)
    {
        if (!ConfirmLive("ConfirmAudioDefault", endpoint.DisplayName))
        {
            return;
        }

        _ = RunOperationAsync(
            "ActionAudioDefaultSet",
            token => service.Audio.SetDefaultEndpointAsync(endpoint.Identity.StableId, endpoint.IdentityFingerprint, true, token));
    }

    private void OpenBluetoothSettings() =>
        _ = RunOperationAsync("ActionOpenSystemDialog", token => service.Bluetooth.OpenSettingsAsync(token));

    private void ToggleBluetoothRadio(BluetoothAdapterRecord adapter)
    {
        var enable = adapter.RadioState != BluetoothRadioState.On;
        if (!ConfirmLive(enable ? "BluetoothConfirmTurnOnImpact" : "BluetoothConfirmTurnOffImpact", adapter.DisplayName))
        {
            return;
        }

        _ = RunOperationAsync(
            "ActionBluetoothRadio",
            token => service.Bluetooth.SetRadioAsync(adapter.Identity.StableId, adapter.IdentityFingerprint, enable, true, token));
    }

    private void PairBluetoothDevice(BluetoothDeviceRecord device)
    {
        if (!ConfirmLive("BluetoothConfirmPair", device.DisplayName))
        {
            return;
        }

        _ = RunOperationAsync(
            "ActionBluetoothPair",
            token => service.Bluetooth.PairAsync(device.Identity.StableId, device.IdentityFingerprint, true, token));
    }

    private void ConnectBluetoothDevice(BluetoothDeviceRecord device)
    {
        if (!ConfirmLive("BluetoothConfirmConnect", device.DisplayName))
        {
            return;
        }

        _ = RunOperationAsync(
            "ActionBluetoothConnect",
            token => service.Bluetooth.ConnectAsync(device.Identity.StableId, device.IdentityFingerprint, true, token));
    }

    private void DisconnectBluetoothDevice(BluetoothDeviceRecord device)
    {
        if (!ConfirmLive("BluetoothConfirmDisconnect", device.DisplayName))
        {
            return;
        }

        _ = RunOperationAsync(
            "ActionBluetoothDisconnect",
            token => service.Bluetooth.DisconnectAsync(device.Identity.StableId, device.IdentityFingerprint, true, token));
    }

    private void RemoveBluetoothDevice(BluetoothDeviceRecord device)
    {
        if (!ConfirmLive("BluetoothConfirmRemove", device.DisplayName))
        {
            return;
        }

        _ = RunOperationAsync(
            "ActionBluetoothRemove",
            token => service.Bluetooth.RemoveAsync(device.Identity.StableId, device.IdentityFingerprint, true, token));
    }

    private void OpenPrinterSettings(PrinterRecord? printer) =>
        _ = RunOperationAsync("ActionOpenSystemDialog", token => service.Printers.OpenPrinterSettingsAsync(printer?.Identity.StableId, token));

    private void OpenPrinterQueue(PrinterRecord printer) =>
        _ = RunOperationAsync(
            "ActionOpenSystemDialog",
            token => service.Printers.OpenPrinterQueueAsync(printer.Identity.StableId, printer.IdentityFingerprint, token));

    private void SetDefaultPrinter(PrinterRecord printer)
    {
        if (!ConfirmLive("PrintersConfirmSetDefault", printer.DisplayName))
        {
            return;
        }

        _ = RunOperationAsync(
            "ActionPrinterDefaultSet",
            token => service.Printers.SetDefaultPrinterAsync(printer.Identity.StableId, printer.IdentityFingerprint, true, token));
    }

    private void PausePrintJob(PrinterRecord printer, PrintJobRecord job)
    {
        if (!ConfirmLive("ConfirmPrinterPauseJob", $"{printer.DisplayName} #{job.JobId}"))
        {
            return;
        }

        _ = RunOperationAsync(
            "ActionPrinterJobPaused",
            token => service.Printers.PauseJobAsync(printer.Identity.StableId, job.IdentityFingerprint, job.JobId, true, token));
    }

    private void ResumePrintJob(PrinterRecord printer, PrintJobRecord job)
    {
        if (!ConfirmLive("ConfirmPrinterResumeJob", $"{printer.DisplayName} #{job.JobId}"))
        {
            return;
        }

        _ = RunOperationAsync(
            "ActionPrinterJobResumed",
            token => service.Printers.ResumeJobAsync(printer.Identity.StableId, job.IdentityFingerprint, job.JobId, true, token));
    }

    private void CancelPrintJob(PrinterRecord printer, PrintJobRecord job)
    {
        if (!ConfirmLive("PrintersConfirmCancelJob", $"{printer.DisplayName} #{job.JobId}"))
        {
            return;
        }

        _ = RunOperationAsync(
            "ActionPrinterJobCancelled",
            token => service.Printers.CancelJobAsync(printer.Identity.StableId, job.IdentityFingerprint, job.JobId, true, token));
    }

    private void OpenDisplaySettings()
    {
        if (snapshot?.Monitors.Projection.IsRemoteSession == true)
        {
            return;
        }

        _ = RunOperationAsync("ActionDisplayConfig", token => service.Monitors.OpenDisplaySettingsAsync(token));
    }

    private void OpenDisplaySwitch()
    {
        if (snapshot?.Monitors.Projection.IsRemoteSession == true)
        {
            return;
        }

        _ = RunOperationAsync("ActionMonitorDisplaySwitchDialog", token => service.Monitors.OpenDisplaySwitchAsync(token));
    }

    private void OpenProjectionSettings()
    {
        if (snapshot?.Monitors.Projection.IsRemoteSession == true)
        {
            return;
        }

        _ = RunOperationAsync("ActionMonitorProjectionDialog", token => service.Monitors.OpenProjectionSettingsAsync(token));
    }

    private void OpenPeripheralSettings(PeripheralRecord? peripheral) =>
        _ = RunOperationAsync(
            "ActionOpenSystemDialog",
            token => service.Peripherals.OpenDeviceSettingsAsync(peripheral?.Identity.StableId, token));
}
