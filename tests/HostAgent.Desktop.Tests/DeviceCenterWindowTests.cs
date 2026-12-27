using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using HostAgent.DeviceControlCenter.Localization;
using HostAgent.DeviceControlCenter.Models;
using HostAgent.Desktop;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class DeviceCenterWindowTests
{
    [Theory]
    [InlineData("en", "Load")]
    [InlineData("cs-CZ", "Načíst")]
    [InlineData("de", "Laden")]
    public async Task Opening_view_does_not_read_until_explicit_load_and_renders_per_section_evidence(string language, string expectedLoad)
    {
        await StaTest.RunAsync(() =>
        {
            var reads = 0;
            var localization = new DeviceCenterLocalization(language);
            var snapshot = SampleSnapshot();
            var window = new DeviceCenterWindow(_ =>
            {
                reads++;
                return Task.FromResult(snapshot);
            }, localization);
            window.Show();
            try
            {
                Assert.Equal(0, reads);
                Assert.Equal(localization.Text("NoSnapshotYet"), Text(window, "AudioStatusText"));
                var button = Assert.IsType<Button>(window.FindName("LoadRefreshButton"));
                Assert.Equal(expectedLoad, button.Content);
                Assert.False(Assert.IsType<Button>(window.FindName("AudioSettingsButton")).IsEnabled);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                Assert.Equal(1, reads);
                Assert.Equal(localization.Text("StatusEmpty"), Text(window, "AudioStatusText"));
                Assert.Equal(localization.Text("StatusPartial"), Text(window, "BluetoothStatusText"));
                Assert.Equal(localization.Text("StatusError"), Text(window, "PrintersStatusText"));
                Assert.Equal(localization.Text("StatusAvailable"), Text(window, "MonitorsStatusText"));
                Assert.Equal(localization.Text("StatusNotSupported"), Text(window, "PeripheralsStatusText"));
                Assert.Contains("snapshot-audio", Text(window, "AudioSourceText"), StringComparison.Ordinal);
                Assert.Contains(snapshot.MeasuredAt.ToLocalTime().ToString("g", localization.Culture),
                    Text(window, "AudioMeasuredAtText"), StringComparison.Ordinal);
                Assert.Contains("Primary display", Text(window, "MonitorsItemsText"), StringComparison.Ordinal);
                Assert.DoesNotContain("opaque-monitor-id", Text(window, "MonitorsItemsText"), StringComparison.Ordinal);
                Assert.Contains("opaque-monitor-id", Text(window, "MonitorsDetailsText"), StringComparison.Ordinal);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Refresh_coordinator_discards_a_late_result_from_a_superseded_request()
    {
        var completions = new List<TaskCompletionSource<DeviceCenterSnapshot>>();
        var coordinator = new DeviceCenterRefreshCoordinator(_ =>
        {
            var completion = new TaskCompletionSource<DeviceCenterSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            completions.Add(completion);
            return completion.Task;
        });

        Assert.Empty(completions);
        var firstRequest = coordinator.RefreshAsync();
        var secondRequest = coordinator.RefreshAsync();
        Assert.Equal(2, completions.Count);
        var latest = SampleSnapshot() with { MeasuredAt = new DateTimeOffset(2026, 12, 26, 12, 2, 0, TimeSpan.Zero) };
        completions[1].SetResult(latest);
        Assert.Same(latest, await secondRequest);
        completions[0].SetResult(SampleSnapshot());
        Assert.Null(await firstRequest);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("cs-CZ")]
    [InlineData("de")]
    public async Task Settings_buttons_call_only_the_matching_typed_provider_and_do_not_claim_device_readback(string language)
    {
        await StaTest.RunAsync(() =>
        {
            var reads = 0;
            var invoked = new List<string>();
            var localization = new DeviceCenterLocalization(language);
            Task<OperationResult> Result(string name, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                invoked.Add(name);
                return Task.FromResult(new OperationResult(
                    OperationOutcome.Accepted, "ActionOpenSystemDialog", null,
                    new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero),
                    Detail: "system_dialog_opened"));
            }

            var actions = new DeviceCenterWindowActions(
                token => Result("audio", token),
                token => Result("bluetooth", token),
                token => Result("printers", token),
                token => Result("display", token),
                token => Result("display-switch", token),
                token => Result("projection", token),
                token => Result("peripherals", token));
            var window = new DeviceCenterWindow(_ =>
            {
                reads++;
                return Task.FromResult(SampleSnapshot());
            }, localization, actions);
            window.Show();
            try
            {
                Assert.Equal(0, reads);
                (string Button, string ExpectedAction, string Status)[] buttonActions =
                {
                    ("AudioSettingsButton", "audio", "AudioOperationStatusText"),
                    ("BluetoothSettingsButton", "bluetooth", "BluetoothOperationStatusText"),
                    ("PrintersSettingsButton", "printers", "PrintersOperationStatusText"),
                    ("DisplaySettingsButton", "display", "MonitorsOperationStatusText"),
                    ("DisplaySwitchButton", "display-switch", "MonitorsOperationStatusText"),
                    ("ProjectionSettingsButton", "projection", "MonitorsOperationStatusText"),
                    ("PeripheralsSettingsButton", "peripherals", "PeripheralsOperationStatusText"),
                };

                foreach (var (buttonName, expectedAction, statusName) in buttonActions)
                {
                    Assert.IsType<Button>(window.FindName(buttonName))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(expectedAction, Assert.Single(invoked));
                    Assert.Contains(localization.Text("OpSystemDialogOpened"), Text(window, statusName), StringComparison.Ordinal);
                    Assert.Contains(localization.Text("OpReadbackNotPerformed"), Text(window, statusName), StringComparison.Ordinal);
                    Assert.Equal(0, reads);
                    invoked.Clear();
                }
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Failed_settings_launch_is_reported_as_failed_without_refresh_or_success_claim()
    {
        await StaTest.RunAsync(() =>
        {
            var reads = 0;
            var localization = new DeviceCenterLocalization("en");
            Task<OperationResult> Failed(CancellationToken _) => Task.FromResult(new OperationResult(
                OperationOutcome.Failed, "ActionOpenSystemDialog", null,
                new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero), "ErrApiFailure"));
            var window = new DeviceCenterWindow(_ =>
            {
                reads++;
                return Task.FromResult(SampleSnapshot());
            }, localization, new DeviceCenterWindowActions(Failed, Failed, Failed, Failed, Failed, Failed, Failed));
            window.Show();
            try
            {
                Assert.IsType<Button>(window.FindName("AudioSettingsButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var status = Text(window, "AudioOperationStatusText");
                Assert.Contains(localization.Text("OpFailed"), status, StringComparison.Ordinal);
                Assert.DoesNotContain(localization.Text("OpConfirmed"), status, StringComparison.Ordinal);
                Assert.Equal(0, reads);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    private static string Text(Window window, string name) => Assert.IsType<TextBlock>(window.FindName(name)).Text;

    private static DeviceCenterSnapshot SampleSnapshot()
    {
        var now = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var monitor = new MonitorRecord
        {
            Identity = new DeviceIdentity("monitor", "opaque-monitor-id"),
            DisplayName = "Primary display",
            Status = DeviceStatus.Available,
            MeasuredAt = now,
            Source = "snapshot-monitors",
            IsPrimary = true,
        };
        return new DeviceCenterSnapshot
        {
            MeasuredAt = now,
            Audio = new AudioSnapshot { MeasuredAt = now, Source = "snapshot-audio", ServiceStatus = AudioServiceStatus.Running },
            Bluetooth = new BluetoothSnapshot { MeasuredAt = now, Source = "snapshot-bluetooth" },
            Printers = new PrinterSnapshot { MeasuredAt = now, Source = "snapshot-printers" },
            Monitors = new MonitorSnapshot { MeasuredAt = now, Source = "snapshot-monitors", Monitors = [monitor] },
            Peripherals = new PeripheralSnapshot { MeasuredAt = now, Source = "snapshot-peripherals" },
            Overview = new DeviceCenterOverview
            {
                MeasuredAt = now,
                Status = DeviceStatus.Error,
                Sections =
                [
                    new(SectionCode("audio"), DeviceStatus.Unavailable, 0, 0, []),
                    new(SectionCode("bluetooth"), DeviceStatus.Partial, 1, 1,
                        [new DeviceIssue("IssueProviderFailed", IssueSeverity.Warning)]),
                    new(SectionCode("printers"), DeviceStatus.Error, 0, 0,
                        [new DeviceIssue("IssueAccessDenied", IssueSeverity.Error)]),
                    new(SectionCode("monitors"), DeviceStatus.Available, 1, 0, []),
                    new(SectionCode("peripherals"), DeviceStatus.NotSupported, 0, 0,
                        [new DeviceIssue("IssueNotSupported", IssueSeverity.Info)]),
                ],
            },
        };

        static string SectionCode(string value) => value;
    }
}
