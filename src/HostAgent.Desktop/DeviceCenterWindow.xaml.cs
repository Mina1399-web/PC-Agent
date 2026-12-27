using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using HostAgent.DeviceControlCenter.Diagnostics;
using HostAgent.DeviceControlCenter.Localization;
using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Services;

namespace HostAgent.Desktop;

public partial class DeviceCenterWindow : Window
{
    private static readonly TimeSpan AudioActionFreshnessWindow = TimeSpan.FromSeconds(30);
    private readonly DeviceCenterLocalization _localization;
    private readonly DeviceCenterRefreshCoordinator _refresh;
    private readonly DeviceCenterWindowActions? _actions;
    private readonly CancellationTokenSource _windowLifetime = new();
    private DeviceCenterSnapshot? _snapshot;
    private long _viewGeneration;
    private long _audioSelectionGeneration;
    private bool _refreshInProgress;
    private bool _showingStale;
    private bool _operationInProgress;

    internal DeviceCenterWindow(
        Func<CancellationToken, Task<DeviceCenterSnapshot>> readSnapshot,
        DeviceCenterLocalization localization,
        DeviceCenterWindowActions? actions = null)
    {
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
        _refresh = new DeviceCenterRefreshCoordinator(readSnapshot);
        _actions = actions;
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
        DisplaySettingsButton.Content = T("MonitorsOpenDisplaySettings");
        DisplaySwitchButton.Content = T("MonitorsOpenDisplaySwitch");
        PeripheralsSettingsButton.Content = T("PeripheralsOpenSettings");
        AudioMuteButton.Content = T("AudioMute");
        SetOperationButtonsEnabled(actions is not null);
        SetEmptyPanel("Audio", "AudioDetailsExpander");
        SetEmptyPanel("Bluetooth", "BluetoothDetailsExpander");
        SetEmptyPanel("Printers", "PrintersDetailsExpander");
        SetEmptyPanel("Monitors", "MonitorsDetailsExpander");
        SetEmptyPanel("Peripherals", "PeripheralsDetailsExpander");
        Closed += (_, _) =>
        {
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
        UpdateAudioMuteActionEnabled();
    }

    private async void AudioMuteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress) return;
        if (_actions is null || !IsLoaded || _snapshot is null ||
            _showingStale ||
            AudioOutputSelector.SelectedItem is not AudioEndpointRecord selected ||
            !IsEligibleMuteTarget(_snapshot, selected, DateTimeOffset.UtcNow))
        {
            if (IsLoaded)
            {
                AudioOperationStatusText.Text = T("OpStaleIdentity");
                UpdateAudioMuteActionEnabled();
            }
            return;
        }

        var generation = _viewGeneration;
        var selectionGeneration = _audioSelectionGeneration;
        var targetId = selected.Identity.StableId;
        var fingerprint = selected.IdentityFingerprint;
        var desiredMuted = !selected.Muted!.Value;
        var confirmKey = desiredMuted ? "AudioConfirmMuteTarget" : "AudioConfirmUnmuteTarget";
        var confirmation = T(confirmKey, selected.DisplayName, targetId);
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
                current.Muted != !desiredMuted || _showingStale ||
                !IsEligibleMuteTarget(_snapshot, current, DateTimeOffset.UtcNow))
            {
                if (IsLoaded) AudioOperationStatusText.Text = T("OpStaleIdentity");
                return;
            }

            AudioOperationStatusText.Text = T("OpInProgress");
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
            AudioOperationStatusText.Text = DeviceCenterViewLogic.DescribeOperationResult(_localization, reportableResult);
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

    private static bool IsExactAudioMuteConfirmation(OperationResult result, string targetId, bool desiredMuted) =>
        result.Outcome == OperationOutcome.Confirmed &&
        string.Equals(result.ActionCode, "ActionAudioMuteSet", StringComparison.Ordinal) &&
        string.Equals(result.TargetId, targetId, StringComparison.Ordinal) &&
        string.Equals(result.ReadbackSummary, desiredMuted.ToString(), StringComparison.OrdinalIgnoreCase);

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
            IsEligibleMuteTarget(_snapshot, target, DateTimeOffset.UtcNow);
        AudioMuteButton.IsEnabled = eligible;
        if (target?.Muted is bool muted) AudioMuteButton.Content = T(muted ? "AudioUnmute" : "AudioMute");
    }

    private static bool IsEligibleMuteTarget(
        DeviceCenterSnapshot snapshot,
        AudioEndpointRecord target,
        DateTimeOffset now)
    {
        var summary = snapshot.Overview.Sections.SingleOrDefault(section => section.SectionCode == SectionCodes.Audio);
        if (summary?.Status != DeviceStatus.Available ||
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

    private static bool IsFresh(DateTimeOffset sample, DateTimeOffset now) =>
        sample != default && sample <= now && now - sample <= AudioActionFreshnessWindow;

    internal async Task RefreshAsync()
    {
        var generation = ++_viewGeneration;
        _refreshInProgress = true;
        UpdateAudioMuteActionEnabled();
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
        RenderSection("Printers", SectionCodes.Printers, snapshot.Printers.MeasuredAt, snapshot.Printers.Source,
            snapshot.Printers.LimitationCode,
            snapshot.Printers.Printers.Cast<DeviceRecord>().Concat(snapshot.Printers.Scanners).ToArray(), snapshot);
        RenderSection("Monitors", SectionCodes.Monitors, snapshot.Monitors.MeasuredAt, snapshot.Monitors.Source,
            snapshot.Monitors.LimitationCode, snapshot.Monitors.Monitors.Cast<DeviceRecord>().ToArray(), snapshot);
        RenderSection("Peripherals", SectionCodes.Peripherals, snapshot.Peripherals.MeasuredAt, snapshot.Peripherals.Source,
            snapshot.Peripherals.LimitationCode, snapshot.Peripherals.Peripherals.Cast<DeviceRecord>().ToArray(), snapshot);
    }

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
