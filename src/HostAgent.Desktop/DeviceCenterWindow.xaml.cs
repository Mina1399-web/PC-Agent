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
    private readonly DeviceCenterLocalization _localization;
    private readonly DeviceCenterRefreshCoordinator _refresh;
    private readonly DeviceCenterWindowActions? _actions;
    private readonly CancellationTokenSource _windowLifetime = new();
    private DeviceCenterSnapshot? _snapshot;
    private long _viewGeneration;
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
        ProjectionSettingsButton.Content = T("MonitorsOpenProjection");
        PeripheralsSettingsButton.Content = T("PeripheralsOpenSettings");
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

    private async void BluetoothSettingsButton_Click(object sender, RoutedEventArgs e) =>
        await RunSystemActionAsync("BluetoothOperationStatusText", _actions?.OpenBluetoothSettings);

    private async void PrintersSettingsButton_Click(object sender, RoutedEventArgs e) =>
        await RunSystemActionAsync("PrintersOperationStatusText", _actions?.OpenPrinterSettings);

    private async void DisplaySettingsButton_Click(object sender, RoutedEventArgs e) =>
        await RunSystemActionAsync("MonitorsOperationStatusText", _actions?.OpenDisplaySettings);

    private async void DisplaySwitchButton_Click(object sender, RoutedEventArgs e) =>
        await RunSystemActionAsync("MonitorsOperationStatusText", _actions?.OpenDisplaySwitch);

    private async void ProjectionSettingsButton_Click(object sender, RoutedEventArgs e) =>
        await RunSystemActionAsync("MonitorsOperationStatusText", _actions?.OpenProjectionSettings);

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
        AudioSettingsButton.IsEnabled = enabled;
        BluetoothSettingsButton.IsEnabled = enabled;
        PrintersSettingsButton.IsEnabled = enabled;
        DisplaySettingsButton.IsEnabled = enabled;
        DisplaySwitchButton.IsEnabled = enabled;
        ProjectionSettingsButton.IsEnabled = enabled;
        PeripheralsSettingsButton.IsEnabled = enabled;
    }

    internal async Task RefreshAsync()
    {
        var generation = ++_viewGeneration;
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
            if (generation == _viewGeneration) BusyIndicator.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderSnapshot(DeviceCenterSnapshot snapshot)
    {
        OverallStatusText.Text = T(DeviceCenterViewLogic.StatusKey(snapshot.Overview.Status));
        LastUpdatedText.Text = $"{T("LastUpdated")}: {FormatTime(snapshot.MeasuredAt)}";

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
