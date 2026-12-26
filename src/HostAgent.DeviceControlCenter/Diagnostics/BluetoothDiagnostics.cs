using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Diagnostics;

public static class BluetoothDiagnostics
{
    public static BluetoothSnapshot Evaluate(BluetoothSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var globalIssues = new IssueCollector(snapshot.Issues);
        if (snapshot.Adapters.Count == 0 && snapshot.AdaptersComplete)
        {
            globalIssues.Add("IssueBluetoothNoAdapter", IssueSeverity.Warning);
        }

        var adapters = snapshot.Adapters.Select(EvaluateAdapter).ToArray();
        var devices = snapshot.Devices.Select(EvaluateDevice).ToArray();

        return snapshot with
        {
            Adapters = adapters,
            Devices = devices,
            Issues = globalIssues.ToList(),
            LimitationCode = string.IsNullOrWhiteSpace(snapshot.LimitationCode) && snapshot.Adapters.Count == 0 && snapshot.AdaptersComplete
                ? "no_adapter"
                : snapshot.LimitationCode,
        };
    }

    private static BluetoothAdapterRecord EvaluateAdapter(BluetoothAdapterRecord adapter)
    {
        var issues = new IssueCollector(adapter.Issues);
        var status = adapter.IsPresent && adapter.RadioState == BluetoothRadioState.On
            ? DeviceStatus.Available
            : DeviceStatus.Partial;

        if (!adapter.IsPresent)
        {
            issues.Add("IssueSourceUnavailable", IssueSeverity.Warning, adapter.Identity.StableId);
            return adapter with { Status = DeviceStatus.Unavailable, Issues = issues.ToList() };
        }

        switch (adapter.RadioState)
        {
            case BluetoothRadioState.On:
                break;
            case BluetoothRadioState.Off:
                status = DeviceStatus.Partial;
                issues.Add("IssueBluetoothRadioOff", IssueSeverity.Warning, adapter.Identity.StableId);
                break;
            case BluetoothRadioState.Disabled:
                status = DeviceStatus.Partial;
                issues.Add("IssueBluetoothRadioDisabled", IssueSeverity.Warning, adapter.Identity.StableId);
                break;
            default:
                status = DeviceStatus.Partial;
                issues.Add("IssueSourceUnavailable", IssueSeverity.Warning, adapter.Identity.StableId);
                break;
        }

        return adapter with { Status = status, Issues = issues.ToList() };
    }

    private static BluetoothDeviceRecord EvaluateDevice(BluetoothDeviceRecord device)
    {
        var issues = new IssueCollector(device.Issues);
        var connectionState = device.IsConnected ? BluetoothConnectionState.Connected : device.ConnectionState;
        var status = connectionState switch
        {
            BluetoothConnectionState.Connected => DeviceStatus.Available,
            BluetoothConnectionState.Paired => DeviceStatus.Partial,
            BluetoothConnectionState.Disconnected => DeviceStatus.Partial,
            _ => DeviceStatus.Partial,
        };

        if (connectionState == BluetoothConnectionState.Paired)
        {
            issues.Add("IssueBluetoothPairedOnly", IssueSeverity.Info, device.Identity.StableId);
        }
        else if (connectionState == BluetoothConnectionState.Unknown)
        {
            issues.Add("IssueBluetoothDeviceUnknown", IssueSeverity.Info, device.Identity.StableId);
        }

        if (device.Category == BluetoothDeviceCategory.Unknown)
        {
            issues.Add("IssueBluetoothDeviceUnknown", IssueSeverity.Info, device.Identity.StableId);
        }

        var battery = device.Battery;
        var limitation = device.LimitationCode;
        if (battery is not null && (battery.Percent < 0 || battery.Percent > 100))
        {
            battery = null;
            limitation = "battery_invalid";
        }

        if (battery is null && (device.IsPaired || connectionState == BluetoothConnectionState.Connected))
        {
            limitation ??= "battery_unavailable";
            issues.Add("IssueBluetoothBatteryUnavailable", IssueSeverity.Info, device.Identity.StableId);
        }

        if (connectionState == BluetoothConnectionState.Unknown)
        {
            status = DeviceStatus.Partial;
        }

        return device with
        {
            ConnectionState = connectionState,
            Battery = battery,
            Status = status,
            LimitationCode = limitation,
            Issues = issues.ToList(),
        };
    }

}
