using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using HostAgent.DeviceControlCenter.Diagnostics;
using HostAgent.DeviceControlCenter.Localization;
using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Services;

namespace HostAgent.Desktop;

public partial class DeviceCenterWindow : Window
{
    private static readonly TimeSpan AudioActionFreshnessWindow = TimeSpan.FromSeconds(30);
    private const int PrinterJobDisplayLimit = 50;
    private readonly DeviceCenterLocalization _localization;
    private readonly DeviceCenterRefreshCoordinator _refresh;
    private readonly DeviceCenterWindowActions? _actions;
    private readonly Func<DateTimeOffset> _audioClock;
    private readonly DispatcherTimer _audioFreshnessTimer;
    private readonly CancellationTokenSource _windowLifetime = new();
    private DeviceCenterSnapshot? _snapshot;
    private long _viewGeneration;
    private long _audioSelectionGeneration;
    private long _bluetoothSelectionGeneration;
    private bool _refreshInProgress;
    private bool _showingStale;
    private bool _operationInProgress;

    internal DeviceCenterWindow(
        Func<CancellationToken, Task<DeviceCenterSnapshot>> readSnapshot,
        DeviceCenterLocalization localization,
        DeviceCenterWindowActions? actions = null, Func<DateTimeOffset>? audioClock = null)
    {
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
        _refresh = new DeviceCenterRefreshCoordinator(readSnapshot);
        _actions = actions;
        _audioClock = audioClock ?? (() => DateTimeOffset.UtcNow);
        _audioFreshnessTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _audioFreshnessTimer.Tick += (_, _) => RefreshAudioActionAvailability();
        InitializeComponent();
        Title = T("AppTitle");
        TitleText.Text = T("AppTitle");
        OverallStatusText.Text = T("NoSnapshotYet");
        LastUpdatedText.Text = T("NoSnapshotYet");
        LoadRefreshButton.Content = T("Load");
        AudioTab.Header = T("SectionAudio");
        BluetoothTab.Header = T("SectionBluetooth");
        PrintersTab.Header = T("SectionPrinters");
        MonitorsTab.Header = T("SectionMonitors");
        PeripheralsTab.Header = T("SectionPeripherals");
        AudioSettingsButton.Content = T("AudioOpenSettings");
        BluetoothSettingsButton.Content = T("BluetoothOpenSettings");
        PrintersSettingsButton.Content = T("PrintersOpenSettings");
        PrintersQueueText.Text = T("NoSnapshotYet");
        PrinterPauseJobButton.Content = T("PrintersPauseJob");
        PrinterResumeJobButton.Content = T("PrintersResumeJob");
        System.Windows.Automation.AutomationProperties.SetName(PrinterJobSelector, T("PrintersJobs"));
        DisplaySettingsButton.Content = T("MonitorsOpenDisplaySettings");
        DisplaySwitchButton.Content = T("MonitorsOpenDisplaySwitch");
        PeripheralsSettingsButton.Content = T("PeripheralsOpenSettings");
        AudioMuteButton.Content = T("AudioMute");
        AudioVolumeLabel.Text = T("AudioVolume");
        AudioApplyVolumeButton.Content = T("AudioApplyVolume");
        BluetoothRadioOnButton.Content = T("BluetoothTurnOn");
        BluetoothRadioStateText.Text = T("CommonNotAvailable");
        UpdateAudioVolumeValueText();
        SetOperationButtonsEnabled(actions is not null);
        SetEmptyPanel("Audio", "AudioDetailsExpander");
        SetEmptyPanel("Bluetooth", "BluetoothDetailsExpander");
        SetEmptyPanel("Printers", "PrintersDetailsExpander");
        SetEmptyPanel("Monitors", "MonitorsDetailsExpander");
        SetEmptyPanel("Peripherals", "PeripheralsDetailsExpander");
        Loaded += (_, _) => { RefreshAudioActionAvailability(); _audioFreshnessTimer.Start(); };
        Unloaded += (_, _) => _audioFreshnessTimer.Stop();
        Closed += (_, _) =>
        {
            _audioFreshnessTimer.Stop();
            ++_viewGeneration;
            _refresh.Cancel();
            _windowLifetime.Cancel();
        };
    }

    private string T(string key, params object?[] args) => _localization.Text(key, args);

    private void SetEmptyPanel(string prefix, string detailsName)
    {
        ((TextBlock)FindName(prefix + "StatusText")!).Text = T("NoSnapshotYet");
        ((TextBlock)FindName(prefix + "MeasuredAtText")!).Text = string.Empty;
        ((TextBlock)FindName(prefix + "SourceText")!).Text = string.Empty;
        ((TextBlock)FindName(prefix + "SummaryText")!).Text = string.Empty;
        ((TextBlock)FindName(prefix + "ItemsText")!).Text = T("NoSnapshotYet");
        ((Expander)FindName(detailsName)!).Header = T("TechnicalDetails");
        ((TextBlock)FindName(prefix + "DetailsText")!).Text = string.Empty;
    }

    private async void LoadRefreshButton_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void AudioSettingsButton_Click(object sender, RoutedEventArgs e) =>
        await RunSystemActionAsync("AudioOperationStatusText", _actions?.OpenAudioSettings);

    private void AudioOutputSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ++_audioSelectionGeneration;
        if (AudioOutputSelector.SelectedItem is AudioEndpointRecord selected &&
            selected.Volume is float volume && float.IsFinite(volume) && volume is >= 0f and <= 1f)
            AudioVolumeSlider.Value = Math.Round(volume * 100d);
        UpdateAudioVolumeValueText();
        UpdateAudioMuteActionEnabled();
        UpdateAudioVolumeActionEnabled();
    }

    private void AudioVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateAudioVolumeValueText();
        UpdateAudioVolumeActionEnabled();
    }

    private void UpdateAudioVolumeValueText() =>
        AudioVolumeValueText.Text = T("AudioVolumePercent", (int)Math.Round(AudioVolumeSlider.Value));

    private void BluetoothAdapterSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ++_bluetoothSelectionGeneration;
        var selected = BluetoothAdapterSelector.SelectedItem as BluetoothAdapterRecord;
        BluetoothRadioStateText.Text = T(selected is null ? "CommonNotAvailable" : BluetoothRadioStateKey(selected.RadioState));
        UpdateBluetoothRadioActionEnabled();
    }

    private async void BluetoothRadioOnButton_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress) return;
        if (_actions?.SetBluetoothRadio is null || _actions.ConfirmBluetoothRadio is null || !IsLoaded ||
            _refreshInProgress || _snapshot is null || _showingStale ||
            BluetoothAdapterSelector.SelectedItem is not BluetoothAdapterRecord selected ||
            !IsEligibleBluetoothOnTarget(_snapshot, selected, DateTimeOffset.UtcNow))
        {
            if (IsLoaded)
            {
                BluetoothOperationStatusText.Text = T("OpStaleIdentity");
                UpdateBluetoothRadioActionEnabled();
            }
            return;
        }

        var generation = _viewGeneration;
        var selectionGeneration = _bluetoothSelectionGeneration;
        var targetId = selected.Identity.StableId;
        var fingerprint = selected.IdentityFingerprint;
        var confirmation = T("BluetoothConfirmTurnOnTarget", selected.DisplayName, targetId);
        _operationInProgress = true;
        SetOperationButtonsEnabled(false);
        try
        {
            if (!_actions.ConfirmBluetoothRadio(confirmation))
            {
                if (IsLoaded) BluetoothOperationStatusText.Text = T("OpCancelled");
                return;
            }

            if (!IsLoaded || generation != _viewGeneration || selectionGeneration != _bluetoothSelectionGeneration ||
                _refreshInProgress || _snapshot is null || _showingStale ||
                BluetoothAdapterSelector.SelectedItem is not BluetoothAdapterRecord current ||
                !string.Equals(current.Identity.StableId, targetId, StringComparison.Ordinal) ||
                !string.Equals(current.IdentityFingerprint, fingerprint, StringComparison.Ordinal) ||
                current.RadioState != BluetoothRadioState.Off ||
                !IsEligibleBluetoothOnTarget(_snapshot, current, DateTimeOffset.UtcNow))
            {
                if (IsLoaded) BluetoothOperationStatusText.Text = T("OpStaleIdentity");
                return;
            }

            BluetoothOperationStatusText.Text = T("OpInProgress");
            var result = await _actions.SetBluetoothRadio(
                targetId, fingerprint, true, true, _windowLifetime.Token);
            if (!IsLoaded) return;
            var reportableResult = IsExactBluetoothRadioConfirmation(result, targetId)
                ? result
                : result.Outcome == OperationOutcome.Confirmed
                    ? new OperationResult(
                        OperationOutcome.ReadbackFailed,
                        "ActionBluetoothRadio",
                        targetId,
                        result.Timestamp,
                        "ErrReadbackUnverified",
                        "operation_result_mismatch",
                        "unverified")
                    {
                        SystemMayHaveChanged = true,
                    }
                    : result;
            BluetoothOperationStatusText.Text = DeviceCenterViewLogic.DescribeOperationResult(_localization, reportableResult);
            if (DeviceCenterViewLogic.RequiresRefreshAfterOperation(reportableResult))
                await RefreshAsync();
        }
        catch (OperationCanceledException)
        {
            if (IsLoaded) BluetoothOperationStatusText.Text = T("OpCancelled");
        }
        catch (Exception)
        {
            if (IsLoaded) BluetoothOperationStatusText.Text = $"{T("OpFailed")} — {T("ErrApiFailure")}";
        }
        finally
        {
            _operationInProgress = false;
            if (IsLoaded) SetOperationButtonsEnabled(_actions is not null);
        }
    }

    private static bool IsExactBluetoothRadioConfirmation(OperationResult result, string targetId) =>
        result.Outcome == OperationOutcome.Confirmed &&
        string.Equals(result.ActionCode, "ActionBluetoothRadio", StringComparison.Ordinal) &&
        string.Equals(result.TargetId, targetId, StringComparison.Ordinal) &&
        string.Equals(result.ReadbackSummary, "On", StringComparison.OrdinalIgnoreCase);

    private async void AudioApplyVolumeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress) return;
        if (_actions?.SetEndpointVolume is null || _actions.ConfirmEndpointVolume is null || !IsLoaded ||
            _refreshInProgress ||
            _snapshot is null || _showingStale || AudioOutputSelector.SelectedItem is not AudioEndpointRecord selected ||
            !IsEligibleVolumeTarget(_snapshot, selected, _audioClock()) ||
            !double.IsFinite(AudioVolumeSlider.Value) || AudioVolumeSlider.Value is < 0d or > 100d)
        {
            if (IsLoaded)
            {
                AudioOperationStatusText.Text = T(AudioSnapshotExpired() ? "AudioRefreshBeforeAction" : "OpStaleIdentity");
                UpdateAudioVolumeActionEnabled();
            }
            return;
        }

        var generation = _viewGeneration;
        var selectionGeneration = _audioSelectionGeneration;
        var targetId = selected.Identity.StableId;
        var fingerprint = selected.IdentityFingerprint;
        var priorVolume = selected.Volume;
        var requestedPercent = (int)Math.Round(AudioVolumeSlider.Value);
        var requestedVolume = requestedPercent / 100f;
        var targetLabel = AudioConfirmationTarget(selected);
        var confirmation = T("AudioConfirmVolumeFriendly", requestedPercent, targetLabel);
        _operationInProgress = true;
        SetOperationButtonsEnabled(false);
        try
        {
            if (!_actions.ConfirmEndpointVolume(confirmation))
            {
                if (IsLoaded) AudioOperationStatusText.Text = T("OpCancelled");
                return;
            }

            if (!IsLoaded || generation != _viewGeneration || selectionGeneration != _audioSelectionGeneration ||
                _refreshInProgress || _snapshot is null ||
                AudioOutputSelector.SelectedItem is not AudioEndpointRecord current ||
                !string.Equals(current.Identity.StableId, targetId, StringComparison.Ordinal) ||
                !string.Equals(current.IdentityFingerprint, fingerprint, StringComparison.Ordinal) ||
                current.Volume != priorVolume || (int)Math.Round(AudioVolumeSlider.Value) != requestedPercent)
            {
                if (IsLoaded) AudioOperationStatusText.Text = T("OpStaleIdentity");
                return;
            }

            var confirmedAt = _audioClock();
            if (AudioSnapshotExpired(confirmedAt))
            {
                AudioOperationStatusText.Text = T("AudioRefreshBeforeAction");
                return;
            }
            if (!IsEligibleVolumeTarget(_snapshot, current, confirmedAt))
            {
                AudioOperationStatusText.Text = T("OpStaleIdentity");
                return;
            }

            AudioOperationStatusText.Text = T("AudioChangeInProgress");
            var result = await _actions.SetEndpointVolume(targetId, fingerprint, requestedVolume, _windowLifetime.Token);
            if (!IsLoaded) return;
            var reportableResult = IsExactAudioVolumeConfirmation(result, targetId, requestedVolume)
                ? result
                : result.Outcome == OperationOutcome.Confirmed
                    ? new OperationResult(
                        OperationOutcome.ReadbackFailed,
                        "ActionAudioVolumeSet",
                        targetId,
                        result.Timestamp,
                        "ErrReadbackUnverified",
                        "operation_result_mismatch",
                        "unverified")
                    {
                        SystemMayHaveChanged = true,
                    }
                    : result;
            AudioOperationStatusText.Text = DescribeAudioReceipt(reportableResult, targetLabel, targetId);
            if (DeviceCenterViewLogic.RequiresRefreshAfterOperation(reportableResult))
                await RefreshAsync();
        }
        catch (OperationCanceledException)
        {
            if (IsLoaded) AudioOperationStatusText.Text = T("OpCancelled");
        }
        catch (Exception)
        {
            if (IsLoaded) AudioOperationStatusText.Text = $"{T("OpFailed")} — {T("ErrApiFailure")}";
        }
        finally
        {
            _operationInProgress = false;
            if (IsLoaded) SetOperationButtonsEnabled(_actions is not null);
        }
    }

    private async void AudioMuteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress) return;
        if (_actions is null || !IsLoaded || _snapshot is null ||
            _showingStale ||
            AudioOutputSelector.SelectedItem is not AudioEndpointRecord selected ||
            !IsEligibleMuteTarget(_snapshot, selected, _audioClock()))
        {
            if (IsLoaded)
            {
                AudioOperationStatusText.Text = T(AudioSnapshotExpired() ? "AudioRefreshBeforeAction" : "OpStaleIdentity");
                UpdateAudioMuteActionEnabled();
            }
            return;
        }

        var generation = _viewGeneration;
        var selectionGeneration = _audioSelectionGeneration;
        var targetId = selected.Identity.StableId;
        var fingerprint = selected.IdentityFingerprint;
        var desiredMuted = !selected.Muted!.Value;
        var confirmKey = desiredMuted ? "AudioConfirmMuteFriendly" : "AudioConfirmUnmuteFriendly";
        var targetLabel = AudioConfirmationTarget(selected);
        var confirmation = T(confirmKey, targetLabel);
        _operationInProgress = true;
        SetOperationButtonsEnabled(false);
        try
        {
            if (!_actions.ConfirmEndpointMute(confirmation))
            {
                if (IsLoaded) AudioOperationStatusText.Text = T("OpCancelled");
                return;
            }

            if (!IsLoaded || generation != _viewGeneration || selectionGeneration != _audioSelectionGeneration || _refreshInProgress ||
                _snapshot is null || AudioOutputSelector.SelectedItem is not AudioEndpointRecord current ||
                !string.Equals(current.Identity.StableId, targetId, StringComparison.Ordinal) ||
                !string.Equals(current.IdentityFingerprint, fingerprint, StringComparison.Ordinal) ||
                current.Muted != !desiredMuted)
            {
                if (IsLoaded) AudioOperationStatusText.Text = T("OpStaleIdentity");
                return;
            }

            var confirmedAt = _audioClock();
            if (AudioSnapshotExpired(confirmedAt))
            {
                AudioOperationStatusText.Text = T("AudioRefreshBeforeAction");
                return;
            }
            if (!IsEligibleMuteTarget(_snapshot, current, confirmedAt))
            {
                AudioOperationStatusText.Text = T("OpStaleIdentity");
                return;
            }

            AudioOperationStatusText.Text = T("AudioChangeInProgress");
            var result = await _actions.SetEndpointMute(
                targetId, fingerprint, desiredMuted, _windowLifetime.Token);
            if (!IsLoaded) return;
            var reportableResult = IsExactAudioMuteConfirmation(result, targetId, desiredMuted)
                ? result
                : result.Outcome == OperationOutcome.Confirmed
                    ? new OperationResult(
                        OperationOutcome.ReadbackFailed,
                        "ActionAudioMuteSet",
                        targetId,
                        result.Timestamp,
                        "ErrReadbackUnverified",
                        "operation_result_mismatch",
                        "unverified")
                    {
                        SystemMayHaveChanged = true,
                    }
                    : result;
            AudioOperationStatusText.Text = DescribeAudioReceipt(reportableResult, targetLabel, targetId);
            if (DeviceCenterViewLogic.RequiresRefreshAfterOperation(reportableResult))
                await RefreshAsync();
        }
        catch (OperationCanceledException)
        {
            if (IsLoaded) AudioOperationStatusText.Text = T("OpCancelled");
        }
        catch (Exception)
        {
            if (IsLoaded) AudioOperationStatusText.Text = $"{T("OpFailed")} — {T("ErrApiFailure")}";
        }
        finally
        {
            _operationInProgress = false;
            if (IsLoaded) SetOperationButtonsEnabled(_actions is not null);
        }
    }

    private string AudioConfirmationTarget(AudioEndpointRecord endpoint)
    {
        // Keep the exact stable ID in dispatch and use it visibly when the friendly name is ambiguous.
        var name = endpoint.DisplayName;
        var unique = !string.IsNullOrWhiteSpace(name) &&
            _snapshot!.Audio.Endpoints.Count(candidate => candidate.Kind == AudioEndpointKind.Playback &&
                string.Equals(candidate.DisplayName, name, StringComparison.OrdinalIgnoreCase)) == 1;
        return unique ? name : T("AudioTechnicalTarget", name, endpoint.Identity.StableId);
    }

    private string DescribeAudioReceipt(OperationResult result, string targetLabel, string targetId)
    {
        // A Confirmed result reaches this method only after the operation-specific identity/value check.
        // SystemMayHaveChanged also marks successful writes for refresh; it is not uncertainty then.
        // Project a localized receipt without changing the original result or its refresh behavior.
        var display = result;
        if (result.Outcome == OperationOutcome.Confirmed)
            display = display with { SystemMayHaveChanged = false };

        if (string.Equals(result.TargetId, targetId, StringComparison.Ordinal))
        {
            if (result.ActionCode == "ActionAudioVolumeSet" &&
                float.TryParse(result.ReadbackSummary, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var actual) &&
                float.IsFinite(actual) && actual is >= 0f and <= 1f)
                display = display with { ReadbackSummary = T("AudioVolumePercent", (int)Math.Round(actual * 100d)) };
            else if (result.ActionCode == "ActionAudioMuteSet" &&
                bool.TryParse(result.ReadbackSummary, out var muted))
                display = display with { ReadbackSummary = T(muted ? "AudioMuted" : "AudioNotMuted") };
        }

        return $"{targetLabel}: {DeviceCenterViewLogic.DescribeOperationResult(_localization, display)}";
    }

    private static bool IsExactAudioMuteConfirmation(OperationResult result, string targetId, bool desiredMuted) =>
        result.Outcome == OperationOutcome.Confirmed &&
        string.Equals(result.ActionCode, "ActionAudioMuteSet", StringComparison.Ordinal) &&
        string.Equals(result.TargetId, targetId, StringComparison.Ordinal) &&
        string.Equals(result.ReadbackSummary, desiredMuted.ToString(), StringComparison.OrdinalIgnoreCase);

    private static bool IsExactAudioVolumeConfirmation(OperationResult result, string targetId, float desiredVolume) =>
        result.Outcome == OperationOutcome.Confirmed &&
        string.Equals(result.ActionCode, "ActionAudioVolumeSet", StringComparison.Ordinal) &&
        string.Equals(result.TargetId, targetId, StringComparison.Ordinal) &&
        float.TryParse(result.ReadbackSummary, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var actualVolume) &&
        float.IsFinite(actualVolume) && actualVolume is >= 0f and <= 1f &&
        Math.Abs(actualVolume - desiredVolume) <= 0.01f;

    private async void BluetoothSettingsButton_Click(object sender, RoutedEventArgs e) =>
        await RunSystemActionAsync("BluetoothOperationStatusText", _actions?.OpenBluetoothSettings);

    private async void PrintersSettingsButton_Click(object sender, RoutedEventArgs e) =>
        await RunSystemActionAsync("PrintersOperationStatusText", _actions?.OpenPrinterSettings);

    private async void DisplaySettingsButton_Click(object sender, RoutedEventArgs e) =>
        await RunSystemActionAsync("MonitorsOperationStatusText", _actions?.OpenDisplaySettings);

    private async void DisplaySwitchButton_Click(object sender, RoutedEventArgs e) =>
        await RunSystemActionAsync("MonitorsOperationStatusText", _actions?.OpenDisplaySwitch);

    private async void PeripheralsSettingsButton_Click(object sender, RoutedEventArgs e) =>
        await RunSystemActionAsync("PeripheralsOperationStatusText", _actions?.OpenPeripheralSettings);

    private async Task RunSystemActionAsync(string statusName, Func<CancellationToken, Task<OperationResult>>? action)
    {
        if (action is null || _operationInProgress || !IsLoaded) return;
        _operationInProgress = true;
        SetOperationButtonsEnabled(false);
        var status = (TextBlock)FindName(statusName)!;
        status.Text = T("OpInProgress");
        try
        {
            var result = await action(_windowLifetime.Token);
            if (IsLoaded)
                status.Text = $"{DeviceCenterViewLogic.DescribeOperationResult(_localization, result)} {T("OpReadbackNotPerformed")}";
        }
        catch (OperationCanceledException)
        {
            if (IsLoaded) status.Text = T("OpCancelled");
        }
        catch (Exception)
        {
            if (IsLoaded) status.Text = $"{T("OpFailed")} — {T("ErrApiFailure")}";
        }
        finally
        {
            _operationInProgress = false;
            if (IsLoaded) SetOperationButtonsEnabled(_actions is not null);
        }
    }

    private void SetOperationButtonsEnabled(bool enabled)
    {
        UpdateAudioMuteActionEnabled(enabled);
        UpdateAudioVolumeActionEnabled(enabled);
        UpdateBluetoothRadioActionEnabled(enabled);
        UpdatePrinterJobActionEnabled(enabled);
        AudioSettingsButton.IsEnabled = enabled;
        BluetoothSettingsButton.IsEnabled = enabled;
        PrintersSettingsButton.IsEnabled = enabled;
        DisplaySettingsButton.IsEnabled = enabled;
        DisplaySwitchButton.IsEnabled = enabled;
        PeripheralsSettingsButton.IsEnabled = enabled;
    }

    private void UpdateAudioMuteActionEnabled(bool actionsEnabled = true)
    {
        var target = AudioOutputSelector.SelectedItem as AudioEndpointRecord;
        var eligible = _actions is not null && actionsEnabled && !_operationInProgress && !_showingStale &&
            !_refreshInProgress && _snapshot is not null && target is not null &&
            IsEligibleMuteTarget(_snapshot, target, _audioClock());
        AudioMuteButton.IsEnabled = eligible;
        if (target?.Muted is bool muted) AudioMuteButton.Content = T(muted ? "AudioUnmute" : "AudioMute");
    }

    private void UpdateAudioVolumeActionEnabled(bool actionsEnabled = true)
    {
        var target = AudioOutputSelector.SelectedItem as AudioEndpointRecord;
        AudioApplyVolumeButton.IsEnabled = _actions?.SetEndpointVolume is not null &&
            _actions.ConfirmEndpointVolume is not null && actionsEnabled && !_operationInProgress &&
            !_showingStale && !_refreshInProgress && _snapshot is not null && target is not null &&
            double.IsFinite(AudioVolumeSlider.Value) && AudioVolumeSlider.Value is >= 0d and <= 100d &&
            IsEligibleVolumeTarget(_snapshot, target, _audioClock());
        if (AudioFreshnessStatusText is { } hint)
        {
            var text = AudioSnapshotExpired() ? T("AudioRefreshBeforeAction") : string.Empty;
            if (hint.Text != text) hint.Text = text;
        }
    }

    private bool AudioSnapshotExpired(DateTimeOffset? checkedAt = null)
    {
        if (_snapshot is null || AudioOutputSelector.SelectedItem is not AudioEndpointRecord target)
            return false;
        var now = checkedAt ?? _audioClock();
        return _showingStale || !IsFresh(target.MeasuredAt, now) || !IsFresh(_snapshot.Audio.MeasuredAt, now);
    }

    // Only re-evaluate the existing snapshot; never query hardware or dispatch an action.
    internal void RefreshAudioActionAvailability()
    {
        UpdateAudioMuteActionEnabled();
        UpdateAudioVolumeActionEnabled();
    }

    private void UpdateBluetoothRadioActionEnabled(bool actionsEnabled = true)
    {
        var target = BluetoothAdapterSelector.SelectedItem as BluetoothAdapterRecord;
        BluetoothRadioOnButton.IsEnabled = _actions?.SetBluetoothRadio is not null &&
            _actions.ConfirmBluetoothRadio is not null && actionsEnabled && !_operationInProgress &&
            !_showingStale && !_refreshInProgress && _snapshot is not null && target is not null &&
            IsEligibleBluetoothOnTarget(_snapshot, target, DateTimeOffset.UtcNow);
    }

    private static bool IsEligibleBluetoothOnTarget(
        DeviceCenterSnapshot snapshot,
        BluetoothAdapterRecord target,
        DateTimeOffset now)
    {
        if (!snapshot.Bluetooth.EnumerationComplete ||
            !target.IsPresent || target.RadioState != BluetoothRadioState.Off ||
            string.IsNullOrWhiteSpace(target.Identity.StableId) || string.IsNullOrWhiteSpace(target.IdentityFingerprint) ||
            !IsFresh(target.MeasuredAt, now) || !IsFresh(snapshot.Bluetooth.MeasuredAt, now))
            return false;

        var matches = snapshot.Bluetooth.Adapters.Where(adapter =>
            string.Equals(adapter.Identity.StableId, target.Identity.StableId, StringComparison.Ordinal)).ToArray();
        return matches.Length == 1 &&
            string.Equals(matches[0].IdentityFingerprint, target.IdentityFingerprint, StringComparison.Ordinal) &&
            matches[0].IsPresent && matches[0].RadioState == BluetoothRadioState.Off;
    }

    private static string BluetoothRadioStateKey(BluetoothRadioState state) => state switch
    {
        BluetoothRadioState.On => "BluetoothRadioOn",
        BluetoothRadioState.Off => "BluetoothRadioOff",
        BluetoothRadioState.Disabled => "BluetoothRadioDisabled",
        _ => "BluetoothRadioUnknown",
    };

    // The overview intentionally counts disabled/disconnected endpoints as partial.
    // That does not make an independently identified active playback endpoint unsafe.
    // Allow only the specific, exhaustively enumerated benign partial case; actual
    // source errors, unknown states and incomplete enumeration remain fail-closed.
    private static bool HasQualifiedAudioSection(DeviceCenterSnapshot snapshot)
    {
        var summary = snapshot.Overview.Sections.SingleOrDefault(section => section.SectionCode == SectionCodes.Audio);
        if (summary?.Status == DeviceStatus.Available) return true;
        if (summary?.Status != DeviceStatus.Partial || !snapshot.Audio.EnumerationComplete ||
            !string.IsNullOrWhiteSpace(snapshot.Audio.LimitationCode) ||
            snapshot.Audio.Issues.Any(issue => issue.IsBlocking || issue.Severity != IssueSeverity.Info))
            return false;

        static bool IsExpectedInactive(AudioEndpointRecord endpoint) =>
            endpoint.Status == DeviceStatus.Unavailable && endpoint.EndpointState is
                AudioEndpointState.Disabled or AudioEndpointState.Unplugged or AudioEndpointState.NotPresent;

        bool IsExpectedIssue(DeviceIssue issue)
        {
            if (issue.IsBlocking) return false;
            if (issue.Severity == IssueSeverity.Info) return true;
            if (issue.Severity != IssueSeverity.Warning) return false;
            return snapshot.Audio.Endpoints.Any(endpoint =>
                string.Equals(endpoint.Identity.StableId, issue.TargetId, StringComparison.Ordinal) &&
                (IsExpectedInactive(endpoint) && (issue.Code is "IssueAudioEndpointDisabled" or "IssueAudioEndpointUnplugged" or "IssueSourceUnavailable") ||
                 endpoint.EndpointState == AudioEndpointState.Active && endpoint.IsDefault && endpoint.Muted == true &&
                 issue.Code == "IssueAudioDefaultOutputMuted"));
        }

        return snapshot.Audio.Endpoints.Any(IsExpectedInactive) &&
            snapshot.Audio.Endpoints.All(endpoint =>
                IsExpectedInactive(endpoint) ||
                (endpoint.Status == DeviceStatus.Available && endpoint.EndpointState == AudioEndpointState.Active)) &&
            summary.Issues.All(IsExpectedIssue);
    }
    private static bool IsEligibleMuteTarget(
        DeviceCenterSnapshot snapshot,
        AudioEndpointRecord target,
        DateTimeOffset now)
    {
        if (!HasQualifiedAudioSection(snapshot) ||
            !snapshot.Audio.PlaybackEndpointsComplete ||
            snapshot.Audio.ServiceStatus != AudioServiceStatus.Running ||
            target.Kind != AudioEndpointKind.Playback ||
            target.EndpointState != AudioEndpointState.Active ||
            target.Status != DeviceStatus.Available ||
            target.Muted is null ||
            string.IsNullOrWhiteSpace(target.Identity.StableId) ||
            string.IsNullOrWhiteSpace(target.IdentityFingerprint) ||
            !IsFresh(target.MeasuredAt, now) ||
            !IsFresh(snapshot.Audio.MeasuredAt, now))
        {
            return false;
        }

        var matches = snapshot.Audio.Endpoints.Where(endpoint =>
            string.Equals(endpoint.Identity.StableId, target.Identity.StableId, StringComparison.Ordinal)).ToArray();
        return matches.Length == 1 &&
            string.Equals(matches[0].IdentityFingerprint, target.IdentityFingerprint, StringComparison.Ordinal) &&
            matches[0].Kind == AudioEndpointKind.Playback &&
            matches[0].EndpointState == AudioEndpointState.Active &&
            matches[0].Muted is not null;
    }

    private static bool IsEligibleVolumeTarget(
        DeviceCenterSnapshot snapshot,
        AudioEndpointRecord target,
        DateTimeOffset now)
    {
        if (!HasQualifiedAudioSection(snapshot) || !snapshot.Audio.PlaybackEndpointsComplete ||
            snapshot.Audio.ServiceStatus != AudioServiceStatus.Running || target.Kind != AudioEndpointKind.Playback ||
            target.EndpointState != AudioEndpointState.Active || target.Status != DeviceStatus.Available ||
            target.Volume is not float volume || !float.IsFinite(volume) || volume is < 0f or > 1f ||
            string.IsNullOrWhiteSpace(target.Identity.StableId) || string.IsNullOrWhiteSpace(target.IdentityFingerprint) ||
            !IsFresh(target.MeasuredAt, now) || !IsFresh(snapshot.Audio.MeasuredAt, now))
            return false;

        var matches = snapshot.Audio.Endpoints.Where(endpoint =>
            string.Equals(endpoint.Identity.StableId, target.Identity.StableId, StringComparison.Ordinal)).ToArray();
        return matches.Length == 1 &&
            string.Equals(matches[0].IdentityFingerprint, target.IdentityFingerprint, StringComparison.Ordinal) &&
            matches[0].Kind == AudioEndpointKind.Playback && matches[0].EndpointState == AudioEndpointState.Active &&
            matches[0].Volume is float exactVolume && float.IsFinite(exactVolume) && exactVolume is >= 0f and <= 1f;
    }

    private static bool IsFresh(DateTimeOffset sample, DateTimeOffset now) =>
        sample != default && sample <= now && now - sample <= AudioActionFreshnessWindow;

    internal async Task RefreshAsync()
    {
        var generation = ++_viewGeneration;
        _refreshInProgress = true;
        UpdatePrinterJobActionEnabled();
        UpdateAudioMuteActionEnabled();
        UpdateAudioVolumeActionEnabled();
        UpdateBluetoothRadioActionEnabled();
        LoadRefreshButton.Content = T("Refresh");
        BusyIndicator.Visibility = Visibility.Visible;
        OverallStatusText.Text = T("RefreshInProgress");
        try
        {
            var snapshot = await _refresh.RefreshAsync();
            if (generation != _viewGeneration || snapshot is null) return;
            _snapshot = snapshot;
            _showingStale = false;
            RenderSnapshot(snapshot);
        }
        catch (Exception)
        {
            if (generation != _viewGeneration) return;
            if (_snapshot is not null)
            {
                _showingStale = true;
                RenderSnapshot(_snapshot);
                OverallStatusText.Text = T("RefreshFailedPreviousIsStale");
            }
            else
            {
                OverallStatusText.Text = T("StatusError");
            }
        }
        finally
        {
            if (generation == _viewGeneration)
            {
                _refreshInProgress = false;
                BusyIndicator.Visibility = Visibility.Collapsed;
                UpdateAudioMuteActionEnabled();
                UpdateAudioVolumeActionEnabled();
                UpdateBluetoothRadioActionEnabled();
                UpdatePrinterJobActionEnabled();
            }
        }
    }

    private void RenderSnapshot(DeviceCenterSnapshot snapshot)
    {
        OverallStatusText.Text = T(DeviceCenterViewLogic.StatusKey(snapshot.Overview.Status));
        LastUpdatedText.Text = $"{T("LastUpdated")}: {FormatTime(snapshot.MeasuredAt)}";
        AudioOutputSelector.ItemsSource = snapshot.Audio.Endpoints
            .Where(endpoint => endpoint.Kind == AudioEndpointKind.Playback).ToArray();

        RenderSection("Audio", SectionCodes.Audio, snapshot.Audio.MeasuredAt, snapshot.Audio.Source,
            snapshot.Audio.LimitationCode, snapshot.Audio.Endpoints.Cast<DeviceRecord>().ToArray(), snapshot);
        RenderSection("Bluetooth", SectionCodes.Bluetooth, snapshot.Bluetooth.MeasuredAt, snapshot.Bluetooth.Source,
            snapshot.Bluetooth.LimitationCode,
            snapshot.Bluetooth.Adapters.Cast<DeviceRecord>().Concat(snapshot.Bluetooth.Devices).ToArray(), snapshot);
        ++_bluetoothSelectionGeneration;
        BluetoothAdapterSelector.ItemsSource = snapshot.Bluetooth.Adapters;
        BluetoothAdapterSelector.SelectedItem = null;
        BluetoothRadioStateText.Text = T("CommonNotAvailable");
        RenderSection("Printers", SectionCodes.Printers, snapshot.Printers.MeasuredAt, snapshot.Printers.Source,
            snapshot.Printers.LimitationCode,
            snapshot.Printers.Printers.Cast<DeviceRecord>().Concat(snapshot.Printers.Scanners).ToArray(), snapshot);
        RenderPrinterQueue(snapshot.Printers);
        RenderPrinterJobChoices(snapshot.Printers);
        RenderSection("Monitors", SectionCodes.Monitors, snapshot.Monitors.MeasuredAt, snapshot.Monitors.Source,
            snapshot.Monitors.LimitationCode, snapshot.Monitors.Monitors.Cast<DeviceRecord>().ToArray(), snapshot);
        RenderSection("Peripherals", SectionCodes.Peripherals, snapshot.Peripherals.MeasuredAt, snapshot.Peripherals.Source,
            snapshot.Peripherals.LimitationCode, snapshot.Peripherals.Peripherals.Cast<DeviceRecord>().ToArray(), snapshot);
    }

    private void RenderPrinterQueue(PrinterSnapshot snapshot)
    {
        var lines = new List<string> { T("PrintersJobs") };
        if (_showingStale)
            lines.Add(T("PrintersJobsStale"));

        if (snapshot.Printers.Count == 0)
        {
            lines.Add(T("PrintersNoEntries"));
            PrintersQueueText.Text = string.Join(Environment.NewLine, lines);
            return;
        }

        foreach (var printer in snapshot.Printers)
        {
            lines.Add(printer.DisplayName);
            if (!printer.JobsComplete)
                lines.Add(T("PrintersJobsIncomplete"));

            if (printer.Jobs.Count == 0)
            {
                if (printer.JobsComplete)
                    lines.Add(T("PrintersNoJobs"));
                continue;
            }

            foreach (var job in printer.Jobs.Take(PrinterJobDisplayLimit))
            {
                var state = T(PrintJobStateKey(job.State));
                var pages = job.PageCount is int pageCount ? pageCount.ToString(_localization.Culture) : T("PrintersUnknown");
                var submitted = job.SubmittedAt is DateTimeOffset submittedAt
                    ? FormatTime(submittedAt)
                    : T("PrintersUnknown");
                lines.Add($"{T("PrintersJobId")}: {job.JobId} — {state}; {T("PrintersJobPages")}: {pages}; {T("PrintersJobSubmitted")}: {submitted}");
            }

            if (printer.Jobs.Count > PrinterJobDisplayLimit)
                lines.Add(T("PrintersJobsShowingFirst", PrinterJobDisplayLimit, printer.Jobs.Count));
        }

        PrintersQueueText.Text = string.Join(Environment.NewLine, lines);
    }

    private static string PrintJobStateKey(PrintJobState state) => state switch
    {
        PrintJobState.Paused => "PrintersJobPaused",
        PrintJobState.Normal => "PrintersJobNormal",
        PrintJobState.Error => "PrintersJobError",
        PrintJobState.Printing => "PrintersJobPrinting",
        PrintJobState.Spooling => "PrintersJobSpooling",
        PrintJobState.Deleting => "PrintersJobDeleting",
        PrintJobState.Completed => "PrintersJobCompleted",
        _ => "PrintersJobUnknown",
    };

    private void RenderSection(
        string prefix,
        string sectionCode,
        DateTimeOffset measuredAt,
        string source,
        string? limitationCode,
        IReadOnlyList<DeviceRecord> records,
        DeviceCenterSnapshot snapshot)
    {
        var summary = snapshot.Overview.Sections.SingleOrDefault(section => section.SectionCode == sectionCode);
        if (summary is null)
        {
            ((TextBlock)FindName(prefix + "StatusText")!).Text = T("StatusUnavailable");
            return;
        }

        var stateKey = SectionStatusKey(summary);
        if (_showingStale) stateKey = "StatusStale";
        ((TextBlock)FindName(prefix + "StatusText")!).Text = T(stateKey);
        ((TextBlock)FindName(prefix + "MeasuredAtText")!).Text = $"{T("MeasuredAt")}: {FormatTime(measuredAt)}";
        ((TextBlock)FindName(prefix + "SourceText")!).Text = $"{T("Source")}: {SafeSource(source)}";
        ((TextBlock)FindName(prefix + "SummaryText")!).Text = T("SectionItemSummary", summary.TotalCount, summary.ProblemCount);

        var items = records.Select(record => $"• {record.DisplayName} — {T(DeviceCenterViewLogic.StatusKey(record.Status))}").ToArray();
        ((TextBlock)FindName(prefix + "ItemsText")!).Text = items.Length > 0
            ? string.Join(Environment.NewLine, items)
            : stateKey == "StatusEmpty" ? T("EmptySourceResult") : T("CommonNotAvailable");

        var detailLines = new List<string>();
        if (!string.IsNullOrWhiteSpace(limitationCode))
            detailLines.Add($"{T("CommonLimitation")}: {DeviceCenterViewLogic.LocalizeOrCode(_localization, limitationCode)}");
        detailLines.AddRange(records.Select(record => $"{T("CommonIdentity")}: {record.Identity.StableId}"));
        detailLines.AddRange(summary.Issues.Select(issue => issue.TargetId is null
            ? DeviceCenterViewLogic.LocalizeOrCode(_localization, issue.Code)
            : $"{DeviceCenterViewLogic.LocalizeOrCode(_localization, issue.Code)} ({T("CommonIdentity")}: {issue.TargetId})"));
        ((TextBlock)FindName(prefix + "DetailsText")!).Text = detailLines.Count > 0
            ? string.Join(Environment.NewLine, detailLines)
            : T("CommonNotAvailable");
    }

    private static string SectionStatusKey(SectionSummary summary)
    {
        if (summary.Status == DeviceStatus.Unavailable && summary.TotalCount == 0)
        {
            if (summary.Issues.Any(issue => issue.Severity == IssueSeverity.Warning)) return "StatusPartial";
            if (!summary.Issues.Any(issue => issue.Severity == IssueSeverity.Error)) return "StatusEmpty";
        }
        return DeviceCenterViewLogic.StatusKey(summary.Status);
    }

    private string FormatTime(DateTimeOffset value) => value == default
        ? T("CommonNotAvailable")
        : value.ToLocalTime().ToString("g", _localization.Culture);

    private string SafeSource(string? source) => string.IsNullOrWhiteSpace(source)
        ? T("CommonNotAvailable")
        : source;
}
