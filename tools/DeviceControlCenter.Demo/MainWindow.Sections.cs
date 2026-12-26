using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HostAgent.DeviceControlCenter.Diagnostics;
using HostAgent.DeviceControlCenter.Models;

namespace DeviceControlCenter.Demo;

public partial class MainWindow
{
    private string YesNo(bool? value) =>
        value is bool flag ? T(flag ? "CommonYes" : "CommonNo") : T("CommonUnknown");

    private string ValueOrNotAvailable(string? value) =>
        string.IsNullOrWhiteSpace(value) ? T("CommonNotAvailable") : value;

    private string PercentText(float? value) =>
        value is float percent && float.IsFinite(percent)
            ? Math.Round(Math.Clamp(percent, 0f, 1f) * 100f).ToString("0", localization.Culture) + " %"
            : T("CommonNotAvailable");

    private string AudioEndpointStateKey(AudioEndpointState state) => state switch
    {
        AudioEndpointState.Active => "AudioEndpointActive",
        AudioEndpointState.Disabled => "AudioEndpointDisabled",
        AudioEndpointState.NotPresent => "AudioEndpointNotPresent",
        AudioEndpointState.Unplugged => "AudioEndpointUnplugged",
        _ => "AudioEndpointUnknown",
    };

    private string AudioServiceStatusKey(AudioServiceStatus status) => status switch
    {
        AudioServiceStatus.Running => "AudioServiceRunning",
        AudioServiceStatus.Stopped => "AudioServiceStopped",
        AudioServiceStatus.AccessDenied => "AudioServiceAccessDenied",
        _ => "AudioServiceUnknown",
    };

    private string AudioKindText(AudioEndpointKind kind) =>
        T(kind == AudioEndpointKind.Playback ? "AudioPlayback" : "AudioCapture");

    private string RolesText(AudioDeviceRoles roles)
    {
        var parts = new List<string>();
        if (roles.HasFlag(AudioDeviceRoles.Console))
        {
            parts.Add(T("AudioRoleConsole"));
        }

        if (roles.HasFlag(AudioDeviceRoles.Multimedia))
        {
            parts.Add(T("AudioRoleMultimedia"));
        }

        if (roles.HasFlag(AudioDeviceRoles.Communications))
        {
            parts.Add(T("AudioRoleCommunications"));
        }

        return parts.Count == 0 ? T("CommonNone") : string.Join(", ", parts);
    }

    private string AudioSessionStateKey(AudioSessionState state) => state switch
    {
        AudioSessionState.Active => "AudioEndpointActive",
        AudioSessionState.Inactive => "AudioSessionInactive",
        AudioSessionState.Expired => "AudioSessionExpired",
        _ => "AudioEndpointUnknown",
    };

    private string BluetoothRadioKey(BluetoothRadioState state) => state switch
    {
        BluetoothRadioState.On => "BluetoothRadioOn",
        BluetoothRadioState.Off => "BluetoothRadioOff",
        BluetoothRadioState.Disabled => "BluetoothRadioDisabled",
        _ => "BluetoothRadioUnknown",
    };

    private string BluetoothConnectionKey(BluetoothConnectionState state) => state switch
    {
        BluetoothConnectionState.Paired => "BluetoothPaired",
        BluetoothConnectionState.Connected => "BluetoothConnected",
        BluetoothConnectionState.Disconnected => "BluetoothDisconnected",
        _ => "BluetoothUnknown",
    };

    private string BluetoothCategoryKey(BluetoothDeviceCategory category) => category switch
    {
        BluetoothDeviceCategory.Headphones => "BluetoothCategoryHeadphones",
        BluetoothDeviceCategory.Speakers => "BluetoothCategorySpeakers",
        BluetoothDeviceCategory.Mouse => "BluetoothCategoryMouse",
        BluetoothDeviceCategory.Keyboard => "BluetoothCategoryKeyboard",
        BluetoothDeviceCategory.Gamepad => "BluetoothCategoryGamepad",
        BluetoothDeviceCategory.Other => "BluetoothCategoryOther",
        _ => "BluetoothCategoryUnknown",
    };

    private void BuildAudioSection()
    {
        AudioPanel.Children.Clear();
        if (snapshot is null)
        {
            AddLoadingCard(AudioPanel);
            return;
        }

        var audio = snapshot.Audio;
        var before = displayedDeviceCount;
        AddSectionHeaderCard(
            AudioPanel,
            SectionCodes.Audio,
            "SectionAudio",
            actions => actions.Children.Add(CreateButton(T("AudioOpenSettings"), OpenSoundSettings)),
            body =>
            {
                body.Children.Add(CreateText(
                    $"{T("AudioServiceStatus")}: {T(AudioServiceStatusKey(audio.ServiceStatus))}",
                    13,
                    margin: new Thickness(0, 8, 0, 0)));
                if (audio.Issues.Count > 0)
                {
                    AddIssueList(body, audio.Issues, includeTitle: true);
                }
            });

        if (audio.Endpoints.Count == 0)
        {
            AddEmptyNotice(AudioPanel, "AudioNoDevices");
            return;
        }

        AddAudioGroup(AudioPanel, audio.Endpoints.Where(endpoint => endpoint.Kind == AudioEndpointKind.Playback).ToArray(), "AudioPlayback");
        AddAudioGroup(AudioPanel, audio.Endpoints.Where(endpoint => endpoint.Kind == AudioEndpointKind.Capture).ToArray(), "AudioCapture");
        if (displayedDeviceCount == before)
        {
            AddEmptyNotice(AudioPanel, "NoItems");
        }
    }

    private void AddAudioGroup(Panel parent, IReadOnlyList<AudioEndpointRecord> endpoints, string titleKey)
    {
        if (endpoints.Count == 0)
        {
            return;
        }

        AddGroupTitle(parent, titleKey, endpoints.Count);
        foreach (var endpoint in endpoints)
        {
            AddAudioEndpointCard(parent, endpoint);
        }
    }

    private void AddAudioEndpointCard(Panel parent, AudioEndpointRecord endpoint)
    {
        var kindText = AudioKindText(endpoint.Kind);
        var stateText = T(AudioEndpointStateKey(endpoint.EndpointState));
        var subtitle = $"{kindText} • {stateText}" + (endpoint.IsDefault ? $" • {T("AudioDefault")}" : string.Empty);
        var summary = new List<string>
        {
            $"{T("CommonStatus")}: {stateText}",
            $"{T("AudioDefaultRoles")}: {RolesText(endpoint.DefaultRoles)}",
            $"{T("CommonVolume")}: {PercentText(endpoint.Volume)}",
            $"{T("CommonMute")}: {YesNo(endpoint.Muted)}",
        };
        if (endpoint.Muted == true)
        {
            summary.Add(T("AudioMuted"));
        }

        var details = new List<DeviceDetailLine>
        {
            new(T("AudioEndpointType"), kindText),
            new(T("CommonStatus"), stateText),
            new(T("AudioDefaultRoles"), RolesText(endpoint.DefaultRoles)),
            new(T("CommonVolume"), PercentText(endpoint.Volume)),
            new(T("CommonMute"), YesNo(endpoint.Muted)),
            new(T("CommonSessions"), endpoint.Sessions.Count.ToString(localization.Culture)),
        };
        if (!string.IsNullOrWhiteSpace(endpoint.InterfaceName))
        {
            details.Add(new DeviceDetailLine(T("AudioInterface"), endpoint.InterfaceName));
        }

        if (!string.IsNullOrWhiteSpace(endpoint.EnumeratorName))
        {
            details.Add(new DeviceDetailLine(T("CommonEnumerator"), endpoint.EnumeratorName));
        }

        AddDeviceCard(
            parent,
            endpoint,
            subtitle,
            summary,
            details,
            addActions: actions =>
            {
                if (endpoint.EndpointState != AudioEndpointState.Active)
                {
                    return;
                }

                actions.Children.Add(CreateVolumeControlRow(
                    T("AudioVolume"),
                    endpoint.Volume,
                    volume => ApplyEndpointVolume(endpoint, volume)));
                if (endpoint.Muted is bool muted)
                {
                    actions.Children.Add(CreateButton(
                        muted ? T("AudioUnmute") : T("AudioMute"),
                        () => ApplyEndpointMute(endpoint, !muted)));
                }

                if (endpoint.Kind == AudioEndpointKind.Playback && !endpoint.IsDefault)
                {
                    actions.Children.Add(CreateButton(T("AudioSetDefault"), () => SetDefaultAudioEndpoint(endpoint)));
                }
            },
            addExtraBody: body => AddAudioSessions(body, endpoint));
    }

    private void AddAudioSessions(StackPanel body, AudioEndpointRecord endpoint)
    {
        var sessions = endpoint.Sessions
            .Where(session => session.State != AudioSessionState.Expired)
            .ToArray();
        if (!endpoint.SupportsSessionMixer || sessions.Length == 0)
        {
            body.Children.Add(CreateText(
                T("AudioNoSessions"),
                12,
                foreground: FindBrush("MutedBrush", Brushes.Gray),
                margin: new Thickness(0, 10, 0, 0)));
            return;
        }

        var container = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        container.Children.Add(CreateText(
            T("AudioSessions"),
            13,
            FontWeights.SemiBold,
            margin: new Thickness(0, 0, 0, 4)));
        foreach (var session in sessions)
        {
            container.Children.Add(CreateAudioSessionCard(endpoint, session));
        }

        body.Children.Add(container);
    }

    private Border CreateAudioSessionCard(AudioEndpointRecord endpoint, AudioSessionRecord session)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10),
            Margin = new Thickness(0, 4, 0, 0),
        };
        card.SetResourceReference(Border.BackgroundProperty, "AlternateBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var content = new StackPanel();
        var header = new WrapPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(CreateText(
            SessionDisplayName(session),
            13,
            FontWeights.SemiBold,
            margin: new Thickness(0, 0, 8, 4)));
        if (session.IsSystemSounds)
        {
            header.Children.Add(CreateInlineBadge(T("AudioSessionSystem")));
        }

        if (session.IsShared)
        {
            header.Children.Add(CreateInlineBadge(T("AudioSessionShared")));
        }

        if (session.State != AudioSessionState.Active)
        {
            header.Children.Add(CreateInlineBadge(T(AudioSessionStateKey(session.State)), "WarningSurfaceBrush", "WarningBrush"));
        }

        content.Children.Add(header);
        if (!string.IsNullOrWhiteSpace(session.ProcessName))
        {
            content.Children.Add(CreateText(
                $"{T("AudioSessionProcess")}: {session.ProcessName} (PID {session.ProcessId.ToString(localization.Culture)})",
                12,
                foreground: FindBrush("MutedBrush", Brushes.Gray)));
        }

        var controls = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 6, 0, 0),
        };
        if (session.State == AudioSessionState.Active)
        {
            if (string.IsNullOrWhiteSpace(session.IdentityFingerprint) || string.IsNullOrWhiteSpace(session.SessionInstanceId))
            {
                controls.Children.Add(CreateText(
                    $"{T("CommonStatus")}: {T("CommonNotAvailable")}",
                    12,
                    foreground: FindBrush("MutedBrush", Brushes.Gray),
                    margin: new Thickness(0, 0, 0, 8)));
            }
            else
            {
                controls.Children.Add(CreateVolumeControlRow(
                    T("AudioSessionVolume"),
                    session.Volume,
                    volume => ApplySessionVolume(endpoint, session, volume)));
                if (session.Muted is bool muted)
                {
                    controls.Children.Add(CreateButton(
                        muted ? T("AudioUnmute") : T("AudioMute"),
                        () => ApplySessionMute(endpoint, session, !muted)));
                }
                else
                {
                    controls.Children.Add(CreateText(
                        $"{T("CommonMute")}: {T("CommonNotAvailable")}",
                        12,
                        foreground: FindBrush("MutedBrush", Brushes.Gray),
                        margin: new Thickness(0, 0, 0, 8)));
                }
            }
        }
        else
        {
            controls.Children.Add(CreateText(
                $"{T("CommonStatus")}: {T(AudioSessionStateKey(session.State))}",
                12,
                foreground: FindBrush("MutedBrush", Brushes.Gray),
                margin: new Thickness(0, 0, 0, 8)));
        }

        content.Children.Add(controls);
        if (!string.IsNullOrWhiteSpace(session.LimitationCode))
        {
            content.Children.Add(CreateText(
                $"{T("CommonLimitation")}: {LocalizedOrCode(session.LimitationCode)}",
                12,
                foreground: FindBrush("WarningBrush", Brushes.Orange)));
        }

        card.Child = content;
        return card;
    }

    private string SessionDisplayName(AudioSessionRecord session)
    {
        if (!string.IsNullOrWhiteSpace(session.DisplayName))
        {
            return session.DisplayName;
        }

        if (session.IsSystemSounds)
        {
            return T("AudioSessionSystem");
        }

        if (!string.IsNullOrWhiteSpace(session.ProcessName))
        {
            return session.ProcessName;
        }

        return T("AudioSessionApp");
    }

    private void BuildBluetoothSection()
    {
        BluetoothPanel.Children.Clear();
        if (snapshot is null)
        {
            AddLoadingCard(BluetoothPanel);
            return;
        }

        var bluetooth = snapshot.Bluetooth;
        var before = displayedDeviceCount;
        AddSectionHeaderCard(
            BluetoothPanel,
            SectionCodes.Bluetooth,
            "SectionBluetooth",
            actions => actions.Children.Add(CreateButton(T("BluetoothOpenSettings"), OpenBluetoothSettings)),
            body =>
            {
                if (bluetooth.Issues.Count > 0)
                {
                    AddIssueList(body, bluetooth.Issues, includeTitle: true);
                }
            });

        if (bluetooth.Adapters.Count == 0 && bluetooth.Devices.Count == 0)
        {
            AddEmptyNotice(BluetoothPanel, "BluetoothNoAdapter");
            return;
        }

        if (bluetooth.Adapters.Count > 0)
        {
            AddGroupTitle(BluetoothPanel, "BluetoothAdapters", bluetooth.Adapters.Count);
            foreach (var adapter in bluetooth.Adapters)
            {
                AddBluetoothAdapterCard(BluetoothPanel, adapter);
            }
        }
        else
        {
            BluetoothPanel.Children.Add(CreateText(
                T("BluetoothNoAdapter"),
                13,
                foreground: FindBrush("MutedBrush", Brushes.Gray),
                margin: new Thickness(2, 4, 0, 6)));
        }

        if (bluetooth.Devices.Count > 0)
        {
            AddGroupTitle(BluetoothPanel, "BluetoothDevices", bluetooth.Devices.Count);
            foreach (var device in bluetooth.Devices)
            {
                AddBluetoothDeviceCard(BluetoothPanel, device);
            }
        }
        else if (bluetooth.Adapters.Count > 0)
        {
            BluetoothPanel.Children.Add(CreateText(
                T("BluetoothNoDevices"),
                13,
                foreground: FindBrush("MutedBrush", Brushes.Gray),
                margin: new Thickness(2, 4, 0, 6)));
        }

        if (displayedDeviceCount == before)
        {
            AddEmptyNotice(BluetoothPanel, "NoItems");
        }
    }

    private void AddBluetoothAdapterCard(Panel parent, BluetoothAdapterRecord adapter)
    {
        var stateText = T(BluetoothRadioKey(adapter.RadioState));
        var summary = new List<string>
        {
            $"{T("CommonRadioState")}: {stateText}",
            $"{T("CommonAddress")}: {ValueOrNotAvailable(adapter.Address)}",
        };
        var details = new List<DeviceDetailLine>
        {
            new(T("CommonAddress"), ValueOrNotAvailable(adapter.Address)),
            new(T("CommonRadioState"), stateText),
        };
        var subtitleBrush = adapter.RadioState == BluetoothRadioState.On
            ? null
            : FindBrush("WarningBrush", Brushes.Orange);
        AddDeviceCard(
            parent,
            adapter,
            $"{T("BluetoothAdapters")} • {stateText}",
            summary,
            details,
            addActions: actions =>
            {
                if (adapter.RadioState is BluetoothRadioState.On or BluetoothRadioState.Off or BluetoothRadioState.Unknown)
                {
                    actions.Children.Add(CreateButton(
                        adapter.RadioState == BluetoothRadioState.On ? T("BluetoothTurnOff") : T("BluetoothTurnOn"),
                        () => ToggleBluetoothRadio(adapter)));
                }
            },
            subtitleBrush: subtitleBrush);
    }

    private void AddBluetoothDeviceCard(Panel parent, BluetoothDeviceRecord device)
    {
        var categoryText = T(BluetoothCategoryKey(device.Category));
        var stateText = T(BluetoothConnectionKey(device.ConnectionState));
        var summary = new List<string>
        {
            $"{T("CommonConnectionState")}: {stateText}",
            $"{T("CommonPaired")}: {YesNo(device.IsPaired)}",
            $"{T("CommonConnected")}: {YesNo(device.IsConnected)}",
        };
        if (device.Battery is not null)
        {
            summary.Add($"{T("BluetoothBattery")}: {device.Battery.Percent.ToString(localization.Culture)} %");
        }

        var details = new List<DeviceDetailLine>
        {
            new(T("BluetoothCategory"), categoryText),
            new(T("CommonConnectionState"), stateText),
            new(T("CommonPaired"), YesNo(device.IsPaired)),
            new(T("CommonConnected"), YesNo(device.IsConnected)),
        };
        if (!string.IsNullOrWhiteSpace(device.Address))
        {
            details.Add(new DeviceDetailLine(T("BluetoothAddress"), device.Address));
        }

        if (device.Battery is not null)
        {
            details.Add(new DeviceDetailLine(
                T("BluetoothBattery"),
                $"{device.Battery.Percent.ToString(localization.Culture)} % — {device.Battery.Source} — {FormatTime(device.Battery.MeasuredAt)}"));
        }

        var subtitleBrush = device.ConnectionState == BluetoothConnectionState.Connected
            ? null
            : FindBrush("WarningBrush", Brushes.Orange);
        AddDeviceCard(
            parent,
            device,
            $"{categoryText} • {stateText}",
            summary,
            details,
            addActions: actions =>
            {
                if (!device.IsPaired)
                {
                    actions.Children.Add(CreateButton(T("BluetoothPair"), () => PairBluetoothDevice(device)));
                    return;
                }

                actions.Children.Add(device.IsConnected
                    ? CreateButton(T("BluetoothDisconnect"), () => DisconnectBluetoothDevice(device))
                    : CreateButton(T("BluetoothConnect"), () => ConnectBluetoothDevice(device)));
                actions.Children.Add(CreateButton(T("BluetoothRemove"), () => RemoveBluetoothDevice(device)));
            },
            subtitleBrush: subtitleBrush);
    }
}
