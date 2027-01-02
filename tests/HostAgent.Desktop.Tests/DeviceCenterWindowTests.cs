using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using HostAgent.DeviceControlCenter.Diagnostics;
using HostAgent.DeviceControlCenter.Localization;
using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Services;
using HostAgent.DeviceControlCenter.Providers.Live;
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
                (_, _, _, token) => Result("audio-mute", token),
                _ => true,
                token => Result("bluetooth", token),
                token => Result("printers", token),
                token => Result("display", token),
                token => Result("display-switch", token),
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
            }, localization, new DeviceCenterWindowActions(
                Failed, (_, _, _, token) => Failed(token), _ => true,
                Failed, Failed, Failed, Failed, Failed));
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

    [Fact]
    public async Task Audio_mute_confirms_exact_target_and_uses_typed_provider_with_fresh_readback()
    {
        await StaTest.RunAsync(() =>
        {
            var reads = 0;
            var writes = new List<(string Id, string? Fingerprint, bool Muted)>();
            var confirmations = new List<string>();
            var before = SnapshotWithAudio(Endpoint("out-1", "fp-1", muted: false, DateTimeOffset.UtcNow));
            var after = SnapshotWithAudio(Endpoint("out-1", "fp-1", muted: true, DateTimeOffset.UtcNow));
            var localization = new DeviceCenterLocalization("en");
            var window = new DeviceCenterWindow(_ =>
            {
                reads++;
                return Task.FromResult(reads == 1 ? before : after);
            }, localization, new DeviceCenterWindowActions(
                _ => Task.FromResult(SettingsResult()),
                (id, fingerprint, muted, _) =>
                {
                    writes.Add((id, fingerprint, muted));
                    return Task.FromResult(new OperationResult(
                        OperationOutcome.Confirmed, "ActionAudioMuteSet", id,
                        DateTimeOffset.UtcNow, ReadbackSummary: bool.TrueString) { SystemMayHaveChanged = true });
                },
                prompt => { confirmations.Add(prompt); return true; },
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                _ => Task.FromResult(SettingsResult())));
            window.Show();
            try
            {
                Assert.IsType<Button>(window.FindName("LoadRefreshButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var selector = Assert.IsType<ComboBox>(window.FindName("AudioOutputSelector"));
                selector.SelectedItem = before.Audio.Endpoints[0];
                var mute = Assert.IsType<Button>(window.FindName("AudioMuteButton"));
                Assert.True(mute.IsEnabled);
                Assert.Equal(localization.Text("AudioMute"), mute.Content);
                mute.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                Assert.Contains("Speakers out-1", Assert.Single(confirmations), StringComparison.Ordinal);
                var write = Assert.Single(writes);
                Assert.Equal("out-1", write.Id);
                Assert.Equal("fp-1", write.Fingerprint);
                Assert.True(write.Muted);
                Assert.Equal(2, reads);
                Assert.Contains(localization.Text("OpConfirmed"), Text(window, "AudioOperationStatusText"), StringComparison.Ordinal);
                Assert.Contains(localization.Text("AudioMuted"), Text(window, "AudioOperationStatusText"), StringComparison.Ordinal);
                Assert.DoesNotContain(localization.Text("OpSystemMayHaveChanged"), Text(window, "AudioOperationStatusText"), StringComparison.Ordinal);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Audio_mute_changed_selection_after_confirmation_does_not_dispatch_provider_write()
    {
        await StaTest.RunAsync(() =>
        {
            var first = Endpoint("out-1", "fp-1", muted: false, DateTimeOffset.UtcNow);
            var second = Endpoint("out-2", "fp-2", muted: false, DateTimeOffset.UtcNow);
            var snapshot = SnapshotWithAudio(first, second);
            var writes = 0;
            DeviceCenterWindow? window = null;
            var actions = new DeviceCenterWindowActions(
                _ => Task.FromResult(SettingsResult()),
                (_, _, _, _) => { writes++; return Task.FromResult(SettingsResult()); },
                _ =>
                {
                    var selector = Assert.IsType<ComboBox>(window!.FindName("AudioOutputSelector"));
                    selector.SelectedItem = second;
                    selector.SelectedItem = first;
                    return true;
                },
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                _ => Task.FromResult(SettingsResult()));
            window = new DeviceCenterWindow(_ => Task.FromResult(snapshot), new DeviceCenterLocalization("en"), actions);
            window.Show();
            try
            {
                Assert.IsType<Button>(window.FindName("LoadRefreshButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var selector = Assert.IsType<ComboBox>(window.FindName("AudioOutputSelector"));
                selector.SelectedItem = first;
                Assert.True(Assert.IsType<Button>(window.FindName("AudioMuteButton")).IsEnabled);
                Assert.IsType<Button>(window.FindName("AudioMuteButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(0, writes);
                Assert.Equal("out-1", ((AudioEndpointRecord)selector.SelectedItem!).Identity.StableId);
                Assert.Contains(new DeviceCenterLocalization("en").Text("OpStaleIdentity"),
                    Text(window, "AudioOperationStatusText"), StringComparison.Ordinal);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Audio_mute_reentrant_click_during_confirmation_prompts_and_writes_once()
    {
        await StaTest.RunAsync(() =>
        {
            var endpoint = Endpoint("out-1", "fp-1", muted: false, DateTimeOffset.UtcNow);
            var snapshot = SnapshotWithAudio(endpoint);
            var writes = 0;
            var prompts = 0;
            DeviceCenterWindow? window = null;
            var actions = new DeviceCenterWindowActions(
                _ => Task.FromResult(SettingsResult()),
                (id, _, muted, _) =>
                {
                    writes++;
                    return Task.FromResult(new OperationResult(
                        OperationOutcome.Confirmed, "ActionAudioMuteSet", id,
                        DateTimeOffset.UtcNow, ReadbackSummary: muted.ToString()));
                },
                _ =>
                {
                    prompts++;
                    Assert.IsType<Button>(window!.FindName("AudioMuteButton"))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    return true;
                },
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                _ => Task.FromResult(SettingsResult()));
            window = new DeviceCenterWindow(_ => Task.FromResult(snapshot), new DeviceCenterLocalization("en"), actions);
            window.Show();
            try
            {
                Assert.IsType<Button>(window.FindName("LoadRefreshButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsType<ComboBox>(window.FindName("AudioOutputSelector")).SelectedItem = endpoint;
                Assert.IsType<Button>(window.FindName("AudioMuteButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                Assert.Equal(1, prompts);
                Assert.Equal(1, writes);
                Assert.Contains(new DeviceCenterLocalization("en").Text("OpConfirmed"),
                    Text(window, "AudioOperationStatusText"), StringComparison.Ordinal);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("en", false)]
    [InlineData("en", true)]
    [InlineData("cs-CZ", false)]
    [InlineData("de", false)]
    public async Task Audio_volume_apply_confirms_exact_selected_endpoint_and_value(string language, bool duplicateName)
    {
        await StaTest.RunAsync(() =>
        {
            var endpoint = Endpoint("out-1", "fp-1", muted: false, DateTimeOffset.UtcNow) with { Volume = 0.25f, DisplayName = "Speakers" };
            var snapshot = duplicateName
                ? SnapshotWithAudio(endpoint, Endpoint("out-2", "fp-2", false, DateTimeOffset.UtcNow) with { DisplayName = endpoint.DisplayName })
                : SnapshotWithAudio(endpoint);
            var writes = new List<(string Id, string? Fingerprint, float Volume)>();
            var prompts = 0;
            var localization = new DeviceCenterLocalization(language);
            var window = new DeviceCenterWindow(_ => Task.FromResult(snapshot), localization,
                new DeviceCenterWindowActions(
                    _ => Task.FromResult(SettingsResult()),
                    (_, _, _, _) => Task.FromResult(SettingsResult()),
                    _ => true,
                    _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                    _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                    _ => Task.FromResult(SettingsResult()),
                    (id, fingerprint, volume, _) =>
                    {
                        writes.Add((id, fingerprint, volume));
                        return Task.FromResult(new OperationResult(
                            OperationOutcome.Confirmed, "ActionAudioVolumeSet", id, DateTimeOffset.UtcNow,
                            ReadbackSummary: volume.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)) { SystemMayHaveChanged = true });
                    },
                    prompt =>
                    {
                        prompts++;
                        var label = duplicateName ? localization.Text("AudioTechnicalTarget", endpoint.DisplayName, "out-1") : endpoint.DisplayName;
                        Assert.Equal(localization.Text("AudioConfirmVolumeFriendly", 73, label), prompt);
                        Assert.Equal(duplicateName, prompt.Contains("out-1", StringComparison.Ordinal));
                        return true;
                    }));
            window.Show();
            try
            {
                Assert.IsType<Button>(window.FindName("LoadRefreshButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsType<ComboBox>(window.FindName("AudioOutputSelector")).SelectedItem = endpoint;
                var button = Assert.IsType<Button>(window.FindName("AudioApplyVolumeButton"));
                Assert.Equal(localization.Text("AudioApplyVolume"), button.Content);
                Assert.True(button.IsEnabled);
                Assert.Equal(25d, Assert.IsType<Slider>(window.FindName("AudioVolumeSlider")).Value);
                Assert.IsType<Slider>(window.FindName("AudioVolumeSlider")).Value = 73d;
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                Assert.Equal(1, prompts);
                Assert.Equal(new[] { ("out-1", (string?)"fp-1", 0.73f) }, writes);
                var status = Text(window, "AudioOperationStatusText");
                Assert.Contains(endpoint.DisplayName, status, StringComparison.Ordinal);
                Assert.Contains(localization.Text("OpConfirmed"), status, StringComparison.Ordinal);
                Assert.Contains(localization.Text("AudioVolumePercent", 73), status, StringComparison.Ordinal);
                Assert.DoesNotContain("0.73", status, StringComparison.Ordinal);
                Assert.DoesNotContain(localization.Text("OpSystemMayHaveChanged"), status, StringComparison.Ordinal);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("cs-CZ")]
    [InlineData("de")]
    public async Task Audio_expiry_disables_controls_with_localized_refresh_hint_without_writes_or_reads(string language)
    {
        await StaTest.RunAsync(() =>
        {
            var endpoint = Endpoint("out-1", "fp-1", false, DateTimeOffset.UtcNow) with { Volume = 0.25f };
            var snapshot = SnapshotWithAudio(endpoint);
            var now = snapshot.Audio.MeasuredAt;
            var reads = 0;
            var writes = 0;
            var prompts = 0;
            var localization = new DeviceCenterLocalization(language);
            var actions = new DeviceCenterWindowActions(
                _ => Task.FromResult(SettingsResult()), (_, _, _, _) => { writes++; return Task.FromResult(SettingsResult()); }, _ => { prompts++; return true; },
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                (_, _, _, _) => { writes++; return Task.FromResult(SettingsResult()); }, _ => { prompts++; return true; });
            var window = new DeviceCenterWindow(_ => { reads++; return Task.FromResult(snapshot); }, localization, actions, () => now);
            window.Show();
            try
            {
                var refresh = Assert.IsType<Button>(window.FindName("LoadRefreshButton"));
                var selector = Assert.IsType<ComboBox>(window.FindName("AudioOutputSelector"));
                var mute = Assert.IsType<Button>(window.FindName("AudioMuteButton"));
                var volume = Assert.IsType<Button>(window.FindName("AudioApplyVolumeButton"));
                refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                selector.SelectedItem = endpoint;
                Assert.True(mute.IsEnabled);
                Assert.True(volume.IsEnabled);
                var status = Assert.IsType<TextBlock>(window.FindName("AudioOperationStatusText"));
                status.Text = "existing result";
                now = now.AddSeconds(31);
                window.RefreshAudioActionAvailability();
                Assert.False(mute.IsEnabled);
                Assert.False(volume.IsEnabled);
                Assert.Equal(localization.Text("AudioRefreshBeforeAction"), Text(window, "AudioFreshnessStatusText"));
                Assert.Equal("existing result", status.Text);
                Assert.Equal(1, reads);
                volume.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                mute.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(localization.Text("AudioRefreshBeforeAction"), status.Text);
                Assert.Equal(0, prompts);
                Assert.Equal(0, writes);

                endpoint = endpoint with { MeasuredAt = now };
                snapshot = snapshot with { Audio = snapshot.Audio with { MeasuredAt = now, Endpoints = [endpoint] } };
                refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                selector.SelectedItem = endpoint;
                Assert.True(mute.IsEnabled);
                Assert.True(volume.IsEnabled);
                Assert.Equal(string.Empty, Text(window, "AudioFreshnessStatusText"));
                Assert.Equal(2, reads);
                Assert.Equal(0, writes);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Audio_confirmation_expiry_refuses_dispatch_and_reports_expired_not_identity_change(bool volume)
    {
        await StaTest.RunAsync(() =>
        {
            var endpoint = Endpoint("out-1", "fp-1", false, DateTimeOffset.UtcNow) with { Volume = 0.25f };
            var snapshot = SnapshotWithAudio(endpoint);
            var now = snapshot.Audio.MeasuredAt;
            var writes = 0;
            var prompts = 0;
            bool Expire(string _) { prompts++; now = now.AddSeconds(31); return true; }
            var localization = new DeviceCenterLocalization("en");
            var actions = new DeviceCenterWindowActions(
                _ => Task.FromResult(SettingsResult()), (_, _, _, _) => { writes++; return Task.FromResult(SettingsResult()); }, Expire,
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                (_, _, _, _) => { writes++; return Task.FromResult(SettingsResult()); }, Expire);
            var window = new DeviceCenterWindow(_ => Task.FromResult(snapshot), localization, actions, () => now);
            window.Show();
            try
            {
                Assert.IsType<Button>(window.FindName("LoadRefreshButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsType<ComboBox>(window.FindName("AudioOutputSelector")).SelectedItem = endpoint;
                var button = Assert.IsType<Button>(window.FindName(volume ? "AudioApplyVolumeButton" : "AudioMuteButton"));
                Assert.True(button.IsEnabled);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(1, prompts);
                Assert.Equal(0, writes);
                Assert.False(button.IsEnabled);
                Assert.Equal(localization.Text("AudioRefreshBeforeAction"), Text(window, "AudioOperationStatusText"));
                Assert.Equal(localization.Text("AudioRefreshBeforeAction"), Text(window, "AudioFreshnessStatusText"));
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Audio_volume_cancel_does_not_call_provider()
    {
        await StaTest.RunAsync(() =>
        {
            var endpoint = Endpoint("out-1", "fp-1", muted: false, DateTimeOffset.UtcNow) with { Volume = 0.25f };
            var writes = 0;
            var window = new DeviceCenterWindow(_ => Task.FromResult(SnapshotWithAudio(endpoint)), new DeviceCenterLocalization("en"),
                new DeviceCenterWindowActions(
                    _ => Task.FromResult(SettingsResult()), (_, _, _, _) => Task.FromResult(SettingsResult()), _ => true,
                    _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                    _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                    (_, _, _, _) => { writes++; return Task.FromResult(SettingsResult()); }, _ => false));
            window.Show();
            try
            {
                Assert.IsType<Button>(window.FindName("LoadRefreshButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsType<ComboBox>(window.FindName("AudioOutputSelector")).SelectedItem = endpoint;
                Assert.IsType<Button>(window.FindName("AudioApplyVolumeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(0, writes);
                Assert.Contains(new DeviceCenterLocalization("en").Text("OpCancelled"),
                    Text(window, "AudioOperationStatusText"), StringComparison.Ordinal);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Audio_volume_selection_change_during_confirmation_blocks_dispatch()
    {
        await StaTest.RunAsync(() =>
        {
            var first = Endpoint("out-1", "fp-1", muted: false, DateTimeOffset.UtcNow) with { Volume = 0.25f };
            var second = Endpoint("out-2", "fp-2", muted: false, DateTimeOffset.UtcNow) with { Volume = 0.5f };
            DeviceCenterWindow? window = null;
            var writes = 0;
            var actions = new DeviceCenterWindowActions(
                _ => Task.FromResult(SettingsResult()), (_, _, _, _) => Task.FromResult(SettingsResult()), _ => true,
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                (_, _, _, _) => { writes++; return Task.FromResult(SettingsResult()); },
                _ =>
                {
                    Assert.IsType<ComboBox>(window!.FindName("AudioOutputSelector")).SelectedItem = second;
                    return true;
                });
            window = new DeviceCenterWindow(_ => Task.FromResult(SnapshotWithAudio(first, second)), new DeviceCenterLocalization("en"), actions);
            window.Show();
            try
            {
                Assert.IsType<Button>(window.FindName("LoadRefreshButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsType<ComboBox>(window.FindName("AudioOutputSelector")).SelectedItem = first;
                Assert.IsType<Slider>(window.FindName("AudioVolumeSlider")).Value = 80d;
                Assert.IsType<Button>(window.FindName("AudioApplyVolumeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(0, writes);
                Assert.Contains(new DeviceCenterLocalization("en").Text("OpStaleIdentity"),
                    Text(window, "AudioOperationStatusText"), StringComparison.Ordinal);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Audio_volume_refresh_during_confirmation_blocks_dispatch()
    {
        await StaTest.RunAsync(() =>
        {
            var endpoint = Endpoint("out-1", "fp-1", muted: false, DateTimeOffset.UtcNow) with { Volume = 0.25f };
            DeviceCenterWindow? window = null;
            var writes = 0;
            var actions = new DeviceCenterWindowActions(
                _ => Task.FromResult(SettingsResult()), (_, _, _, _) => Task.FromResult(SettingsResult()), _ => true,
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                (_, _, _, _) => { writes++; return Task.FromResult(SettingsResult()); },
                _ =>
                {
                    Assert.IsType<Button>(window!.FindName("LoadRefreshButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    return true;
                });
            window = new DeviceCenterWindow(_ => Task.FromResult(SnapshotWithAudio(endpoint)), new DeviceCenterLocalization("en"), actions);
            window.Show();
            try
            {
                Assert.IsType<Button>(window.FindName("LoadRefreshButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsType<ComboBox>(window.FindName("AudioOutputSelector")).SelectedItem = endpoint;
                Assert.IsType<Slider>(window.FindName("AudioVolumeSlider")).Value = 80d;
                Assert.IsType<Button>(window.FindName("AudioApplyVolumeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(0, writes);
                Assert.Contains(new DeviceCenterLocalization("en").Text("OpStaleIdentity"),
                    Text(window, "AudioOperationStatusText"), StringComparison.Ordinal);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Audio_volume_refresh_already_in_progress_blocks_confirmation_and_dispatch()
    {
        await StaTest.RunAsync(() =>
        {
            var endpoint = Endpoint("out-1", "fp-1", muted: false, DateTimeOffset.UtcNow) with { Volume = 0.25f };
            var snapshot = SnapshotWithAudio(endpoint);
            var secondRead = new TaskCompletionSource<DeviceCenterSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reads = 0;
            var prompts = 0;
            var writes = 0;
            var window = new DeviceCenterWindow(_ =>
            {
                reads++;
                return reads == 1 ? Task.FromResult(snapshot) : secondRead.Task;
            }, new DeviceCenterLocalization("en"),
            new DeviceCenterWindowActions(
                _ => Task.FromResult(SettingsResult()), (_, _, _, _) => Task.FromResult(SettingsResult()), _ => true,
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                (_, _, _, _) => { writes++; return Task.FromResult(SettingsResult()); },
                _ => { prompts++; return true; }));
            window.Show();
            try
            {
                Assert.IsType<Button>(window.FindName("LoadRefreshButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsType<ComboBox>(window.FindName("AudioOutputSelector")).SelectedItem = endpoint;
                Assert.IsType<Slider>(window.FindName("AudioVolumeSlider")).Value = 73d;

                var pendingRefresh = window.RefreshAsync();
                var apply = Assert.IsType<Button>(window.FindName("AudioApplyVolumeButton"));
                Assert.False(apply.IsEnabled);
                apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(0, prompts);
                Assert.Equal(0, writes);

                secondRead.SetResult(snapshot);
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                var frame = new System.Windows.Threading.DispatcherFrame();
                pendingRefresh.ContinueWith(_ =>
                    dispatcher.BeginInvoke(
                        new Action(() => frame.Continue = false)), TaskScheduler.Default);
                System.Windows.Threading.Dispatcher.PushFrame(frame);
                Assert.True(pendingRefresh.IsCompletedSuccessfully);
                Assert.True(apply.IsEnabled);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Audio_volume_mismatched_readback_is_not_reported_as_confirmed()
    {
        await StaTest.RunAsync(() =>
        {
            var endpoint = Endpoint("out-1", "fp-1", muted: false, DateTimeOffset.UtcNow) with { Volume = 0.25f };
            var window = new DeviceCenterWindow(_ => Task.FromResult(SnapshotWithAudio(endpoint)), new DeviceCenterLocalization("en"),
                new DeviceCenterWindowActions(
                    _ => Task.FromResult(SettingsResult()), (_, _, _, _) => Task.FromResult(SettingsResult()), _ => true,
                    _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                    _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                    (id, _, _, _) => Task.FromResult(new OperationResult(
                        OperationOutcome.Confirmed, "ActionAudioVolumeSet", id, DateTimeOffset.UtcNow, ReadbackSummary: "0.91")),
                    _ => true));
            window.Show();
            try
            {
                Assert.IsType<Button>(window.FindName("LoadRefreshButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsType<ComboBox>(window.FindName("AudioOutputSelector")).SelectedItem = endpoint;
                Assert.IsType<Slider>(window.FindName("AudioVolumeSlider")).Value = 73d;
                Assert.IsType<Button>(window.FindName("AudioApplyVolumeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var status = Text(window, "AudioOperationStatusText");
                Assert.Contains(new DeviceCenterLocalization("en").Text("OpReadbackFailed"), status, StringComparison.Ordinal);
                Assert.DoesNotContain(new DeviceCenterLocalization("en").Text("OpConfirmed"), status, StringComparison.Ordinal);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Audio_mute_refresh_started_during_confirmation_invalidates_dispatch()
    {
        await StaTest.RunAsync(() =>
        {
            var endpoint = Endpoint("out-1", "fp-1", muted: false, DateTimeOffset.UtcNow);
            var snapshot = SnapshotWithAudio(endpoint);
            var reads = 0;
            var writes = 0;
            DeviceCenterWindow? window = null;
            var actions = new DeviceCenterWindowActions(
                _ => Task.FromResult(SettingsResult()),
                (_, _, _, _) => { writes++; return Task.FromResult(SettingsResult()); },
                _ =>
                {
                    Assert.False(Assert.IsType<Button>(window!.FindName("AudioMuteButton")).IsEnabled);
                    Assert.IsType<Button>(window.FindName("LoadRefreshButton"))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    return true;
                },
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                _ => Task.FromResult(SettingsResult()));
            window = new DeviceCenterWindow(_ =>
            {
                reads++;
                return Task.FromResult(snapshot);
            }, new DeviceCenterLocalization("en"), actions);
            window.Show();
            try
            {
                Assert.IsType<Button>(window.FindName("LoadRefreshButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsType<ComboBox>(window.FindName("AudioOutputSelector")).SelectedItem = endpoint;
                Assert.IsType<Button>(window.FindName("AudioMuteButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                Assert.Equal(2, reads);
                Assert.Equal(0, writes);
                Assert.Contains(new DeviceCenterLocalization("en").Text("OpStaleIdentity"),
                    Text(window, "AudioOperationStatusText"), StringComparison.Ordinal);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("ActionBluetoothPair", "out-1", "True")]
    [InlineData("ActionAudioMuteSet", "out-2", "True")]
    [InlineData("ActionAudioMuteSet", "out-1", "False")]
    public async Task Audio_mute_mismatched_confirmed_result_is_unverified_and_not_retried(
        string actionCode,
        string targetId,
        string readbackSummary)
    {
        await StaTest.RunAsync(() =>
        {
            var endpoint = Endpoint("out-1", "fp-1", muted: false, DateTimeOffset.UtcNow);
            var snapshot = SnapshotWithAudio(endpoint);
            var writes = 0;
            var reads = 0;
            var localization = new DeviceCenterLocalization("en");
            var window = new DeviceCenterWindow(_ =>
            {
                reads++;
                return Task.FromResult(snapshot);
            }, localization, new DeviceCenterWindowActions(
                _ => Task.FromResult(SettingsResult()),
                (_, _, _, _) =>
                {
                    writes++;
                    return Task.FromResult(new OperationResult(
                        OperationOutcome.Confirmed, actionCode, targetId,
                        DateTimeOffset.UtcNow, ReadbackSummary: readbackSummary));
                },
                _ => true,
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                _ => Task.FromResult(SettingsResult())));
            window.Show();
            try
            {
                Assert.IsType<Button>(window.FindName("LoadRefreshButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsType<ComboBox>(window.FindName("AudioOutputSelector")).SelectedItem = endpoint;
                Assert.IsType<Button>(window.FindName("AudioMuteButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                var status = Text(window, "AudioOperationStatusText");
                Assert.Contains(localization.Text("OpReadbackFailed"), status, StringComparison.Ordinal);
                Assert.DoesNotContain(localization.Text("OpConfirmed"), status, StringComparison.Ordinal);
                Assert.Equal(1, writes);
                Assert.Equal(2, reads);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Audio_mute_unverified_provider_result_is_not_reported_as_confirmed_or_retried()
    {
        await StaTest.RunAsync(() =>
        {
            var endpoint = Endpoint("out-1", "fp-1", muted: false, DateTimeOffset.UtcNow);
            var snapshot = SnapshotWithAudio(endpoint);
            var reads = 0;
            var writes = 0;
            var localization = new DeviceCenterLocalization("en");
            var window = new DeviceCenterWindow(_ =>
            {
                reads++;
                return Task.FromResult(snapshot);
            }, localization, new DeviceCenterWindowActions(
                _ => Task.FromResult(SettingsResult()),
                (id, _, _, _) =>
                {
                    writes++;
                    return Task.FromResult(new OperationResult(
                        OperationOutcome.ReadbackFailed, "ActionAudioMuteSet", id,
                        DateTimeOffset.UtcNow, "ErrReadbackUnverified", ReadbackSummary: "unverified")
                    {
                        SystemMayHaveChanged = true,
                    });
                },
                _ => true,
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                _ => Task.FromResult(SettingsResult())));
            window.Show();
            try
            {
                Assert.IsType<Button>(window.FindName("LoadRefreshButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsType<ComboBox>(window.FindName("AudioOutputSelector")).SelectedItem = endpoint;
                Assert.IsType<Button>(window.FindName("AudioMuteButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var status = Text(window, "AudioOperationStatusText");
                Assert.Contains(localization.Text("OpReadbackFailed"), status, StringComparison.Ordinal);
                Assert.DoesNotContain(localization.Text("OpConfirmed"), status, StringComparison.Ordinal);
                Assert.Contains(localization.Text("OpSystemMayHaveChanged"), status, StringComparison.Ordinal);
                Assert.Equal(1, writes);
                Assert.Equal(2, reads);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Audio_mute_decline_does_not_dispatch_provider_write()
    {
        await StaTest.RunAsync(() =>
        {
            var endpoint = Endpoint("out-1", "fp-1", muted: false, DateTimeOffset.UtcNow);
            var snapshot = SnapshotWithAudio(endpoint);
            var writes = 0;
            var window = new DeviceCenterWindow(_ => Task.FromResult(snapshot), new DeviceCenterLocalization("en"),
                new DeviceCenterWindowActions(
                    _ => Task.FromResult(SettingsResult()),
                    (_, _, _, _) => { writes++; return Task.FromResult(SettingsResult()); },
                    _ => false,
                    _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                    _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                    _ => Task.FromResult(SettingsResult())));
            window.Show();
            try
            {
                Assert.IsType<Button>(window.FindName("LoadRefreshButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsType<ComboBox>(window.FindName("AudioOutputSelector")).SelectedItem = endpoint;
                Assert.IsType<Button>(window.FindName("AudioMuteButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(0, writes);
                Assert.Contains(new DeviceCenterLocalization("en").Text("OpCancelled"),
                    Text(window, "AudioOperationStatusText"), StringComparison.Ordinal);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Audio_mute_is_disabled_for_stale_unknown_or_ambiguous_snapshot()
    {
        await StaTest.RunAsync(() =>
        {
            var now = DateTimeOffset.UtcNow;
            var duplicate = Endpoint("out-1", "fp-1", false, now);
            var snapshots = new[]
            {
                SnapshotWithAudio(Endpoint("out-stale", "fp-stale", false, now.AddSeconds(-31))),
                SnapshotWithAudio(Endpoint("out-unknown", "fp-unknown", null, now)),
                SnapshotWithAudio(duplicate, duplicate with { IdentityFingerprint = "fp-other" }),
            };

            foreach (var snapshot in snapshots)
            {
                var window = new DeviceCenterWindow(_ => Task.FromResult(snapshot), new DeviceCenterLocalization("en"),
                    new DeviceCenterWindowActions(
                        _ => Task.FromResult(SettingsResult()), (_, _, _, _) => Task.FromResult(SettingsResult()),
                        _ => true, _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                        _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                        _ => Task.FromResult(SettingsResult())));
                window.Show();
                try
                {
                    Assert.IsType<Button>(window.FindName("LoadRefreshButton"))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var selector = Assert.IsType<ComboBox>(window.FindName("AudioOutputSelector"));
                    selector.SelectedItem = snapshot.Audio.Endpoints[0];
                    Assert.False(Assert.IsType<Button>(window.FindName("AudioMuteButton")).IsEnabled);
                }
                finally { window.Close(); }
            }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Audio_mute_is_disabled_and_partial_status_is_shown_for_incomplete_playback_inventory()
    {
        await StaTest.RunAsync(() =>
        {
            var endpoint = Endpoint("out-1", "fp-1", muted: false, DateTimeOffset.UtcNow);
            var snapshot = SnapshotWithAudio(false, endpoint);
            var writes = 0;
            var localization = new DeviceCenterLocalization("en");
            var window = new DeviceCenterWindow(_ => Task.FromResult(snapshot), localization,
                new DeviceCenterWindowActions(
                    _ => Task.FromResult(SettingsResult()),
                    (_, _, _, _) => { writes++; return Task.FromResult(SettingsResult()); },
                    _ => true,
                    _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                    _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                    _ => Task.FromResult(SettingsResult())));
            window.Show();
            try
            {
                Assert.IsType<Button>(window.FindName("LoadRefreshButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsType<ComboBox>(window.FindName("AudioOutputSelector")).SelectedItem = endpoint;

                Assert.False(Assert.IsType<Button>(window.FindName("AudioMuteButton")).IsEnabled);
                Assert.False(Assert.IsType<Button>(window.FindName("AudioApplyVolumeButton")).IsEnabled);
                Assert.Equal(localization.Text("StatusPartial"), Text(window, "AudioStatusText"));
                Assert.Equal(0, writes);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("inactive", true)]
    [InlineData("capture-incomplete", false)]
    [InlineData("global-warning", false)]
    [InlineData("unknown-endpoint", false)]
    public async Task Benign_partial_audio_inventory_allows_only_verified_active_endpoint_controls(string scenario, bool eligible)
    {
        await StaTest.RunAsync(() =>
        {
            var now = DateTimeOffset.UtcNow;
            var active = Endpoint("active", "active-fp", false, now) with
                { IsDefault = true, SupportsSessionMixer = true, Volume = 0.74f };
            var disabled = Endpoint("disabled", "disabled-fp", null, now) with
                { EndpointState = AudioEndpointState.Disabled, Volume = null };
            var unplugged = Endpoint("unplugged", "unplugged-fp", null, now) with
                { EndpointState = AudioEndpointState.Unplugged, Volume = null };
            var absent = Endpoint("absent", "absent-fp", null, now) with
                { EndpointState = scenario == "unknown-endpoint" ? AudioEndpointState.Unknown : AudioEndpointState.NotPresent, Volume = null };
            var baseline = SnapshotWithAudio(active, disabled, unplugged, absent);
            var audio = AudioDiagnostics.Evaluate(baseline.Audio with
            {
                CaptureEndpointsComplete = scenario != "capture-incomplete",
                Issues = scenario == "global-warning" ? [new DeviceIssue("IssueSourceUnavailable", IssueSeverity.Warning)] : [],
            });
            var snapshot = baseline with
            {
                Audio = audio,
                Overview = OverviewBuilder.Build(audio, baseline.Bluetooth, baseline.Printers, baseline.Monitors, baseline.Peripherals, now),
            };
            Assert.Equal(DeviceStatus.Partial, snapshot.Overview.Sections.Single(item => item.SectionCode == SectionCodes.Audio).Status);
            var writes = new List<(string Id, string? Fingerprint, float Volume)>();
            var prompts = 0;
            var window = new DeviceCenterWindow(_ => Task.FromResult(snapshot), new DeviceCenterLocalization("en"),
                new DeviceCenterWindowActions(
                    _ => Task.FromResult(SettingsResult()), (_, _, _, _) => Task.FromResult(SettingsResult()),
                    _ => true, _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                    _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                    (id, fingerprint, volume, _) =>
                    {
                        writes.Add((id, fingerprint, volume));
                        return Task.FromResult(new OperationResult(OperationOutcome.Confirmed, "ActionAudioVolumeSet", id,
                            DateTimeOffset.UtcNow, ReadbackSummary: "0.73"));
                    }, _ => { prompts++; return true; }));
            window.Show();
            try
            {
                Assert.IsType<Button>(window.FindName("LoadRefreshButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var selector = Assert.IsType<ComboBox>(window.FindName("AudioOutputSelector"));
                selector.SelectedItem = audio.Endpoints[0];
                var mute = Assert.IsType<Button>(window.FindName("AudioMuteButton"));
                var volume = Assert.IsType<Button>(window.FindName("AudioApplyVolumeButton"));
                Assert.Equal(eligible, mute.IsEnabled);
                Assert.Equal(eligible, volume.IsEnabled);
                if (eligible)
                {
                    Assert.IsType<Slider>(window.FindName("AudioVolumeSlider")).Value = 73d;
                    volume.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(1, prompts);
                    Assert.Equal(("active", (string?)"active-fp", 0.73f), Assert.Single(writes));
                }
                else
                {
                    Assert.Empty(writes);
                    Assert.Equal(0, prompts);
                }
                selector.SelectedItem = audio.Endpoints[1];
                Assert.False(mute.IsEnabled);
                Assert.False(volume.IsEnabled);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    private static OperationResult SettingsResult() => new(
        OperationOutcome.Accepted, "ActionOpenSystemDialog", null, DateTimeOffset.UtcNow, Detail: "system_dialog_opened");

    [Theory]
    [InlineData("en")]
    [InlineData("cs-CZ")]
    [InlineData("de")]
    public async Task Printer_queue_evidence_shows_complete_job_details_in_supported_languages(string language)
    {
        await StaTest.RunAsync(() =>
        {
            var now = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
            var submitted = now.AddMinutes(-3);
            var snapshot = SnapshotWithPrinters(
                Printer("office", "Office printer", true,
                    new PrintJobRecord { JobId = 42, State = PrintJobState.Printing, PageCount = 3, SubmittedAt = submitted }));
            var localization = new DeviceCenterLocalization(language);
            var window = new DeviceCenterWindow(_ => Task.FromResult(snapshot), localization);
            window.Show();
            try
            {
                Assert.IsType<Button>(window.FindName("LoadRefreshButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var queue = Text(window, "PrintersQueueText");
                Assert.Contains("Office printer", queue, StringComparison.Ordinal);
                Assert.Contains(localization.Text("PrintersJobId"), queue, StringComparison.Ordinal);
                Assert.Contains("42", queue, StringComparison.Ordinal);
                Assert.Contains(localization.Text("PrintersJobPrinting"), queue, StringComparison.Ordinal);
                Assert.Contains(localization.Text("PrintersJobPages"), queue, StringComparison.Ordinal);
                Assert.Contains("3", queue, StringComparison.Ordinal);
                Assert.Contains(localization.Text("PrintersJobSubmitted"), queue, StringComparison.Ordinal);
                Assert.Contains(submitted.ToLocalTime().ToString("g", localization.Culture), queue, StringComparison.Ordinal);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Printer_queue_evidence_distinguishes_complete_empty_from_incomplete_empty()
    {
        await StaTest.RunAsync(() =>
        {
            var complete = SnapshotWithPrinters(Printer("complete", "Complete queue", true));
            var incomplete = SnapshotWithPrinters(Printer("incomplete", "Incomplete queue", false));
            var completeWindow = new DeviceCenterWindow(_ => Task.FromResult(complete), new DeviceCenterLocalization("en"));
            var incompleteWindow = new DeviceCenterWindow(_ => Task.FromResult(incomplete), new DeviceCenterLocalization("en"));
            completeWindow.Show();
            incompleteWindow.Show();
            try
            {
                Assert.IsType<Button>(completeWindow.FindName("LoadRefreshButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsType<Button>(incompleteWindow.FindName("LoadRefreshButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                var completeText = Text(completeWindow, "PrintersQueueText");
                var incompleteText = Text(incompleteWindow, "PrintersQueueText");
                Assert.Contains(new DeviceCenterLocalization("en").Text("PrintersNoJobs"), completeText, StringComparison.Ordinal);
                Assert.DoesNotContain(new DeviceCenterLocalization("en").Text("PrintersJobsIncomplete"), completeText, StringComparison.Ordinal);
                Assert.Contains(new DeviceCenterLocalization("en").Text("PrintersJobsIncomplete"), incompleteText, StringComparison.Ordinal);
                Assert.DoesNotContain(new DeviceCenterLocalization("en").Text("PrintersNoJobs"), incompleteText, StringComparison.Ordinal);
            }
            finally { completeWindow.Close(); incompleteWindow.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("cs-CZ")]
    [InlineData("de")]
    public async Task Printer_queue_evidence_does_not_claim_installation_state_when_snapshot_is_empty(string language)
    {
        await StaTest.RunAsync(() =>
        {
            var snapshot = SnapshotWithPrinters();
            var localization = new DeviceCenterLocalization(language);
            var window = new DeviceCenterWindow(_ => Task.FromResult(snapshot), localization);
            window.Show();
            try
            {
                Assert.IsType<Button>(window.FindName("LoadRefreshButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var queue = Text(window, "PrintersQueueText");
                Assert.Contains(localization.Text("PrintersNoEntries"), queue, StringComparison.Ordinal);
                Assert.DoesNotContain(localization.Text("PrintersNoPrinters"), queue, StringComparison.Ordinal);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Printer_queue_evidence_marks_previous_snapshot_stale_after_refresh_failure()
    {
        await StaTest.RunAsync(() =>
        {
            var snapshot = SnapshotWithPrinters(
                Printer("office", "Office printer", true,
                    new PrintJobRecord { JobId = 9, State = PrintJobState.Normal, PageCount = 1 }));
            var reads = 0;
            var window = new DeviceCenterWindow(_ =>
            {
                if (reads++ == 0) return Task.FromResult(snapshot);
                throw new InvalidOperationException("synthetic printer refresh failure");
            }, new DeviceCenterLocalization("en"));
            window.Show();
            try
            {
                var refresh = Assert.IsType<Button>(window.FindName("LoadRefreshButton"));
                refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Contains("9", Text(window, "PrintersQueueText"), StringComparison.Ordinal);
                refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var queue = Text(window, "PrintersQueueText");
                Assert.Contains(new DeviceCenterLocalization("en").Text("PrintersJobsStale"), queue, StringComparison.Ordinal);
                Assert.Contains("9", queue, StringComparison.Ordinal);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Printer_queue_evidence_keeps_unknown_fields_unknown_and_bounds_displayed_jobs()
    {
        await StaTest.RunAsync(() =>
        {
            var jobs = Enumerable.Range(1, 51).Select(id => new PrintJobRecord { JobId = id }).ToArray();
            var snapshot = SnapshotWithPrinters(Printer("office", "Office printer", true, jobs));
            var localization = new DeviceCenterLocalization("en");
            var window = new DeviceCenterWindow(_ => Task.FromResult(snapshot), localization);
            window.Show();
            try
            {
                Assert.IsType<Button>(window.FindName("LoadRefreshButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var queue = Text(window, "PrintersQueueText");
                Assert.Contains(localization.Text("PrintersJobUnknown"), queue, StringComparison.Ordinal);
                Assert.Contains(localization.Text("PrintersUnknown"), queue, StringComparison.Ordinal);
                Assert.Contains(localization.Text("PrintersJobsShowingFirst", 50, 51), queue, StringComparison.Ordinal);
                Assert.Contains("50", queue, StringComparison.Ordinal);
                Assert.DoesNotContain("51 —", queue, StringComparison.Ordinal);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Bluetooth_radio_enable_requires_complete_fresh_target_and_exact_confirmation_readback()
    {
        await StaTest.RunAsync(() =>
        {
            var now = DateTimeOffset.UtcNow;
            var adapter = BluetoothAdapter("bt-1", "fp-1", "Office adapter", BluetoothRadioState.Off, now);
            var snapshot = SnapshotWithBluetooth(complete: true, adapter);
            var selectedAdapter = Assert.Single(snapshot.Bluetooth.Adapters);
            var localization = new DeviceCenterLocalization("en");
            var confirmations = 0;
            var writes = 0;
            string? prompt = null;
            var window = new DeviceCenterWindow(_ => Task.FromResult(snapshot), localization,
                new DeviceCenterWindowActions(
                    _ => Task.FromResult(SettingsResult()), (_, _, _, _) => Task.FromResult(SettingsResult()),
                    _ => true, _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                    _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                    _ => Task.FromResult(SettingsResult()),
                    SetBluetoothRadio: (id, fingerprint, enabled, confirmed, token) =>
                    {
                        writes++;
                        Assert.Equal("bt-1", id);
                        Assert.Equal("fp-1", fingerprint);
                        Assert.True(enabled);
                        Assert.True(confirmed);
                        Assert.False(token.IsCancellationRequested);
                        return Task.FromResult(new OperationResult(
                            OperationOutcome.Confirmed, "ActionBluetoothRadio", id, DateTimeOffset.UtcNow,
                            ReadbackSummary: "On") { SystemMayHaveChanged = true });
                    },
                    ConfirmBluetoothRadio: value =>
                    {
                        confirmations++;
                        prompt = value;
                        return true;
                    }));
            window.Show();
            try
            {
                var button = Assert.IsType<Button>(window.FindName("BluetoothRadioOnButton"));
                Assert.False(button.IsEnabled);
                Assert.IsType<Button>(window.FindName("LoadRefreshButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsType<ComboBox>(window.FindName("BluetoothAdapterSelector")).SelectedItem = selectedAdapter;
                Assert.True(button.IsEnabled);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                Assert.Equal(1, confirmations);
                Assert.Equal(1, writes);
                Assert.Contains("Office adapter", prompt, StringComparison.Ordinal);
                Assert.Contains("bt-1", prompt, StringComparison.Ordinal);
                Assert.Contains(localization.Text("OpConfirmed"), Text(window, "BluetoothOperationStatusText"), StringComparison.Ordinal);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Bluetooth_radio_enable_is_disabled_for_incomplete_inventory_and_rejected_after_selection_changes_in_confirmation()
    {
        await StaTest.RunAsync(() =>
        {
            var now = DateTimeOffset.UtcNow;
            var first = BluetoothAdapter("bt-1", "fp-1", "Adapter one", BluetoothRadioState.Off, now);
            var second = BluetoothAdapter("bt-2", "fp-2", "Adapter two", BluetoothRadioState.Off, now);
            var partial = SnapshotWithBluetooth(complete: false, first);
            var partialAdapter = Assert.Single(partial.Bluetooth.Adapters);
            var partialWindow = new DeviceCenterWindow(_ => Task.FromResult(partial), new DeviceCenterLocalization("en"),
                new DeviceCenterWindowActions(
                    _ => Task.FromResult(SettingsResult()), (_, _, _, _) => Task.FromResult(SettingsResult()),
                    _ => true, _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                    _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                    _ => Task.FromResult(SettingsResult()), SetBluetoothRadio: (_, _, _, _, _) => Task.FromResult(SettingsResult()),
                    ConfirmBluetoothRadio: _ => true));
            partialWindow.Show();
            try
            {
                Assert.IsType<Button>(partialWindow.FindName("LoadRefreshButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsType<ComboBox>(partialWindow.FindName("BluetoothAdapterSelector")).SelectedItem = partialAdapter;
                Assert.False(Assert.IsType<Button>(partialWindow.FindName("BluetoothRadioOnButton")).IsEnabled);
            }
            finally { partialWindow.Close(); }

            var complete = SnapshotWithBluetooth(complete: true, first, second);
            var completeFirst = complete.Bluetooth.Adapters.Single(adapter => adapter.Identity.StableId == "bt-1");
            var completeSecond = complete.Bluetooth.Adapters.Single(adapter => adapter.Identity.StableId == "bt-2");
            var writes = 0;
            DeviceCenterWindow? window = null;
            var actions = new DeviceCenterWindowActions(
                _ => Task.FromResult(SettingsResult()), (_, _, _, _) => Task.FromResult(SettingsResult()), _ => true,
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                _ => Task.FromResult(SettingsResult()),
                SetBluetoothRadio: (_, _, _, _, _) => { writes++; return Task.FromResult(SettingsResult()); },
                ConfirmBluetoothRadio: _ =>
                {
                    Assert.IsType<ComboBox>(window!.FindName("BluetoothAdapterSelector")).SelectedItem = completeSecond;
                    return true;
                });
            window = new DeviceCenterWindow(_ => Task.FromResult(complete), new DeviceCenterLocalization("en"), actions);
            window.Show();
            try
            {
                Assert.IsType<Button>(window.FindName("LoadRefreshButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsType<ComboBox>(window.FindName("BluetoothAdapterSelector")).SelectedItem = completeFirst;
                Assert.IsType<Button>(window.FindName("BluetoothRadioOnButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                Assert.Equal(0, writes);
                Assert.Contains(new DeviceCenterLocalization("en").Text("OpStaleIdentity"),
                    Text(window, "BluetoothOperationStatusText"), StringComparison.Ordinal);
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Printer_job_selector_uses_exact_delegated_target_and_denial_never_prompts()
    {
        await StaTest.RunAsync(() =>
        {
            var now = DateTimeOffset.UtcNow;
            var submitted = now.AddMinutes(-1);
            var job = new PrintJobRecord { JobId = 42, IdentityFingerprint = "job-fp", SubmittedAt = submitted,
                State = PrintJobState.Normal, IsOwnedByCurrentUser = false };
            var printer = Printer("office", "Office printer", true, job) with { JobCount = 1, MeasuredAt = now, NativeControlJobs = [job] };
            var baseline = SnapshotWithPrinters(printer);
            var snapshot = baseline with { Printers = new PrinterSnapshot { MeasuredAt = now, Source = "fake-printer", SpoolerRunning = true, Printers = [printer] } };
            var preparations = 0; var confirmations = 0;
            var localization = new DeviceCenterLocalization("en");
            var actions = new DeviceCenterWindowActions(
                _ => Task.FromResult(SettingsResult()), (_, _, _, _) => Task.FromResult(SettingsResult()), _ => true,
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                PreparePrinterJob: (data, target, action, token) =>
                {
                    preparations++;
                    Assert.Same(snapshot.Printers, data);
                    Assert.Equal(new PrinterJobControlTarget("office", "fp-office", 42, "job-fp", submitted), target);
                    Assert.Equal(PrinterJobControlAction.Pause, action);
                    return Task.FromResult(new PrinterJobPreparation(new OperationResult(OperationOutcome.Rejected,
                        "ActionPrinterJobPaused", "office#42", now, "ErrAccessDenied"), null));
                }, ConfirmPrinterJob: _ => { confirmations++; return true; });
            var window = new DeviceCenterWindow(_ => Task.FromResult(snapshot), localization, actions);
            window.Show();
            try
            {
                var pause = Assert.IsType<Button>(window.FindName("PrinterPauseJobButton"));
                var resume = Assert.IsType<Button>(window.FindName("PrinterResumeJobButton"));
                Assert.False(pause.IsEnabled);
                Assert.IsType<Button>(window.FindName("LoadRefreshButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var selector = Assert.IsType<ComboBox>(window.FindName("PrinterJobSelector"));
                selector.SelectedIndex = 0;
                Assert.True(pause.IsEnabled); Assert.False(resume.IsEnabled);
                pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(1, preparations); Assert.Equal(0, confirmations);
                Assert.Contains(localization.Text("ErrAccessDenied"), Text(window, "PrintersOperationStatusText"));
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("confirm", 1)]
    [InlineData("decline", 0)]
    [InlineData("selection", 0)]
    [InlineData("close", 0)]
    public async Task Printer_job_ui_retains_exact_fake_handle_across_consent_and_revokes_on_close(string decision, int expectedWrites)
    {
        await StaTest.RunTaskAsync(async () =>
        {
            var now = DateTimeOffset.UtcNow;
            var submitted = now.AddMinutes(-1);
            var job = new PrintJobRecord { JobId = 42, IdentityFingerprint = "job-fp", SubmittedAt = submitted,
                State = PrintJobState.Normal, IsOwnedByCurrentUser = false };
            var printer = Printer("office", "Office printer", true, job) with { JobCount = 1, MeasuredAt = now, NativeControlJobs = [job] };
            var baseline = SnapshotWithPrinters(printer);
            var snapshot = baseline with { Printers = new PrinterSnapshot { MeasuredAt = now, Source = "fake-printer", SpoolerRunning = true, Printers = [printer] } };
            var native = new TestPrinterPermissionNative(submitted);
            var service = new PrinterJobControl(new PrinterJobPermissionContract(native, () => true, new TestPrinterReservation()));
            var localization = new DeviceCenterLocalization("en");
            var confirmations = 0;
            DeviceCenterWindow? window = null;
            var actions = new DeviceCenterWindowActions(
                _ => Task.FromResult(SettingsResult()), (_, _, _, _) => Task.FromResult(SettingsResult()), _ => true,
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()), _ => Task.FromResult(SettingsResult()),
                PreparePrinterJob: service.PrepareAsync, ConfirmPrinterJob: message =>
                {
                    confirmations++;
                    Assert.Contains("office", message, StringComparison.Ordinal);
                    Assert.Contains("42", message, StringComparison.Ordinal);
                    Assert.Equal(0, native.Writes);
                    Assert.Equal(1, native.Opens);
                    if (decision == "selection") Assert.IsType<ComboBox>(window!.FindName("PrinterJobSelector")).SelectedIndex = -1;
                    if (decision == "close") window!.Close();
                    return decision != "decline";
                });
            window = new DeviceCenterWindow(_ => Task.FromResult(snapshot), localization, actions);
            window.Show();
            try
            {
                await window.RefreshAsync();
                var selector = Assert.IsType<ComboBox>(window.FindName("PrinterJobSelector"));
                selector.SelectedIndex = 0;
                var pause = Assert.IsType<Button>(window.FindName("PrinterPauseJobButton"));
                Assert.True(pause.IsEnabled);
                pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (native.Disposals < (expectedWrites == 1 ? 3 : 1) ||
                    decision != "close" && !selector.IsEnabled)
                    await Task.Delay(10, timeout.Token);
                Assert.Equal(1, confirmations);
                Assert.Equal(expectedWrites, native.Writes);
                if (expectedWrites == 1)
                {
                    Assert.Equal(1, native.WrittenHandle);
                    Assert.Contains(localization.Text("OpConfirmed"), Text(window, "PrintersOperationStatusText"));
                }
            }
            finally { if (window.IsVisible) window.Close(); }
        }, TimeSpan.FromSeconds(10));
    }

    private sealed class TestPrinterPermissionNative(DateTimeOffset submitted) : IPrinterJobPermissionNative
    {
        private PrintJobState _state = PrintJobState.Normal;
        internal int Opens, Writes, Disposals, WrittenHandle;
        public string? InteractiveActor() => "test-interactive-actor";
        public string? ReadQueueFingerprint(string queue) => "fp-office";
        public PrinterJobHandleResult OpenJob(string queue, int jobId) => new(new TestHandle(this, Interlocked.Increment(ref Opens), submitted));
        private sealed class TestHandle(TestPrinterPermissionNative owner, int id, DateTimeOffset submittedAt) : IPrinterJobPermissionHandle
        {
            public PrinterNativeJob? Read() => new("office", 42, "job-fp", submittedAt, owner._state);
            public PrintNativeWriteResult Set(PrinterJobControlAction action)
            {
                owner.WrittenHandle = id;
                owner._state = PrintJobState.Paused;
                Interlocked.Increment(ref owner.Writes);
                return PrintNativeWriteResult.Accepted;
            }
            public void Dispose() => Interlocked.Increment(ref owner.Disposals);
        }
    }

    private sealed class TestPrinterReservation : IPrinterJobReservationProvider
    {
        public PrinterJobReservation TryAcquire(PrinterJobControlTarget target) => new(new Lease());
        private sealed class Lease : IDisposable { public void Dispose() {} }
    }

    [Fact]
    public void Printer_policy_requires_explicit_fresh_authenticated_status_fields()
    {
        var now = DateTimeOffset.UtcNow;
        var approved = new MainWindow.PrinterPolicyStatus(now, "Confirmation", false, false, false, true);
        Assert.True(MainWindow.IsPrinterPolicyApproved(approved, now));
        Assert.False(MainWindow.IsPrinterPolicyApproved(null, now));
        Assert.False(MainWindow.IsPrinterPolicyApproved(approved with { Mode = "Shadow" }, now));
        Assert.False(MainWindow.IsPrinterPolicyApproved(approved with { ReadOnly = true }, now));
        Assert.False(MainWindow.IsPrinterPolicyApproved(approved with { KillSwitch = true }, now));
        Assert.False(MainWindow.IsPrinterPolicyApproved(approved with { KillSwitch = null }, now));
        Assert.True(MainWindow.IsPrinterPolicyApproved(approved with { Degraded = true }, now));
        Assert.False(MainWindow.IsPrinterPolicyApproved(approved with { Degraded = null }, now));
        Assert.False(MainWindow.IsPrinterPolicyApproved(approved with { PrinterControlReady = null }, now));
        Assert.False(MainWindow.IsPrinterPolicyApproved(approved with { PrinterControlReady = false }, now));
        Assert.False(MainWindow.IsPrinterPolicyApproved(approved with { Degraded = true, PrinterControlReady = false }, now));
        Assert.False(MainWindow.IsPrinterPolicyApproved(approved with { GeneratedAtUtc = now.AddSeconds(-31) }, now));
        Assert.False(MainWindow.IsPrinterPolicyApproved(approved with { GeneratedAtUtc = now.AddSeconds(1) }, now));
    }

    private static PrinterRecord Printer(
        string id,
        string name,
        bool jobsComplete,
        params PrintJobRecord[] jobs) => new()
    {
        Identity = new DeviceIdentity("printer", id),
        IdentityFingerprint = $"fp-{id}",
        DisplayName = name,
        Status = DeviceStatus.Available,
        MeasuredAt = DateTimeOffset.UtcNow,
        Source = "fake-printer",
        Availability = PrinterAvailability.Available,
        Jobs = jobs,
        JobsComplete = jobsComplete,
    };

    private static DeviceCenterSnapshot SnapshotWithPrinters(params PrinterRecord[] printers)
    {
        var baseline = SampleSnapshot();
        var now = DateTimeOffset.UtcNow;
        var printerSnapshot = PrinterDiagnostics.Evaluate(new PrinterSnapshot
        {
            MeasuredAt = now,
            Source = "fake-printers",
            Printers = printers,
        });
        return baseline with
        {
            MeasuredAt = now,
            Printers = printerSnapshot,
            Overview = OverviewBuilder.Build(
                baseline.Audio, baseline.Bluetooth, printerSnapshot, baseline.Monitors, baseline.Peripherals, now),
        };
    }

    private static BluetoothAdapterRecord BluetoothAdapter(
        string id,
        string? fingerprint,
        string name,
        BluetoothRadioState state,
        DateTimeOffset measuredAt) => new()
    {
        Identity = new DeviceIdentity("bluetooth-adapter", id),
        IdentityFingerprint = fingerprint,
        DisplayName = name,
        Status = state == BluetoothRadioState.On ? DeviceStatus.Available : DeviceStatus.Partial,
        MeasuredAt = measuredAt,
        Source = "fake-bluetooth",
        Address = "00:11:22:33:44:55",
        RadioState = state,
        IsPresent = true,
    };

    private static DeviceCenterSnapshot SnapshotWithBluetooth(bool complete, params BluetoothAdapterRecord[] adapters)
    {
        var baseline = SampleSnapshot();
        var now = DateTimeOffset.UtcNow;
        var bluetooth = BluetoothDiagnostics.Evaluate(new BluetoothSnapshot
        {
            MeasuredAt = now,
            Source = "fake-bluetooth",
            Adapters = adapters,
            AdaptersComplete = complete,
            DevicesComplete = complete,
        });
        return baseline with
        {
            MeasuredAt = now,
            Bluetooth = bluetooth,
            Overview = OverviewBuilder.Build(
                baseline.Audio, bluetooth, baseline.Printers, baseline.Monitors, baseline.Peripherals, now),
        };
    }

    private static AudioEndpointRecord Endpoint(string id, string? fingerprint, bool? muted, DateTimeOffset measuredAt) => new()
    {
        Identity = new DeviceIdentity("audio-endpoint", id),
        IdentityFingerprint = fingerprint,
        DisplayName = $"Speakers {id}",
        Status = DeviceStatus.Available,
        MeasuredAt = measuredAt,
        Source = "fake-audio",
        Kind = AudioEndpointKind.Playback,
        EndpointState = AudioEndpointState.Active,
        Volume = 0.5f,
        Muted = muted,
    };

    private static DeviceCenterSnapshot SnapshotWithAudio(params AudioEndpointRecord[] endpoints) =>
        SnapshotWithAudio(playbackEndpointsComplete: true, endpoints);

    private static DeviceCenterSnapshot SnapshotWithAudio(bool playbackEndpointsComplete, params AudioEndpointRecord[] endpoints)
    {
        var baseline = SampleSnapshot();
        var now = DateTimeOffset.UtcNow;
        var sections = baseline.Overview.Sections.Select(section => section.SectionCode == "audio"
            ? new SectionSummary("audio", playbackEndpointsComplete ? DeviceStatus.Available : DeviceStatus.Partial, endpoints.Length, 0, [])
            : section).ToArray();
        return baseline with
        {
            MeasuredAt = now,
            Audio = new AudioSnapshot
            {
                MeasuredAt = now,
                Source = "fake-audio",
                ServiceStatus = AudioServiceStatus.Running,
                Endpoints = endpoints,
                PlaybackEndpointsComplete = playbackEndpointsComplete,
            },
            Overview = baseline.Overview with { Sections = sections },
        };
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
