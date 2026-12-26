using HostAgent.DeviceControlCenter.Diagnostics;
using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Providers;
using HostAgent.DeviceControlCenter.Providers.Live;
using HostAgent.DeviceControlCenter.Providers.Simulated;

namespace HostAgent.DeviceControlCenter.Services;

public sealed class DeviceCenterService
{
    private readonly TimeProvider clock;

    public DeviceCenterService(
        IAudioProvider audio,
        IBluetoothProvider bluetooth,
        IPrinterProvider printers,
        IMonitorProvider monitors,
        IPeripheralProvider peripherals,
        TimeProvider? clock = null)
    {
        Audio = audio ?? throw new ArgumentNullException(nameof(audio));
        Bluetooth = bluetooth ?? throw new ArgumentNullException(nameof(bluetooth));
        Printers = printers ?? throw new ArgumentNullException(nameof(printers));
        Monitors = monitors ?? throw new ArgumentNullException(nameof(monitors));
        Peripherals = peripherals ?? throw new ArgumentNullException(nameof(peripherals));
        this.clock = clock ?? TimeProvider.System;
    }

    public IAudioProvider Audio { get; }

    public IBluetoothProvider Bluetooth { get; }

    public IPrinterProvider Printers { get; }

    public IMonitorProvider Monitors { get; }

    public IPeripheralProvider Peripherals { get; }

    public bool IsSimulated =>
        Audio.IsSimulated &&
        Bluetooth.IsSimulated &&
        Printers.IsSimulated &&
        Monitors.IsSimulated &&
        Peripherals.IsSimulated;

    public static DeviceCenterService CreateSimulated(TimeProvider? clock = null)
    {
        var effectiveClock = clock ?? TimeProvider.System;
        return new DeviceCenterService(
            new SimulatedAudioProvider(effectiveClock),
            new SimulatedBluetoothProvider(effectiveClock),
            new SimulatedPrinterProvider(effectiveClock),
            new SimulatedMonitorProvider(effectiveClock),
            new SimulatedPeripheralProvider(effectiveClock),
            effectiveClock);
    }

    public static DeviceCenterService CreateLive(
        ISystemLauncher? launcher = null,
        TimeProvider? clock = null,
        IUiDispatcher? uiDispatcher = null)
    {
        var effectiveClock = clock ?? TimeProvider.System;
        var effectiveLauncher = launcher ?? new WindowsSystemLauncher(effectiveClock);
        return new DeviceCenterService(
            new WindowsAudioProvider(effectiveLauncher, effectiveClock),
            new WindowsBluetoothProvider(effectiveLauncher, effectiveClock, uiDispatcher),
            new WindowsPrinterProvider(effectiveLauncher, effectiveClock),
            new WindowsMonitorProvider(effectiveLauncher, effectiveClock),
            new WindowsPeripheralProvider(effectiveLauncher, effectiveClock),
            effectiveClock);
    }

    public async Task<DeviceCenterSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var audioTask = SafeReadAsync(
            Audio.ReadAsync,
            (exception, now) => new AudioSnapshot
            {
                MeasuredAt = now,
                Source = "audio-provider",
                ServiceStatus = AudioServiceStatus.Unknown,
                Issues = [ReadIssue(exception)],
                LimitationCode = ReadLimitation(exception),
            },
            cancellationToken);
        var bluetoothTask = SafeReadAsync(
            Bluetooth.ReadAsync,
            (exception, now) => new BluetoothSnapshot
            {
                MeasuredAt = now,
                Source = "bluetooth-provider",
                Issues = [ReadIssue(exception)],
                LimitationCode = ReadLimitation(exception),
            },
            cancellationToken);
        var printerTask = SafeReadAsync(
            Printers.ReadAsync,
            (exception, now) => new PrinterSnapshot
            {
                MeasuredAt = now,
                Source = "printer-provider",
                SpoolerRunning = null,
                Issues = [ReadIssue(exception)],
                LimitationCode = ReadLimitation(exception),
            },
            cancellationToken);
        var monitorTask = SafeReadAsync(
            Monitors.ReadAsync,
            (exception, now) => new MonitorSnapshot
            {
                MeasuredAt = now,
                Source = "monitor-provider",
                Projection = new ProjectionCapability { LimitationCode = ReadLimitation(exception) },
                Issues = [ReadIssue(exception)],
                LimitationCode = ReadLimitation(exception),
            },
            cancellationToken);
        var peripheralTask = SafeReadAsync(
            Peripherals.ReadAsync,
            (exception, now) => new PeripheralSnapshot
            {
                MeasuredAt = now,
                Source = "peripheral-provider",
                Issues = [ReadIssue(exception)],
                LimitationCode = ReadLimitation(exception),
            },
            cancellationToken);

        await Task.WhenAll(audioTask, bluetoothTask, printerTask, monitorTask, peripheralTask).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var audio = AudioDiagnostics.Evaluate(await audioTask.ConfigureAwait(false));
        var bluetooth = BluetoothDiagnostics.Evaluate(await bluetoothTask.ConfigureAwait(false));
        var printers = PrinterDiagnostics.Evaluate(await printerTask.ConfigureAwait(false));
        var monitors = MonitorDiagnostics.Evaluate(await monitorTask.ConfigureAwait(false));
        var peripherals = PeripheralDiagnostics.Evaluate(await peripheralTask.ConfigureAwait(false));
        var measuredAt = clock.GetUtcNow();
        var overview = OverviewBuilder.Build(audio, bluetooth, printers, monitors, peripherals, measuredAt);

        return new DeviceCenterSnapshot
        {
            MeasuredAt = measuredAt,
            Audio = audio,
            Bluetooth = bluetooth,
            Printers = printers,
            Monitors = monitors,
            Peripherals = peripherals,
            Overview = overview,
        };
    }

    private static async Task<TSnapshot> SafeReadAsync<TSnapshot>(
        Func<CancellationToken, Task<TSnapshot>> read,
        Func<Exception, DateTimeOffset, TSnapshot> fallback,
        CancellationToken cancellationToken)
        where TSnapshot : notnull
    {
        try
        {
            return await read(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return fallback(exception, TimeProvider.System.GetUtcNow());
        }
    }

    private static DeviceIssue ReadIssue(Exception exception) =>
        exception is UnauthorizedAccessException
            ? new DeviceIssue("IssueAccessDenied", IssueSeverity.Error, null, true)
            : new DeviceIssue("IssueProviderFailed", IssueSeverity.Error, null, true);

    private static string ReadLimitation(Exception exception) =>
        exception is UnauthorizedAccessException ? "access_denied" : "provider_failed";
}
