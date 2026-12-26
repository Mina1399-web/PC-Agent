using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Providers.Simulated;

public sealed class SimulatedPeripheralProvider(TimeProvider? clock = null) : IPeripheralProvider
{
    private readonly TimeProvider timeProvider = clock ?? TimeProvider.System;

    public bool IsSimulated => true;

    public Task<PeripheralSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var measuredAt = timeProvider.GetUtcNow();

        PeripheralRecord Peripheral(
            string id,
            string name,
            PeripheralCategory category,
            PeripheralPresence presence,
            string connection,
            string enumerator,
            string deviceClass,
            string instanceId,
            string? containerId = null,
            string? manufacturer = "Simulated",
            int? problemCode = null,
            string? limitation = null,
            IReadOnlyList<DeviceIssue>? issues = null) =>
            new()
            {
                Identity = new DeviceIdentity("peripheral", id, containerId),
                IdentityFingerprint = id + "|" + instanceId + "|" + presence,
                DisplayName = name,
                Category = category,
                Presence = presence,
                ConnectionType = connection,
                EnumeratorName = enumerator,
                DeviceClass = deviceClass,
                Manufacturer = manufacturer,
                ProblemCode = problemCode,
                InstanceId = instanceId,
                Driver = new PeripheralDriverInfo("Simulated Provider", "1.2.3.4", "2025-06-01", "SimDriver"),
                Status = presence == PeripheralPresence.Present ? DeviceStatus.Available : DeviceStatus.Unavailable,
                MeasuredAt = measuredAt,
                Source = "simulated",
                LimitationCode = limitation,
                Issues = issues ?? [],
            };

        return Task.FromResult(new PeripheralSnapshot
        {
            MeasuredAt = measuredAt,
            Source = "simulated",
            Peripherals =
            [
                Peripheral("sim-periph:keyboard", "Simulated Mechanical Keyboard", PeripheralCategory.Keyboard, PeripheralPresence.Present, "USB", "USB", "Keyboard", "USB\\VID_1234&PID_0001\\SIMKBD", "sim-container:keyboard"),
                Peripheral("sim-periph:mouse", "Simulated Wireless Mouse", PeripheralCategory.Mouse, PeripheralPresence.Present, "USB", "HID", "Mouse", "HID\\VID_1234&PID_0002\\SIMMOUSE", "sim-container:mouse"),
                Peripheral("sim-periph:gamepad", "Simulated Game Controller", PeripheralCategory.Gamepad, PeripheralPresence.Present, "USB", "USB", "XnaComposite", "USB\\VID_1234&PID_0003\\SIMGAME", "sim-container:gamepad"),
                Peripheral("sim-periph:webcam", "Simulated Webcam", PeripheralCategory.Webcam, PeripheralPresence.Present, "USB", "USB", "Camera", "USB\\VID_1234&PID_0004\\SIMCAM", "sim-container:webcam", limitation: "camera_not_activated"),
                Peripheral("sim-periph:dock", "Simulated Docking Station", PeripheralCategory.Dock, PeripheralPresence.Present, "USB", "USB", "USB", "USB\\VID_1234&PID_0005\\SIMDOCK", "sim-container:dock"),
                Peripheral("sim-periph:storage", "Simulated USB Storage", PeripheralCategory.Usb, PeripheralPresence.Present, "USB", "USB", "USB", "USB\\VID_1234&PID_0006\\SIMDISK", "sim-container:storage"),
                Peripheral("sim-periph:headset", "Simulated USB Headset", PeripheralCategory.Usb, PeripheralPresence.Present, "USB", "USB", "MEDIA", "USB\\VID_1234&PID_0007\\SIMHEADSET", "sim-container:headset", issues: [new DeviceIssue("IssuePeripheralDuplicateMerged", IssueSeverity.Info, "sim-periph:headset")]),
                Peripheral("sim-periph:old-mouse", "Simulated Historical Mouse", PeripheralCategory.Mouse, PeripheralPresence.Historical, "USB", "USB", "Mouse", "USB\\VID_1234&PID_0008\\SIMOLD", "sim-container:old-mouse"),
                Peripheral("sim-periph:driver-only-camera", "Simulated Camera Driver Only", PeripheralCategory.Webcam, PeripheralPresence.DriverOnly, "USB", "USB", "Camera", "USB\\VID_1234&PID_0009\\SIMDRIVER", "sim-container:driver-only-camera"),
            ],
        });
    }

    public Task<OperationResult> OpenDeviceSettingsAsync(string? targetId, CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionOpenSystemDialog", targetId ?? "device-settings"));
}
