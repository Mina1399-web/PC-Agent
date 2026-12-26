using System.Globalization;
using System.Runtime.InteropServices;
using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Providers.Live;

public sealed class WindowsPeripheralProvider : IPeripheralProvider
{
    private const int PeripheralLimit = 512;
    private const string SourceName = "windows-setupapi";
    private static readonly Guid SentinelContainerId = new("00000000-0000-0000-ffff-ffffffffffff");
    private readonly ISystemLauncher systemLauncher;
    private readonly TimeProvider timeProvider;

    public WindowsPeripheralProvider(ISystemLauncher? launcher = null, TimeProvider? clock = null)
    {
        timeProvider = clock ?? TimeProvider.System;
        systemLauncher = launcher ?? new WindowsSystemLauncher(timeProvider);
    }

    public bool IsSimulated => false;

    public Task<PeripheralSnapshot> ReadAsync(CancellationToken cancellationToken) =>
        Task.Run(() => ReadCore(cancellationToken), cancellationToken);

    public Task<OperationResult> OpenDeviceSettingsAsync(string? targetId, CancellationToken cancellationToken) =>
        systemLauncher.OpenAsync(
            "ActionOpenSystemDialog",
            targetId ?? "device-settings",
            SystemLaunchTarget.DeviceSettings,
            null,
            cancellationToken);

    private PeripheralSnapshot ReadCore(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var measuredAt = timeProvider.GetUtcNow();
        try
        {
            var rawDevices = ReadRawDevices(cancellationToken, out var limitation);
            var peripherals = BuildRecords(rawDevices, measuredAt, cancellationToken);
            return new PeripheralSnapshot
            {
                MeasuredAt = measuredAt,
                Source = SourceName,
                Peripherals = peripherals,
                LimitationCode = limitation,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            var denied = WindowsNativeHelpers.IsAccessDenied(exception);
            return new PeripheralSnapshot
            {
                MeasuredAt = measuredAt,
                Source = SourceName,
                Issues =
                [
                    new DeviceIssue(
                        denied ? "IssuePeripheralAccessDenied" : "IssueProviderFailed",
                        IssueSeverity.Error,
                        null,
                        true),
                ],
                LimitationCode = denied ? "access_denied" : "provider_failed",
            };
        }
    }

    private static List<RawDevice> ReadRawDevices(CancellationToken cancellationToken, out string? limitation)
    {
        var devices = new List<RawDevice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        limitation = null;
        var reachedLimit = false;
        using (var presentSet = WindowsPeripheralNative.OpenDeviceSet(
                   WindowsPeripheralNative.DigcfPresent | WindowsPeripheralNative.DigcfAllClasses))
        {
            ReadDeviceSet(presentSet, true, devices, seen, ref limitation, ref reachedLimit, cancellationToken);
        }

        if (!reachedLimit)
        {
            using var allSet = WindowsPeripheralNative.OpenDeviceSet(WindowsPeripheralNative.DigcfAllClasses);
            ReadDeviceSet(allSet, false, devices, seen, ref limitation, ref reachedLimit, cancellationToken);
        }

        return devices;
    }

    private static void ReadDeviceSet(
        WindowsPeripheralNative.DeviceSetHandle set,
        bool presentSnapshot,
        List<RawDevice> devices,
        HashSet<string> seen,
        ref string? limitation,
        ref bool reachedLimit,
        CancellationToken cancellationToken)
    {
        for (uint index = 0; index < WindowsPeripheralNative.DeviceLimit; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (devices.Count >= PeripheralLimit)
            {
                reachedLimit = true;
                limitation ??= "peripheral_limit_reached";
                return;
            }

            var info = default(WindowsPeripheralNative.DeviceInfoData);
            info.Size = (uint)Marshal.SizeOf<WindowsPeripheralNative.DeviceInfoData>();
            if (!WindowsPeripheralNative.TryEnumerateDevice(set, index, ref info))
            {
                return;
            }

            if (!WindowsPeripheralNative.TryGetInstanceId(set, ref info, out var instanceId) ||
                string.IsNullOrWhiteSpace(instanceId) ||
                !seen.Add(instanceId))
            {
                continue;
            }

            var configResult = WindowsPeripheralNative.QueryStatus(info.DevInst, out _, out var problem);
            var deviceDesc = WindowsPeripheralNative.ReadRegistryString(set, ref info, WindowsPeripheralNative.SpdrpDeviceDesc);
            var friendlyName = WindowsPeripheralNative.ReadRegistryString(set, ref info, WindowsPeripheralNative.SpdrpFriendlyName);
            var deviceClass = WindowsPeripheralNative.ReadRegistryString(set, ref info, WindowsPeripheralNative.SpdrpClass);
            var manufacturer = WindowsPeripheralNative.ReadRegistryString(set, ref info, WindowsPeripheralNative.SpdrpMfg);
            var service = WindowsPeripheralNative.ReadRegistryString(set, ref info, WindowsPeripheralNative.SpdrpService) ??
                WindowsPeripheralNative.ReadDeviceString(set, ref info, WindowsPeripheralNative.ServiceKey);
            var enumerator = WindowsPeripheralNative.ReadDeviceString(set, ref info, WindowsPeripheralNative.EnumeratorNameKey) ??
                EnumeratorFromInstanceId(instanceId);
            var container = WindowsPeripheralNative.ReadDeviceGuid(set, ref info, WindowsPeripheralNative.ContainerIdKey);
            var containerId = container is { } containerValue && IsReliableContainerId(containerValue)
                ? containerValue.ToString("D", CultureInfo.InvariantCulture)
                : null;
            var displayName = SelectDisplayName(friendlyName, deviceDesc, instanceId);
            var category = ClassifyCategory(deviceClass, instanceId, enumerator, friendlyName, deviceDesc);
            if (!IsRelevant(deviceClass, enumerator, category))
            {
                continue;
            }

            var presence = DeterminePresence(presentSnapshot, configResult, deviceDesc, friendlyName, service, manufacturer);
            int? problemCode = configResult == WindowsPeripheralNative.CrSuccess && problem > 0 ? (int)problem : null;
            var driverProvider = WindowsPeripheralNative.ReadDeviceString(set, ref info, WindowsPeripheralNative.DriverProviderKey) ??
                manufacturer;
            var driverVersion = WindowsPeripheralNative.ReadDeviceString(set, ref info, WindowsPeripheralNative.DriverVersionKey);
            var driverDate = WindowsPeripheralNative.ReadDriverDate(set, ref info);
            var driver = driverProvider is null && driverVersion is null && driverDate is null && service is null
                ? null
                : new PeripheralDriverInfo(driverProvider, driverVersion, driverDate, service);
            var deviceLimitation = presence switch
            {
                PeripheralPresence.Unknown => "presence_unknown",
                PeripheralPresence.Present when driver is null => "driver_details_unavailable",
                PeripheralPresence.Present when configResult != WindowsPeripheralNative.CrSuccess => "device_status_unavailable",
                _ => null,
            };
            var stableId = containerId is not null ? $"container:{containerId}" : $"instance:{instanceId}";
            devices.Add(new RawDevice(
                instanceId,
                stableId,
                containerId,
                displayName,
                category,
                presence,
                DetermineConnection(enumerator, instanceId),
                enumerator,
                deviceClass,
                manufacturer,
                problemCode,
                driver,
                deviceLimitation));
        }
    }

    private static PeripheralRecord[] BuildRecords(
        List<RawDevice> rawDevices,
        DateTimeOffset measuredAt,
        CancellationToken cancellationToken)
    {
        var groups = new Dictionary<string, List<RawDevice>>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in rawDevices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = device.ContainerId is not null
                ? $"container:{device.ContainerId}"
                : $"instance:{device.InstanceId}";
            if (!groups.TryGetValue(key, out var group))
            {
                group = [];
                groups.Add(key, group);
            }

            group.Add(device);
        }

        var records = new List<PeripheralRecord>(groups.Count);
        foreach (var group in groups.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            records.Add(BuildRecord(group, measuredAt));
        }

        return records
            .OrderByDescending(record => CategoryPriority(record.Category))
            .ThenBy(record => record.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(record => record.Identity.StableId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static PeripheralRecord BuildRecord(List<RawDevice> group, DateTimeOffset measuredAt)
    {
        var ordered = group
            .OrderByDescending(device => PresenceRank(device.Presence))
            .ThenByDescending(device => CategoryPriority(device.Category))
            .ThenByDescending(device => NameQuality(device.DisplayName))
            .ThenBy(device => device.InstanceId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var representative = ordered[0];
        var presence = ordered.Any(device => device.Presence == PeripheralPresence.Present)
            ? PeripheralPresence.Present
            : representative.Presence;
        var problemCode = ordered
            .Where(device => device.Presence == PeripheralPresence.Present && device.ProblemCode is > 0)
            .Select(device => device.ProblemCode)
            .FirstOrDefault();
        var stableId = representative.StableId;
        IReadOnlyList<DeviceIssue> issues = group.Count > 1
            ? [new DeviceIssue("IssuePeripheralDuplicateMerged", IssueSeverity.Info, stableId)]
            : [];
        var connection = DetermineGroupConnection(ordered);
        var limitation = representative.LimitationCode ??
            ordered.Select(device => device.LimitationCode).FirstOrDefault(value => value is not null);
        if (presence == PeripheralPresence.Present && representative.Driver is null)
        {
            limitation = "driver_details_unavailable";
        }

        return new PeripheralRecord
        {
            Identity = new DeviceIdentity("peripheral", stableId, representative.ContainerId),
            IdentityFingerprint = BuildFingerprint(stableId, representative, presence, problemCode),
            DisplayName = representative.DisplayName,
            Category = representative.Category,
            Presence = presence,
            ConnectionType = connection,
            EnumeratorName = representative.EnumeratorName,
            DeviceClass = representative.DeviceClass,
            Manufacturer = representative.Manufacturer,
            ProblemCode = problemCode,
            Driver = representative.Driver,
            InstanceId = representative.InstanceId,
            Status = MapStatus(presence, problemCode),
            MeasuredAt = measuredAt,
            Source = SourceName,
            LimitationCode = limitation,
            Issues = issues,
        };
    }

    private static PeripheralPresence DeterminePresence(
        bool presentSnapshot,
        uint configResult,
        string? deviceDesc,
        string? friendlyName,
        string? service,
        string? manufacturer)
    {
        if (presentSnapshot || configResult == WindowsPeripheralNative.CrSuccess)
        {
            return PeripheralPresence.Present;
        }

        if (configResult == WindowsPeripheralNative.CrNoSuchDevNode)
        {
            return deviceDesc is not null || friendlyName is not null
                ? PeripheralPresence.Historical
                : service is not null || manufacturer is not null
                    ? PeripheralPresence.DriverOnly
                    : PeripheralPresence.Historical;
        }

        return PeripheralPresence.Unknown;
    }

    private static bool IsRelevant(
        string? deviceClass,
        string? enumerator,
        PeripheralCategory category)
    {
        if (category is PeripheralCategory.Keyboard or
            PeripheralCategory.Mouse or
            PeripheralCategory.Gamepad or
            PeripheralCategory.Webcam or
            PeripheralCategory.Dock)
        {
            return true;
        }

        if (string.Equals(enumerator, "USB", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(enumerator, "USBSTOR", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(enumerator, "WPD", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.Equals(deviceClass, "USB", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(deviceClass, "XnaComposite", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(deviceClass, "Camera", StringComparison.OrdinalIgnoreCase);
    }

    private static PeripheralCategory ClassifyCategory(
        string? deviceClass,
        string? instanceId,
        string? enumerator,
        string? friendlyName,
        string? deviceDesc)
    {
        var className = deviceClass ?? string.Empty;
        var identifier = instanceId ?? string.Empty;
        var text = $"{friendlyName} {deviceDesc}".ToLowerInvariant();
        if (className.Equals("Dock", StringComparison.OrdinalIgnoreCase) || ContainsDock(text))
        {
            return PeripheralCategory.Dock;
        }

        if (className.Equals("Camera", StringComparison.OrdinalIgnoreCase) || ContainsCamera(text))
        {
            return PeripheralCategory.Webcam;
        }

        if (className.Equals("XnaComposite", StringComparison.OrdinalIgnoreCase) ||
            className.Equals("Gamepad", StringComparison.OrdinalIgnoreCase) ||
            identifier.Contains("&IG_", StringComparison.OrdinalIgnoreCase) ||
            ContainsGamepad(text))
        {
            return PeripheralCategory.Gamepad;
        }

        if (className.Equals("Keyboard", StringComparison.OrdinalIgnoreCase) || ContainsKeyboard(text))
        {
            return PeripheralCategory.Keyboard;
        }

        if (className.Equals("Mouse", StringComparison.OrdinalIgnoreCase) || ContainsMouse(text))
        {
            return PeripheralCategory.Mouse;
        }

        if (className.Equals("USB", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(enumerator, "USB", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(enumerator, "USBSTOR", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(enumerator, "WPD", StringComparison.OrdinalIgnoreCase))
        {
            return PeripheralCategory.Usb;
        }

        return PeripheralCategory.Other;
    }

    private static bool ContainsDock(string text) =>
        text.Contains("dock", StringComparison.Ordinal) ||
        text.Contains("dokovac", StringComparison.Ordinal);

    private static bool ContainsCamera(string text) =>
        text.Contains("camera", StringComparison.Ordinal) ||
        text.Contains("kamera", StringComparison.Ordinal) ||
        text.Contains("webcam", StringComparison.Ordinal) ||
        text.Contains("video device", StringComparison.Ordinal) ||
        text.Contains("video capture", StringComparison.Ordinal) ||
        text.Contains("usb video", StringComparison.Ordinal);

    private static bool ContainsGamepad(string text) =>
        text.Contains("gamepad", StringComparison.Ordinal) ||
        text.Contains("game controller", StringComparison.Ordinal) ||
        text.Contains("gamecontroller", StringComparison.Ordinal) ||
        text.Contains("joystick", StringComparison.Ordinal) ||
        text.Contains("xbox", StringComparison.Ordinal) ||
        text.Contains("dualsense", StringComparison.Ordinal) ||
        text.Contains("dualshock", StringComparison.Ordinal) ||
        text.Contains("herni ovladac", StringComparison.Ordinal) ||
        text.Contains("herní ovladač", StringComparison.Ordinal) ||
        text.Contains("spielcontroller", StringComparison.Ordinal) ||
        text.Contains("wireless controller", StringComparison.Ordinal) ||
        text.Contains("pro controller", StringComparison.Ordinal);

    private static bool ContainsKeyboard(string text) =>
        text.Contains("keyboard", StringComparison.Ordinal) ||
        text.Contains("klavesnice", StringComparison.Ordinal) ||
        text.Contains("klávesnice", StringComparison.Ordinal) ||
        text.Contains("tastatur", StringComparison.Ordinal);

    private static bool ContainsMouse(string text) =>
        text.Contains("mouse", StringComparison.Ordinal) ||
        text.Contains("myš", StringComparison.Ordinal) ||
        text.Contains("maus", StringComparison.Ordinal) ||
        text.Contains("touchpad", StringComparison.Ordinal) ||
        text.Contains("trackpad", StringComparison.Ordinal) ||
        text.Contains("trackpoint", StringComparison.Ordinal) ||
        text.Contains("pointing device", StringComparison.Ordinal);

    private static string DetermineGroupConnection(IReadOnlyList<RawDevice> ordered)
    {
        if (ordered.Any(device =>
                string.Equals(device.EnumeratorName, "USB", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(device.EnumeratorName, "USBSTOR", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(device.EnumeratorName, "WPD", StringComparison.OrdinalIgnoreCase)))
        {
            return "USB";
        }

        if (ordered.Any(device =>
                device.EnumeratorName?.StartsWith("BTH", StringComparison.OrdinalIgnoreCase) == true))
        {
            return "Bluetooth";
        }

        return ordered
            .Select(device => device.ConnectionType)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "Unknown";
    }

    private static string DetermineConnection(string? enumerator, string instanceId)
    {
        var prefix = EnumeratorFromInstanceId(instanceId);
        var value = string.IsNullOrWhiteSpace(enumerator) ? prefix : enumerator;
        var normalized = value?.Trim().ToUpperInvariant() ?? string.Empty;
        if (normalized is "USB" or "USBSTOR" or "WPD")
        {
            return "USB";
        }

        if (normalized.StartsWith("BTH", StringComparison.Ordinal))
        {
            return "Bluetooth";
        }

        return normalized switch
        {
            "HID" => "HID",
            "PCI" => "PCI",
            "ACPI" => "ACPI",
            "ROOT" => "Internal",
            "SWD" => "Software",
            "DISPLAY" => "Display",
            "SCSI" => "SCSI",
            "1394" => "FireWire",
            "" => "Unknown",
            _ => normalized,
        };
    }

    private static string? EnumeratorFromInstanceId(string instanceId)
    {
        var separator = instanceId.IndexOf('\\');
        return separator > 0 ? instanceId[..separator] : null;
    }

    private static string SelectDisplayName(string? friendlyName, string? deviceDesc, string instanceId) =>
        friendlyName ?? deviceDesc ?? instanceId;

    private static bool IsReliableContainerId(Guid containerId) =>
        containerId != Guid.Empty && containerId != SentinelContainerId;

    private static int PresenceRank(PeripheralPresence presence) => presence switch
    {
        PeripheralPresence.Present => 3,
        PeripheralPresence.Historical => 2,
        PeripheralPresence.DriverOnly => 1,
        _ => 0,
    };

    private static int CategoryPriority(PeripheralCategory category) => category switch
    {
        PeripheralCategory.Dock => 7,
        PeripheralCategory.Webcam => 6,
        PeripheralCategory.Gamepad => 5,
        PeripheralCategory.Keyboard => 4,
        PeripheralCategory.Mouse => 3,
        PeripheralCategory.Usb => 2,
        PeripheralCategory.Other => 1,
        _ => 0,
    };

    private static int NameQuality(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return 0;
        }

        var normalized = name.Trim().ToLowerInvariant();
        return IsGenericDeviceName(normalized) ? 1 : 2;
    }

    private static bool IsGenericDeviceName(string value) => value is
        "usb composite device" or
        "usb input device" or
        "usb root hub" or
        "usb root hub (usb 3.0)" or
        "generic usb hub" or
        "hid-compliant device" or
        "hid-compliant mouse" or
        "hid-compliant system controller" or
        "hid-compliant vendor-defined device" or
        "usb video device" or
        "složené zařízení usb" or
        "vstupní zařízení usb" or
        "kořenový rozbočovač usb" or
        "kořenový rozbočovač usb (usb 3.0)" or
        "myš kompatibilní s technologií hid" or
        "zařízení klávesnice standardu hid" or
        "zařízení standardu hid" or
        "uživatelské zařízení standardu hid" or
        "systémový řadič standardu hid" or
        "dodavatelem definované zařízení standardu hid" or
        "usb-verbundgerät" or
        "usb-eingabegerät" or
        "hid-konforme maus" or
        "hid-tastatur";

    private static DeviceStatus MapStatus(PeripheralPresence presence, int? problemCode) => presence switch
    {
        PeripheralPresence.Present when problemCode is > 0 => DeviceStatus.Error,
        PeripheralPresence.Present => DeviceStatus.Available,
        PeripheralPresence.Historical or PeripheralPresence.DriverOnly => DeviceStatus.Unavailable,
        _ => DeviceStatus.Partial,
    };

    private static string BuildFingerprint(
        string stableId,
        RawDevice device,
        PeripheralPresence presence,
        int? problemCode) =>
        string.Join(
            '|',
            stableId,
            device.InstanceId,
            presence.ToString(),
            problemCode?.ToString(CultureInfo.InvariantCulture) ?? "-",
            device.Driver?.Version ?? "-");

    private sealed record RawDevice(
        string InstanceId,
        string StableId,
        string? ContainerId,
        string DisplayName,
        PeripheralCategory Category,
        PeripheralPresence Presence,
        string? ConnectionType,
        string? EnumeratorName,
        string? DeviceClass,
        string? Manufacturer,
        int? ProblemCode,
        PeripheralDriverInfo? Driver,
        string? LimitationCode);
}
