using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Providers;

public enum SystemLaunchTarget
{
    SoundSettings,
    BluetoothSettings,
    PrintersSettings,
    PrintQueue,
    DisplaySettings,
    DisplaySwitch,
    ProjectionSettings,
    DeviceSettings,
}

public interface ISystemLauncher
{
    bool IsSimulated { get; }

    Task<OperationResult> OpenAsync(
        string actionCode,
        string? targetId,
        SystemLaunchTarget target,
        string? argument,
        CancellationToken cancellationToken);
}

public interface IAudioProvider
{
    bool IsSimulated { get; }

    Task<AudioSnapshot> ReadAsync(CancellationToken cancellationToken);

    Task<OperationResult> SetEndpointVolumeAsync(string endpointId, string? expectedFingerprint, float volume, CancellationToken cancellationToken);

    Task<OperationResult> SetEndpointMuteAsync(string endpointId, string? expectedFingerprint, bool muted, CancellationToken cancellationToken);

    Task<OperationResult> SetSessionVolumeAsync(string endpointId, string sessionInstanceId, string? expectedFingerprint, float volume, CancellationToken cancellationToken);

    Task<OperationResult> SetSessionMuteAsync(string endpointId, string sessionInstanceId, string? expectedFingerprint, bool muted, CancellationToken cancellationToken);

    Task<OperationResult> SetDefaultEndpointAsync(string endpointId, string? expectedFingerprint, bool confirmed, CancellationToken cancellationToken);

    Task<OperationResult> OpenSoundSettingsAsync(CancellationToken cancellationToken);
}

public interface IBluetoothProvider
{
    bool IsSimulated { get; }

    Task<BluetoothSnapshot> ReadAsync(CancellationToken cancellationToken);

    Task<OperationResult> SetRadioAsync(string adapterId, string? expectedFingerprint, bool enabled, bool confirmed, CancellationToken cancellationToken);

    Task<OperationResult> PairAsync(string deviceId, string? expectedFingerprint, bool confirmed, CancellationToken cancellationToken);

    Task<OperationResult> ConnectAsync(string deviceId, string? expectedFingerprint, bool confirmed, CancellationToken cancellationToken);

    Task<OperationResult> DisconnectAsync(string deviceId, string? expectedFingerprint, bool confirmed, CancellationToken cancellationToken);

    Task<OperationResult> RemoveAsync(string deviceId, string? expectedFingerprint, bool confirmed, CancellationToken cancellationToken);

    Task<OperationResult> OpenSettingsAsync(CancellationToken cancellationToken);
}

public interface IPrinterProvider
{
    bool IsSimulated { get; }

    Task<PrinterSnapshot> ReadAsync(CancellationToken cancellationToken);

    Task<OperationResult> SetDefaultPrinterAsync(string printerFullName, string? expectedFingerprint, bool confirmed, CancellationToken cancellationToken);

    Task<OperationResult> PauseJobAsync(string printerFullName, string? expectedJobFingerprint, int jobId, bool confirmed, CancellationToken cancellationToken);

    Task<OperationResult> ResumeJobAsync(string printerFullName, string? expectedJobFingerprint, int jobId, bool confirmed, CancellationToken cancellationToken);

    Task<OperationResult> CancelJobAsync(string printerFullName, string? expectedJobFingerprint, int jobId, bool confirmed, CancellationToken cancellationToken);

    Task<OperationResult> OpenPrinterQueueAsync(string printerFullName, string? expectedFingerprint, CancellationToken cancellationToken);

    Task<OperationResult> OpenPrinterSettingsAsync(string? printerFullName, CancellationToken cancellationToken);
}

public interface IMonitorProvider
{
    bool IsSimulated { get; }

    Task<MonitorSnapshot> ReadAsync(CancellationToken cancellationToken);

    Task<OperationResult> OpenDisplaySettingsAsync(CancellationToken cancellationToken);

    Task<OperationResult> OpenDisplaySwitchAsync(CancellationToken cancellationToken);

    Task<OperationResult> OpenProjectionSettingsAsync(CancellationToken cancellationToken);
}

public interface IPeripheralProvider
{
    bool IsSimulated { get; }

    Task<PeripheralSnapshot> ReadAsync(CancellationToken cancellationToken);

    Task<OperationResult> OpenDeviceSettingsAsync(string? targetId, CancellationToken cancellationToken);
}
