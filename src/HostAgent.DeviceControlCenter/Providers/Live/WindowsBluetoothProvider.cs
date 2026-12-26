using System.Globalization;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Providers.Live;

public sealed partial class WindowsBluetoothProvider : IBluetoothProvider
{
    private const int DeviceLimit = 256;

    internal static readonly string[] RequestedDeviceProperties =
    [
        "System.Devices.Aep.IsPaired",
        "System.Devices.Aep.IsConnected",
        "System.Devices.Aep.DeviceAddress",
        "System.Devices.Aep.Bluetooth.IssueInquiry",
        "System.Devices.BatteryLife",
    ];

    private readonly ISystemLauncher systemLauncher;
    private readonly TimeProvider timeProvider;
    private readonly IUiDispatcher uiDispatcher;
    private readonly IWindowsRadioEnumerator radioEnumerator;
    private readonly IWindowsRadioAccess radioAccess;
    private readonly IWindowsBluetoothPairingAccess pairingAccess;
    private readonly Func<CancellationToken, BluetoothSnapshot> readSnapshotCore;

    public WindowsBluetoothProvider(
        ISystemLauncher? launcher = null,
        TimeProvider? clock = null,
        IUiDispatcher? uiDispatcher = null)
        : this(
            launcher,
            clock,
            uiDispatcher ?? new SynchronizationContextUiDispatcher(),
            new WinRtRadioEnumerator(),
            new WinRtRadioAccess(),
            pairingAccess: new WinRtBluetoothPairingAccess())
    {
    }

    internal WindowsBluetoothProvider(
        ISystemLauncher? launcher,
        TimeProvider? clock,
        IUiDispatcher uiDispatcher,
        IWindowsRadioEnumerator radioEnumerator,
        IWindowsRadioAccess radioAccess,
        Func<CancellationToken, BluetoothSnapshot>? snapshotReader = null,
        IWindowsBluetoothPairingAccess? pairingAccess = null)
    {
        timeProvider = clock ?? TimeProvider.System;
        systemLauncher = launcher ?? new WindowsSystemLauncher(timeProvider);
        this.uiDispatcher = uiDispatcher ?? throw new ArgumentNullException(nameof(uiDispatcher));
        this.radioEnumerator = radioEnumerator ?? throw new ArgumentNullException(nameof(radioEnumerator));
        this.radioAccess = radioAccess ?? throw new ArgumentNullException(nameof(radioAccess));
        this.pairingAccess = pairingAccess ?? new WinRtBluetoothPairingAccess();
        readSnapshotCore = snapshotReader ?? ReadCore;
    }

    public bool IsSimulated => false;

    public Task<BluetoothSnapshot> ReadAsync(CancellationToken cancellationToken) =>
        Task.Run(() => readSnapshotCore(cancellationToken), cancellationToken);

    private BluetoothSnapshot ReadCore(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var measuredAt = timeProvider.GetUtcNow();
        try
        {
            var adapters = ReadAdapters(cancellationToken, measuredAt, out var adaptersComplete);
            var deviceResult = ReadDevices(cancellationToken, measuredAt);
            var limitation = adaptersComplete ? deviceResult.Limitation : "adapter_enumeration_incomplete";
            if (deviceResult.Devices.Length == 0 &&
                adaptersComplete &&
                deviceResult.Complete &&
                limitation is null)
            {
                limitation = "no_known_devices";
            }

            var issues = new List<DeviceIssue>(deviceResult.Issues);
            if (!adaptersComplete)
            {
                issues.Add(new DeviceIssue("IssueSourceUnavailable", IssueSeverity.Warning, null, true));
            }

            return new BluetoothSnapshot
            {
                MeasuredAt = measuredAt,
                Source = "windows-bluetooth",
                Adapters = adapters,
                Devices = deviceResult.Devices,
                Issues = issues,
                AdaptersComplete = adaptersComplete,
                DevicesComplete = deviceResult.Complete,
                LimitationCode = limitation,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            var denied = exception is UnauthorizedAccessException ||
                (exception is System.Runtime.InteropServices.COMException com && com.HResult == unchecked((int)0x80070005));
            return new BluetoothSnapshot
            {
                MeasuredAt = measuredAt,
                Source = "windows-bluetooth",
                Issues = [new DeviceIssue(denied ? "IssueBluetoothAccessDenied" : "IssueProviderFailed", IssueSeverity.Error, null, true)],
                AdaptersComplete = false,
                DevicesComplete = false,
                LimitationCode = denied ? "access_denied" : "provider_failed",
            };
        }
    }

    private static BluetoothAdapterRecord[] ReadAdapters(
        CancellationToken cancellationToken,
        DateTimeOffset measuredAt,
        out bool complete)
    {
        complete = true;
        DeviceInformationCollection radioInformation;
        try
        {
            radioInformation = DeviceInformation.FindAllAsync(Radio.GetDeviceSelector())
                .AsTask()
                .WaitAsync(cancellationToken)
                .GetAwaiter()
                .GetResult();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            complete = false;
            return [];
        }

        var adapters = new List<BluetoothAdapterRecord>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var info in radioInformation)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var infoId = info.Id?.Trim();
            if (string.IsNullOrWhiteSpace(infoId) || !seenIds.Add(infoId))
            {
                complete = false;
                continue;
            }

            Radio? radio;
            try
            {
                radio = Radio.FromIdAsync(infoId)
                    .AsTask()
                    .WaitAsync(cancellationToken)
                    .GetAwaiter()
                    .GetResult();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                complete = false;
                continue;
            }

            if (radio is null)
            {
                complete = false;
                continue;
            }

            if (radio.Kind != RadioKind.Bluetooth)
            {
                continue;
            }

            var displayName = string.IsNullOrWhiteSpace(radio.Name) ? "Bluetooth radio" : radio.Name.Trim();
            var stableId = AdapterStableId(infoId);
            var state = MapRadioState(radio.State);
            adapters.Add(new BluetoothAdapterRecord
            {
                Identity = new DeviceIdentity("bluetooth-adapter", stableId),
                IdentityFingerprint = AdapterFingerprint(infoId, displayName),
                DisplayName = displayName,
                Address = string.Empty,
                RadioState = state,
                IsPresent = true,
                Status = state == BluetoothRadioState.On ? DeviceStatus.Available : DeviceStatus.Partial,
                MeasuredAt = measuredAt,
                Source = "windows-bluetooth",
                LimitationCode = "adapter_address_unavailable",
            });
        }

        return adapters.ToArray();
    }

    private static DeviceEnumerationResult ReadDevices(CancellationToken cancellationToken, DateTimeOffset measuredAt)
    {
        var complete = true;
        var limitation = (string?)null;
        var issues = new List<DeviceIssue>();
        var candidates = new List<DeviceCandidate>();

        try
        {
            var classic = DeviceInformation.FindAllAsync(
                    BluetoothDevice.GetDeviceSelector(),
                    RequestedDeviceProperties)
                .AsTask()
                .WaitAsync(cancellationToken)
                .GetAwaiter()
                .GetResult();
            if (classic.Count > DeviceLimit)
            {
                complete = false;
                limitation ??= "device_enumeration_truncated";
            }

            foreach (var info in classic.Take(DeviceLimit))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryReadCandidate(info, isLowEnergy: false, cancellationToken, measuredAt, out var candidate))
                {
                    complete = false;
                    continue;
                }

                if (candidate is not null)
                {
                    candidates.Add(candidate);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            complete = false;
            limitation ??= "classic_enumeration_failed";
            issues.Add(new DeviceIssue("IssueProviderFailed", IssueSeverity.Warning, null, true));
        }

        try
        {
            var lowEnergy = DeviceInformation.FindAllAsync(
                    BluetoothLEDevice.GetDeviceSelectorFromPairingState(true),
                    RequestedDeviceProperties)
                .AsTask()
                .WaitAsync(cancellationToken)
                .GetAwaiter()
                .GetResult();
            if (lowEnergy.Count > DeviceLimit)
            {
                complete = false;
                limitation ??= "ble_enumeration_truncated";
            }

            foreach (var info in lowEnergy.Take(DeviceLimit))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ReadIsPaired(info))
                {
                    continue;
                }

                if (!TryReadCandidate(info, isLowEnergy: true, cancellationToken, measuredAt, out var candidate))
                {
                    complete = false;
                    continue;
                }

                if (candidate is not null)
                {
                    candidates.Add(candidate);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            complete = false;
            limitation ??= "ble_enumeration_failed";
            issues.Add(new DeviceIssue("IssueProviderFailed", IssueSeverity.Warning, null, true));
        }

        var devices = Deduplicate(candidates, measuredAt);
        if (!complete && limitation is null)
        {
            limitation = "device_enumeration_incomplete";
        }

        return new DeviceEnumerationResult(devices, complete, limitation, issues);
    }

    private static bool TryReadCandidate(
        DeviceInformation info,
        bool isLowEnergy,
        CancellationToken cancellationToken,
        DateTimeOffset measuredAt,
        out DeviceCandidate? candidate)
    {
        candidate = null;
        var stableId = info.Id?.Trim();
        if (string.IsNullOrWhiteSpace(stableId))
        {
            return false;
        }

        var isPaired = ReadIsPaired(info);
        var connectedProperty = TryReadBool(info, "System.Devices.Aep.IsConnected");
        var addressText = NormalizeAddress(TryReadString(info, "System.Devices.Aep.DeviceAddress"));
        ulong address = 0;
        BluetoothConnectionStatus? connectionStatus = null;
        uint rawClass = 0;
        var opened = true;

        if (isLowEnergy)
        {
            BluetoothLEDevice? device = null;
            try
            {
                device = BluetoothLEDevice.FromIdAsync(stableId)
                    .AsTask()
                    .WaitAsync(cancellationToken)
                    .GetAwaiter()
                    .GetResult();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                device = null;
            }

            if (device is null)
            {
                opened = false;
            }
            else
            {
                using (device)
                {
                    address = device.BluetoothAddress;
                    connectionStatus = device.ConnectionStatus;
                }
            }
        }
        else
        {
            BluetoothDevice? device = null;
            try
            {
                device = BluetoothDevice.FromIdAsync(stableId)
                    .AsTask()
                    .WaitAsync(cancellationToken)
                    .GetAwaiter()
                    .GetResult();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                device = null;
            }

            if (device is null)
            {
                opened = false;
            }
            else
            {
                using (device)
                {
                    address = device.BluetoothAddress;
                    connectionStatus = device.ConnectionStatus;
                    rawClass = device.ClassOfDevice.RawValue;
                }
            }
        }

        if (!opened && (isPaired || connectedProperty == true || isLowEnergy))
        {
            return false;
        }

        if (address != 0)
        {
            addressText = address.ToString("X12", CultureInfo.InvariantCulture);
        }

        var isConnected = connectionStatus == BluetoothConnectionStatus.Connected || connectedProperty == true;
        var state = isConnected
            ? BluetoothConnectionState.Connected
            : isPaired
                ? BluetoothConnectionState.Paired
                : opened
                    ? BluetoothConnectionState.Disconnected
                    : BluetoothConnectionState.Unknown;
        var category = ClassifyDevice(rawClass, info.Name, out var categoryInferred);
        var battery = TryReadBattery(info, measuredAt);
        var displayName = string.IsNullOrWhiteSpace(info.Name) ? "Bluetooth device" : info.Name.Trim();
        var limitation = categoryInferred
            ? "category_inferred_from_name"
            : battery is null && (isPaired || isConnected)
                ? "battery_unavailable"
                : null;

        candidate = new DeviceCandidate(
            stableId,
            addressText,
            displayName,
            category,
            state,
            isPaired,
            isConnected,
            isLowEnergy,
            battery,
            limitation);
        return true;
    }

    private static BluetoothDeviceRecord[] Deduplicate(List<DeviceCandidate> candidates, DateTimeOffset measuredAt)
    {
        var records = new List<BluetoothDeviceRecord>();
        var byId = new Dictionary<string, int>(StringComparer.Ordinal);
        var byAddress = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            if (byId.TryGetValue(candidate.StableId, out var existingIdIndex))
            {
                records[existingIdIndex] = Merge(records[existingIdIndex], candidate);
                if (candidate.Address is not null && !byAddress.ContainsKey(candidate.Address))
                {
                    byAddress[candidate.Address] = existingIdIndex;
                }

                continue;
            }

            if (candidate.Address is not null && byAddress.TryGetValue(candidate.Address, out var existingAddressIndex))
            {
                records[existingAddressIndex] = Merge(records[existingAddressIndex], candidate);
                byId[candidate.StableId] = existingAddressIndex;
                continue;
            }

            var record = candidate.ToRecord(measuredAt);
            byId[candidate.StableId] = records.Count;
            if (candidate.Address is not null)
            {
                byAddress[candidate.Address] = records.Count;
            }

            records.Add(record);
        }

        return records.ToArray();
    }

    private static BluetoothDeviceRecord Merge(BluetoothDeviceRecord primary, DeviceCandidate secondary)
    {
        var isConnected = primary.IsConnected || secondary.IsConnected;
        var isPaired = primary.IsPaired || secondary.IsPaired;
        var state = isConnected
            ? BluetoothConnectionState.Connected
            : isPaired
                ? BluetoothConnectionState.Paired
                : primary.ConnectionState == BluetoothConnectionState.Unknown
                    ? secondary.ConnectionState
                    : primary.ConnectionState;
        var category = primary.Category is BluetoothDeviceCategory.Unknown or BluetoothDeviceCategory.Other &&
            secondary.Category is not (BluetoothDeviceCategory.Unknown or BluetoothDeviceCategory.Other)
                ? secondary.Category
                : primary.Category;
        return primary with
        {
            Category = category,
            ConnectionState = state,
            IsPaired = isPaired,
            IsConnected = isConnected,
            IsLowEnergy = primary.IsLowEnergy || secondary.IsLowEnergy,
            Battery = primary.Battery ?? secondary.Battery,
            LimitationCode = primary.LimitationCode ?? secondary.LimitationCode,
            Status = state == BluetoothConnectionState.Connected ? DeviceStatus.Available : DeviceStatus.Partial,
        };
    }

    private static bool ReadIsPaired(DeviceInformation info)
    {
        if (TryReadBool(info, "System.Devices.Aep.IsPaired") is { } value)
        {
            return value;
        }

        try
        {
            return info.Pairing?.IsPaired ?? false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool? TryReadBool(DeviceInformation info, string key)
    {
        try
        {
            if (!info.Properties.TryGetValue(key, out var value) || value is null)
            {
                return null;
            }

            return value switch
            {
                bool boolValue => boolValue,
                string text when bool.TryParse(text, out var parsed) => parsed,
                _ => null,
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static string? TryReadString(DeviceInformation info, string key)
    {
        try
        {
            return info.Properties.TryGetValue(key, out var value) ? value as string : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static BluetoothBatteryInfo? TryReadBattery(DeviceInformation info, DateTimeOffset measuredAt)
    {
        const string batteryKey = "System.Devices.BatteryLife";
        try
        {
            if (!info.Properties.TryGetValue(batteryKey, out var value))
            {
                return null;
            }

            var percent = value switch
            {
                byte byteValue => (int)byteValue,
                sbyte signedByte when signedByte >= 0 => signedByte,
                short shortValue when shortValue >= 0 => shortValue,
                ushort unsignedShort => unsignedShort,
                int intValue => intValue,
                uint unsignedInt when unsignedInt <= 100 => (int)unsignedInt,
                double doubleValue when double.IsFinite(doubleValue) => (int)Math.Round(doubleValue),
                string text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => -1,
            };
            return percent is >= 0 and <= 100
                ? new BluetoothBatteryInfo(percent, "windows-device-properties", measuredAt)
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static BluetoothDeviceCategory ClassifyDevice(uint rawClass, string? name, out bool inferred)
    {
        inferred = false;
        var major = (int)((rawClass >> 8) & 0x1F);
        var minor = (int)((rawClass >> 2) & 0x3F);
        if (rawClass != 0)
        {
            if (major == 0x04)
            {
                return minor switch
                {
                    0x01 or 0x02 or 0x06 => BluetoothDeviceCategory.Headphones,
                    0x05 or 0x07 => BluetoothDeviceCategory.Speakers,
                    _ => BluetoothDeviceCategory.Other,
                };
            }

            if (major == 0x05)
            {
                return minor switch
                {
                    0x01 or 0x03 => BluetoothDeviceCategory.Keyboard,
                    0x02 => BluetoothDeviceCategory.Mouse,
                    0x04 or 0x08 => BluetoothDeviceCategory.Gamepad,
                    _ => BluetoothDeviceCategory.Other,
                };
            }

            return BluetoothDeviceCategory.Other;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return BluetoothDeviceCategory.Unknown;
        }

        var lower = name.ToLowerInvariant();
        if (lower.Contains("headphone", StringComparison.Ordinal) || lower.Contains("headset", StringComparison.Ordinal) || lower.Contains("earbud", StringComparison.Ordinal))
        {
            inferred = true;
            return BluetoothDeviceCategory.Headphones;
        }

        if (lower.Contains("speaker", StringComparison.Ordinal) || lower.Contains("soundbar", StringComparison.Ordinal))
        {
            inferred = true;
            return BluetoothDeviceCategory.Speakers;
        }

        if (lower.Contains("mouse", StringComparison.Ordinal))
        {
            inferred = true;
            return BluetoothDeviceCategory.Mouse;
        }

        if (lower.Contains("keyboard", StringComparison.Ordinal))
        {
            inferred = true;
            return BluetoothDeviceCategory.Keyboard;
        }

        if (lower.Contains("gamepad", StringComparison.Ordinal) || lower.Contains("controller", StringComparison.Ordinal) || lower.Contains("joystick", StringComparison.Ordinal) || lower.Contains("xbox", StringComparison.Ordinal) || lower.Contains("dualsense", StringComparison.Ordinal) || lower.Contains("dualshock", StringComparison.Ordinal))
        {
            inferred = true;
            return BluetoothDeviceCategory.Gamepad;
        }

        return BluetoothDeviceCategory.Unknown;
    }

    private static BluetoothRadioState MapRadioState(RadioState state) => state switch
    {
        RadioState.On => BluetoothRadioState.On,
        RadioState.Off => BluetoothRadioState.Off,
        RadioState.Disabled => BluetoothRadioState.Disabled,
        _ => BluetoothRadioState.Unknown,
    };

    internal static string AdapterStableId(string deviceInformationId) =>
        $"bt-radio:{deviceInformationId.Trim()}";

    internal static string AdapterFingerprint(string deviceInformationId, string? radioName)
    {
        var name = string.IsNullOrWhiteSpace(radioName) ? "Bluetooth radio" : radioName.Trim();
        return $"{AdapterStableId(deviceInformationId)}|{name}";
    }

    internal static string DeviceFingerprint(string stableId, string? normalizedAddress) =>
        $"{stableId}|{normalizedAddress ?? string.Empty}";

    internal static string? NormalizeAddress(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        Span<char> buffer = stackalloc char[12];
        var length = 0;
        foreach (var character in value)
        {
            if (character is ':' or '-' or '.' or ' ')
            {
                continue;
            }

            if (!Uri.IsHexDigit(character) || length == buffer.Length)
            {
                return null;
            }

            buffer[length++] = char.ToUpperInvariant(character);
        }

        return length == buffer.Length ? new string(buffer) : null;
    }

    private sealed record DeviceEnumerationResult(
        BluetoothDeviceRecord[] Devices,
        bool Complete,
        string? Limitation,
        IReadOnlyList<DeviceIssue> Issues);

    private sealed record DeviceCandidate(
        string StableId,
        string? Address,
        string DisplayName,
        BluetoothDeviceCategory Category,
        BluetoothConnectionState ConnectionState,
        bool IsPaired,
        bool IsConnected,
        bool IsLowEnergy,
        BluetoothBatteryInfo? Battery,
        string? LimitationCode)
    {
        public BluetoothDeviceRecord ToRecord(DateTimeOffset measuredAt) => new()
        {
            Identity = new DeviceIdentity("bluetooth-device", StableId),
            IdentityFingerprint = DeviceFingerprint(StableId, Address),
            DisplayName = DisplayName,
            Category = Category,
            ConnectionState = ConnectionState,
            IsPaired = IsPaired,
            IsConnected = IsConnected,
            IsLowEnergy = IsLowEnergy,
            Address = Address,
            Battery = Battery,
            Status = IsConnected ? DeviceStatus.Available : DeviceStatus.Partial,
            MeasuredAt = measuredAt,
            Source = "windows-bluetooth",
            LimitationCode = LimitationCode,
        };
    }
}
