using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using System.Threading;
using System.Threading.Tasks;
using HostAgent.Core.Dashboard;
using HostAgent.Core.Models.Security;
using HostAgent.Core.Models.Telemetry;
using HostAgent.Desktop;
using HostAgent.NotificationCenter.Models;
using HostAgent.NotificationCenter.Persistence;
using HostAgent.PowerDiagnostics.Models;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class SituationSubsystemViewTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly NotificationPreferenceTarget PreferenceTarget = new("situation-view/current-user");
    private static readonly ViewDataState Available = new("collector", Now, "available", null);

    [Theory]
    [InlineData("en", "No supported device responses were returned; access denied was observed. Device health is unknown.")]
    [InlineData("cs-CZ", "Nebyly vráceny žádné podporované odpovědi zařízení; byl zaznamenán odepřený přístup. Stav zařízení je neznámý.")]
    [InlineData("de", "Es wurden keine unterstützten Geräteantworten empfangen; ein verweigerter Zugriff wurde beobachtet. Der Gerätezustand ist unbekannt.")]
    public Task Smart_no_responses_access_denied_reason_is_localized_without_claiming_health(
        string language, string expectedReason) => StaTest.RunAsync(() =>
    {
        var loc = new DesktopLocalization(new TranslationPreferences(language), CultureInfo.GetCultureInfo(language));
        var view = new SituationSubsystemView();
        view.Render(Snapshot() with
        {
            DiskHealthState = new ViewDataState("smart", Now, "unavailable", "no_device_responses_access_denied_observed")
        }, loc, Now);
        Choices(view, "SubsystemList")[3].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        var visibleText = Text(view, "OrbitDiskHealthText");

        Assert.Contains(expectedReason, visibleText, StringComparison.Ordinal);
        Assert.Contains(loc.Text("DataTrustUnavailable"), visibleText, StringComparison.Ordinal);
        Assert.Contains(loc.Text("OrbitDiskHealthUnavailable"), visibleText, StringComparison.Ordinal);
        Assert.Contains(loc.Text("OrbitDiskHealthNotPerVolume"), visibleText, StringComparison.Ordinal);
    });

    [Theory]
    [InlineData("en")]
    [InlineData("cs-CZ")]
    [InlineData("de")]
    public Task Orbit_power_diagnostics_button_reads_and_displays_only_read_status(string language) => StaTest.RunAsync(() =>
    {
        var loc = new DesktopLocalization(new TranslationPreferences(language), CultureInfo.GetCultureInfo(language));
        var view = new SituationSubsystemView { OrbitPowerPreviewClock = () => Now };
        var calls = 0;
        view.LoadPowerDiagnosticsAsync = () =>
        {
            calls++;
            return Task.FromResult(PowerSnapshot(Now.AddSeconds(-20)));
        };
        view.Render(Snapshot(), loc, Now);

        var powerDiagnostics = Find<Expander>(view, "OrbitPowerDiagnosticsExpander");
        Assert.False(powerDiagnostics.IsExpanded);
        powerDiagnostics.IsExpanded = true;
        Find<Button>(view, "OrbitPowerDiagnosticsReadAction").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        Assert.Equal(1, calls);
        Assert.Equal(loc.Text("OrbitPowerDiagnosticsAvailable"), Text(view, "OrbitPowerDiagnosticsStatusText"));
        Assert.Equal(loc.Text("OrbitPowerDiagnosticsMeasuredAge", loc.Text("OrbitPowerAgeUnderMinute")),
            Text(view, "OrbitPowerDiagnosticsAgeText"));
        Assert.Contains(loc.Text("OrbitPowerSource", loc.Text("OrbitPowerSourceAc")),
            Text(view, "OrbitPowerDiagnosticsSummaryText"));
    });

    [Theory]
    [InlineData("en")]
    [InlineData("cs-CZ")]
    [InlineData("de")]
    public Task Orbit_outbound_loaded_service_flags_are_separate_and_only_fresh_pair_is_shown(string language) => StaTest.RunAsync(() =>
    {
        var loc = new DesktopLocalization(new TranslationPreferences(language), CultureInfo.GetCultureInfo(language));
        var view = new SituationSubsystemView();
        var fresh = Snapshot() with { OutboundLoadedConfiguration = new(true, false, Now) };
        view.Render(fresh, loc, Now);
        Assert.Equal(loc.Text("OrbitOutboundLoadedConfigurationStatus", loc.Text("OrbitNotificationEnabled"),
            loc.Text("OrbitNotificationDisabled"), Now.ToLocalTime().ToString("G", loc.Culture)),
            Text(view, "OrbitOutboundLoadedConfigurationText"));
        foreach (var unavailable in new ViewOutboundLoadedConfiguration?[]
        {
            null, new(true, null, Now), new(null, false, Now), new(true, false, default),
            new(true, false, Now.AddMinutes(-4)), new(true, false, Now.AddSeconds(1)),
            new(true, false, Now.ToOffset(TimeSpan.FromHours(1)))
        })
        {
            view.Render(fresh with { OutboundLoadedConfiguration = unavailable }, loc, Now);
            Assert.Equal(loc.Text("OrbitOutboundLoadedConfigurationUnknown"), Text(view, "OrbitOutboundLoadedConfigurationText"));
        }
        view.Render(fresh with { OutboundLoadedConfiguration = new(false, false, Now) }, loc, Now);
        Assert.Equal(loc.Text("OrbitOutboundLoadedConfigurationStatus", loc.Text("OrbitNotificationDisabled"),
            loc.Text("OrbitNotificationDisabled"), Now.ToLocalTime().ToString("G", loc.Culture)), Text(view, "OrbitOutboundLoadedConfigurationText"));
    });
    [Theory]
    [InlineData("en", "NotificationDeliveryHistoryAvailable", "NotificationDeliveryStateAcknowledged")]
    [InlineData("cs-CZ", "NotificationDeliveryHistoryAvailable", "NotificationDeliveryStateAcknowledged")]
    [InlineData("de", "NotificationDeliveryHistoryAvailable", "NotificationDeliveryStateAcknowledged")]
    public Task Orbit_notification_history_localizes_redacted_recent_outcomes(string language,
        string statusKey, string stateKey) => StaTest.RunAsync(() =>
    {
        var loc = new DesktopLocalization(new TranslationPreferences(language), CultureInfo.GetCultureInfo(language));
        var snapshot = Snapshot() with
        {
            NotificationDeliveryHistory = new("available", null, Now,
                [new("Acknowledged", Now.AddMinutes(-1))])
        };
        var view = new SituationSubsystemView();
        view.Render(snapshot, loc, Now);

        Assert.Equal(loc.Text(statusKey), Text(view, "OrbitNotificationHistoryStatusText"));
        Assert.Contains(loc.Text(stateKey), string.Join(" ", Find<StackPanel>(view, "OrbitNotificationHistoryRows")
            .Children.OfType<TextBlock>().Select(block => block.Text)));
        Assert.Contains(loc.Text("NotificationDeliveryHistorySampledAt", Now.ToLocalTime().ToString("G", loc.Culture)),
            Text(view, "OrbitNotificationHistoryTimeText"));
    });

    [Theory]
    [InlineData("en")]
    [InlineData("cs-CZ")]
    [InlineData("de")]
    public Task Orbit_notification_history_distinguishes_recorded_and_current_states(string language) => StaTest.RunAsync(() =>
    {
        var loc = new DesktopLocalization(new TranslationPreferences(language), CultureInfo.GetCultureInfo(language));
        var view = new SituationSubsystemView();
        var old = Now.AddHours(-3);
        var recent = Now.AddMinutes(-1);
        view.Render(Snapshot() with
        {
            NotificationDeliveryHistory = new("available", null, Now,
                [new("Queued", old) { CurrentRecordedState = "Failed" },
                 new("Queued", recent) { CurrentRecordedState = "Queued" },
                 new("Uncertain", old)])
        }, loc, Now);
        var rows = Find<StackPanel>(view, "OrbitNotificationHistoryRows").Children.OfType<TextBlock>()
            .Select(block => block.Text).ToArray();
        Assert.Equal(new[]
        {
            loc.Text("NotificationDeliveryHistoryRecordedEvent", loc.Text("NotificationDeliveryStateQueued"),
                old.ToLocalTime().ToString("G", loc.Culture), loc.Text("NotificationDeliveryStateFailed")),
            loc.Text("NotificationDeliveryHistoryRecordedEvent", loc.Text("NotificationDeliveryStateQueued"),
                recent.ToLocalTime().ToString("G", loc.Culture), loc.Text("NotificationDeliveryStateQueued")),
            loc.Text("NotificationDeliveryHistoryRecordedEvent", loc.Text("NotificationDeliveryStateUncertain"),
                old.ToLocalTime().ToString("G", loc.Culture), loc.Text("NotificationDeliveryStateUnknown"))
        }, rows);
    });

    [Fact]
    public Task Orbit_notification_history_keeps_empty_unavailable_and_stale_distinct() => StaTest.RunAsync(() =>
    {
        var loc = new DesktopLocalization(new TranslationPreferences("en"), CultureInfo.GetCultureInfo("en"));
        var view = new SituationSubsystemView();
        view.Render(Snapshot() with
        {
            NotificationDeliveryHistory = new("empty", null, Now, [])
        }, loc, Now);
        Assert.Equal(loc.Text("NotificationDeliveryHistoryEmpty"), Text(view, "OrbitNotificationHistoryStatusText"));

        view.Render(Snapshot(), loc, Now);
        Assert.Equal(loc.Text("NotificationDeliveryHistoryUnavailable"), Text(view, "OrbitNotificationHistoryStatusText"));

        view.Render(Snapshot() with
        {
            NotificationDeliveryHistory = new("available", null, Now.AddMinutes(-4),
                [new("Sent", Now.AddMinutes(-5))])
        }, loc, Now);
        Assert.Equal(loc.Text("NotificationDeliveryHistoryStale"), Text(view, "OrbitNotificationHistoryStatusText"));
        Assert.Empty(Find<StackPanel>(view, "OrbitNotificationHistoryRows").Children);
    });

    [Fact]
    public Task Orbit_notification_history_marks_partial_records_and_unknown_states()
        => StaTest.RunAsync(() =>
        {
            var loc = new DesktopLocalization(new TranslationPreferences("en"), CultureInfo.GetCultureInfo("en"));
            var view = new SituationSubsystemView();
            view.Render(Snapshot() with
            {
                NotificationDeliveryHistory = new("partial", "invalid_event", Now,
                    [new("NotAState", Now.AddMinutes(-1))])
            }, loc, Now);

            Assert.Equal(loc.Text("NotificationDeliveryHistoryPartial"), Text(view, "OrbitNotificationHistoryStatusText"));
            Assert.Contains(loc.Text("NotificationDeliveryStateUnknown"), string.Join(" ",
                Find<StackPanel>(view, "OrbitNotificationHistoryRows").Children.OfType<TextBlock>().Select(block => block.Text)));
        });

    [Theory]
    [InlineData("en")]
    [InlineData("cs-CZ")]
    [InlineData("de")]
    public Task Orbit_notification_readback_is_unverified_until_load_then_stale_after_failed_reload(string language)
        => StaTest.RunTaskAsync(async () =>
        {
            var loc = new DesktopLocalization(new TranslationPreferences(language), CultureInfo.GetCultureInfo(language));
            var saved = NotificationPreferences.DefaultOff.WithEnabled(NotificationChannel.LocalInApp, true);
            var store = CreatePreferenceStore(saved, 4);
            var view = CreatePreferenceView(store, loc, Snapshot());

            Assert.Equal(loc.Text("OrbitNotificationPersistenceReadbackUnverified"),
                Text(view, "OrbitNotificationReadbackText"));
            store.ReadStatus = NotificationPreferenceStoreReadStatus.Unavailable;
            await view.LoadNotificationPreferencesAsync();
            Assert.Equal(loc.Text("OrbitNotificationPersistenceReadbackUnverified"),
                Text(view, "OrbitNotificationReadbackText"));
            Assert.True(Find<Button>(view, "OrbitNotificationReloadAction").IsEnabled);
            Assert.False(Find<Button>(view, "OrbitNotificationSaveSimulationAction").IsEnabled);

            store.ReadStatus = NotificationPreferenceStoreReadStatus.Available;
            await view.LoadNotificationPreferencesAsync();
            AssertPreferenceUi(view, loc, saved, 4, "OrbitNotificationPersistenceLoaded");

            store.ReadStatus = NotificationPreferenceStoreReadStatus.Unavailable;
            await view.LoadNotificationPreferencesAsync();
            AssertPreferenceUi(view, loc, saved, 4, "OrbitNotificationPersistenceUnavailable",
                readbackStale: true);
            Assert.True(Find<Button>(view, "OrbitNotificationReloadAction").IsEnabled);
            Assert.False(Find<Button>(view, "OrbitNotificationSaveSimulationAction").IsEnabled);
        });

    [Theory]
    [InlineData("en")]
    [InlineData("cs-CZ")]
    [InlineData("de")]
    public Task Orbit_notification_preferences_load_default_off_and_save_only_after_explicit_confirmation(string language)
        => StaTest.RunTaskAsync(async () =>
        {
            var loc = new DesktopLocalization(new TranslationPreferences(language), CultureInfo.GetCultureInfo(language));
            var originalEvent = new ViewNotificationDeliveryEvent("Acknowledged", Now.AddMinutes(-1));
            var snapshot = Snapshot() with
            {
                NotificationDeliveryHistory = new("available", null, Now, [originalEvent])
            };
            var store = CreatePreferenceStore(NotificationPreferences.DefaultOff, 1);
            var view = CreatePreferenceView(store, loc, snapshot);

            await view.LoadNotificationPreferencesAsync();
            AssertPreferenceUi(view, loc, NotificationPreferences.DefaultOff, 1, "OrbitNotificationPersistenceLoaded");
            Preview(view);
            Assert.True(Find<CheckBox>(view, "OrbitNotificationConfirmSimulation").IsEnabled);
            Assert.False(Find<Button>(view, "OrbitNotificationSaveSimulationAction").IsEnabled);
            Assert.All(view.NotificationPreviewsForTesting, payload => Assert.True(payload.SimulationOnly));

            var push = Find<CheckBox>(view, "OrbitNotificationPushPreference");
            push.IsChecked = true;
            Find<CheckBox>(view, "OrbitNotificationHeartbeatPreference").IsChecked = true;
            Preview(view);
            var previewRows = Find<StackPanel>(view, "OrbitNotificationPreviewRows").Children
                .OfType<TextBlock>().Select(block => block.Text).ToArray();
            Assert.Equal(2, previewRows.Length);
            Assert.Contains(loc.Text("OrbitNotificationPushoverPush"), previewRows[0]);
            Assert.Contains(loc.Text("OrbitNotificationPreviewSynthetic"), previewRows[0]);
            Assert.Contains(loc.Text("OrbitNotificationPreviewDetails", "sim_thermal_pressure",
                loc.Text("OrbitNotificationNotApplicable"), "high"), previewRows[0]);
            Assert.Contains(loc.Text("OrbitNotificationHeartbeat"), previewRows[1]);
            var heartbeat = Assert.Single(view.NotificationPreviewsForTesting, payload => payload.Channel == "heartbeat");
            Assert.Equal("degraded", heartbeat.HeartbeatState);
            Assert.NotNull(heartbeat.ObservedMinuteUtc);
            var heartbeatAt = heartbeat.ObservedMinuteUtc!.Value.ToLocalTime().ToString("G", loc.Culture);
            Assert.Contains(loc.Text("OrbitNotificationHeartbeatPayloadDetails",
                loc.Text("OrbitNotificationHeartbeatDegraded"), heartbeatAt), previewRows[1]);
            Confirm(view);
            await view.SaveNotificationPreferencesAsync();

            var proposed = NotificationPreferences.DefaultOff
                .WithEnabled(NotificationChannel.PushoverPush, true)
                .WithEnabled(NotificationChannel.Heartbeat, true);
            AssertPreferenceUi(view, loc, proposed, 2, "OrbitNotificationPersistenceSaved");
            view.Render(snapshot, loc, Now);
            AssertPreferenceUi(view, loc, proposed, 2, "OrbitNotificationPersistenceSaved");
            Assert.Equal(originalEvent, Assert.Single(snapshot.NotificationDeliveryHistory!.Events));

            push.IsChecked = false;
            Find<CheckBox>(view, "OrbitNotificationHeartbeatPreference").IsChecked = false;
            Preview(view);
            Confirm(view);
            await view.SaveNotificationPreferencesAsync();

            AssertPreferenceUi(view, loc, NotificationPreferences.DefaultOff, 3,
                "OrbitNotificationPersistenceNoPayloadSaved");
            Assert.Equal(originalEvent, Assert.Single(snapshot.NotificationDeliveryHistory!.Events));
        });

    [Theory]
    [InlineData("en", "revision_conflict")]
    [InlineData("cs-CZ", "revision_conflict")]
    [InlineData("de", "revision_conflict")]
    [InlineData("en", "unavailable")]
    [InlineData("cs-CZ", "unavailable")]
    [InlineData("de", "unavailable")]
    [InlineData("en", "canceled_no_write")]
    [InlineData("cs-CZ", "canceled_no_write")]
    [InlineData("de", "canceled_no_write")]
    public Task Orbit_notification_preference_failures_and_cancellation_preserve_loaded_ui_state(string language, string code)
        => StaTest.RunTaskAsync(async () =>
        {
            var loc = new DesktopLocalization(new TranslationPreferences(language), CultureInfo.GetCultureInfo(language));
            var store = CreatePreferenceStore(NotificationPreferences.DefaultOff, 1);
            var view = CreatePreferenceView(store, loc, Snapshot());
            await view.LoadNotificationPreferencesAsync();
            Find<CheckBox>(view, "OrbitNotificationPushPreference").IsChecked = true;
            Preview(view);
            Confirm(view);

            if (code == "revision_conflict") store.CurrentRecord = CreateRecord(NotificationPreferences.DefaultOff, 2);
            if (code == "unavailable") store.ReadStatus = NotificationPreferenceStoreReadStatus.Unavailable;
            using var cancellation = new CancellationTokenSource();
            if (code == "canceled_no_write") await cancellation.CancelAsync();

            await view.SaveNotificationPreferencesAsync(cancellation.Token);

            var statusKey = code switch
            {
                "revision_conflict" => "OrbitNotificationPersistenceRevisionConflict",
                "unavailable" => "OrbitNotificationPersistenceUnavailable",
                _ => "OrbitNotificationPersistenceCanceled"
            };
            Assert.Equal(loc.Text(statusKey), Text(view, "OrbitNotificationSettingsStatusText"));
            Assert.True(Find<CheckBox>(view, "OrbitNotificationPushPreference").IsChecked);
            var draft = NotificationPreferences.DefaultOff
                .WithEnabled(NotificationChannel.PushoverPush, true);
            AssertPreferenceUi(view, loc, NotificationPreferences.DefaultOff, 1, statusKey, draft,
                readbackStale: true);
            Assert.Equal(code == "revision_conflict" ? 2 : 1, store.CurrentRecord?.Revision);
            Assert.False(Find<CheckBox>(view, "OrbitNotificationConfirmSimulation").IsChecked);
            Preview(view);
            Assert.False(Find<CheckBox>(view, "OrbitNotificationConfirmSimulation").IsEnabled);
            Assert.False(Find<Button>(view, "OrbitNotificationSaveSimulationAction").IsEnabled);
            store.ReadStatus = NotificationPreferenceStoreReadStatus.Available;
            await view.LoadNotificationPreferencesAsync();
            AssertPreferenceUi(view, loc, NotificationPreferences.DefaultOff,
                code == "revision_conflict" ? 2 : 1, "OrbitNotificationPersistenceLoaded");
        });

    [Fact]
    public Task Orbit_notification_save_result_is_not_applied_after_ui_state_changes_in_flight() =>
        StaTest.RunTaskAsync(async () =>
        {
            var loc = TestLocalization.CzechStandard();
            var initial = NotificationPreferences.DefaultOff
                .WithEnabled(NotificationChannel.LocalInApp, true);
            var store = CreatePreferenceStore(initial, 1);
            var view = CreatePreferenceView(store, loc, Snapshot());
            await view.LoadNotificationPreferencesAsync();
            Find<CheckBox>(view, "OrbitNotificationPushPreference").IsChecked = true;
            Preview(view);
            Confirm(view);
            var readGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            store.ReadGate = readGate;

            var saveTask = view.SaveNotificationPreferencesAsync();
            await store.ReadEntered;
            Find<CheckBox>(view, "OrbitNotificationHeartbeatPreference").IsChecked = true;
            readGate.SetResult();
            await saveTask;

            Assert.Equal(loc.Text("OrbitNotificationPersistenceStale"),
                Text(view, "OrbitNotificationSettingsStatusText"));
            AssertPreferenceUi(
                view,
                loc,
                initial,
                1,
                "OrbitNotificationPersistenceStale",
                initial.WithEnabled(NotificationChannel.PushoverPush, true)
                    .WithEnabled(NotificationChannel.Heartbeat, true),
                readbackStale: true);
            Assert.True(store.Preferences?.PushoverPush.Enabled);
            Assert.False(store.Preferences?.Heartbeat.Enabled);
        });

    [Theory]
    [InlineData("en", "some instances or individual readings were unavailable")]
    [InlineData("cs-CZ", "některé instance nebo jednotlivá čtení nebyly dostupné")]
    [InlineData("de", "einige Instanzen oder einzelne Messwerte nicht verfügbar waren")]
    public Task Orbit_gpu_area_shows_separate_engine_samples_and_redacts_stale_or_future_values(
        string language, string partialExplanation) =>
        StaTest.RunAsync(() =>
        {
            var loc = new DesktopLocalization(new TranslationPreferences(language), CultureInfo.GetCultureInfo(language));
            var view = new SituationSubsystemView();
            view.Render(Snapshot(), loc, Now);
            view.SelectOrbitArea(2);

            var key = @"\GPU Engine(pid_42_luid_0xA_eng_1)\Utilization Percentage";
            view.SetGpuEngineStatus(new(ViewGpuEngineStatus.SourceName, "partial", Now.AddSeconds(-20),
                "incomplete_counter_sample",
                [new(key, "available", null, 31.5), new(@"\GPU Engine(pid_77_luid_0xB_eng_2)\Utilization Percentage",
                    "unavailable", "counter_instance_unavailable", null)]));

            Assert.Equal(Visibility.Visible, Find<StackPanel>(view, "GpuContent").Visibility);
            Assert.Contains(31.5.ToString("F1", loc.Culture), Text(view, "GpuEngineRowsText"));
            Assert.Contains(loc.Text("DataTrustUnavailable"), Text(view, "GpuEngineRowsText"));
            Assert.Contains(loc.Text("DataTrustPartial"), Text(view, "GpuEngineStatusText"));
            Assert.Contains(loc.Text("DataTrustIncomplete"), Text(view, "GpuEngineStatusText"));
            Assert.Contains(Now.AddSeconds(-20).ToLocalTime().ToString("G", loc.Culture), Text(view, "GpuEngineStatusText"));
            Assert.DoesNotContain("luid_", Text(view, "GpuEngineRowsText"));
            Assert.Contains(partialExplanation, loc.Text("OrbitGpuEngineScope"), StringComparison.OrdinalIgnoreCase);
            Assert.Contains(key, Text(view, "GpuEngineDetailsText"));

            view.SetGpuEngineStatus(new(ViewGpuEngineStatus.SourceName, "available", Now.AddMinutes(-16), null,
                [new(key, "available", null, 72.0)]));
            Assert.Equal(loc.Text("DataTrustStale") + " · " + loc.Text("DataTrustExpired") + "\n"
                + loc.Text("DataTrustMeta", ViewGpuEngineStatus.SourceName,
                    Now.AddMinutes(-16).ToLocalTime().ToString("G", loc.Culture)), Text(view, "GpuEngineStatusText"));
            Assert.DoesNotContain("72.0", Text(view, "GpuEngineRowsText"));

            view.SetGpuEngineStatus(new(ViewGpuEngineStatus.SourceName, "available", Now.AddMinutes(1), null,
                [new(key, "available", null, 72.0)]));
            Assert.Contains(loc.Text("DataTrustUnknown"), Text(view, "GpuEngineStatusText"));
            Assert.DoesNotContain("72.0", Text(view, "GpuEngineRowsText"));
        });

    [Fact]
    public Task Orbit_recommendation_summary_is_bounded_localized_and_keeps_full_list_route() =>
        StaTest.RunAsync(() =>
        {
            var loc = new DesktopLocalization(new TranslationPreferences("en"), CultureInfo.GetCultureInfo("en"));
            var view = new SituationSubsystemView();
            var requestedRoutes = new List<DesktopRoute>();
            view.OrbitCenterRequested = requestedRoutes.Add;
            view.Render(Snapshot(), loc, Now);

            Assert.Equal(new[] { "EvaluatedAtUtc", "Items", "SnapshotAtUtc", "StatusText", "TotalCount" },
                typeof(OrbitRecommendationSummary).GetProperties().Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal));
            Assert.Equal(new[] { "Evidence", "Title" },
                typeof(OrbitRecommendationSummaryItem).GetProperties().Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal));

            view.SetRecommendationSummary(new(Now, Now, loc.Text("OrbitRecommendationsSummaryCount", 4), 4,
            [
                new(new string('T', 110), new string('E', 200)),
                new("Review memory use", "Recent measurements show sustained pressure."),
                new("Third item is omitted", "This item is beyond the summary cap."),
                new("Fourth item is omitted", "This item is also beyond the summary cap.")
            ]));

            Assert.Equal(loc.Text("OrbitRecommendationsSummaryCount", 4), Text(view, "OrbitRecommendationsSummaryStatusText"));
            Assert.Equal(loc.Text("OrbitRecommendationsSummarySnapshotTime", Now.ToLocalTime().ToString("G", loc.Culture)),
                Text(view, "OrbitRecommendationsSummaryTimeText"));
            var items = Find<StackPanel>(view, "OrbitRecommendationsSummaryItems").Children.OfType<StackPanel>().ToArray();
            Assert.Equal(2, items.Length);
            var title = Assert.IsType<TextBlock>(items[0].Children[0]).Text;
            var evidence = Assert.IsType<TextBlock>(items[0].Children[1]).Text;
            Assert.Equal(96, title.Length);
            Assert.EndsWith("…", title);
            Assert.Equal(180, evidence.Length);
            Assert.EndsWith("…", evidence);
            Assert.Equal("Review memory use", Assert.IsType<TextBlock>(items[1].Children[0]).Text);
            Assert.Equal(loc.Text("OrbitRecommendationsSummaryMore", 2), Text(view, "OrbitRecommendationsSummaryMoreText"));

            var fullList = Find<Button>(view, "OrbitCenterRecommendationsAction");
            Assert.True(fullList.Focusable);
            Assert.Equal(loc.Text("OrbitRecommendationsSummaryFullListHelp"), AutomationProperties.GetHelpText(fullList));
            fullList.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal(new[] { DesktopRoute.Recommendations }, requestedRoutes);

            view.SetRecommendationSummary(new(Now, Now, loc.Text("OrbitRecommendationsSummaryEmpty"), 0, []));
            Assert.Equal(loc.Text("OrbitRecommendationsSummaryEmpty"), Text(view, "OrbitRecommendationsSummaryStatusText"));
            Assert.Empty(Find<StackPanel>(view, "OrbitRecommendationsSummaryItems").Children);
            Assert.Equal(string.Empty, Text(view, "OrbitRecommendationsSummaryMoreText"));

            view.SetRecommendationSummary(new(Now, Now, loc.Text("OrbitRecommendationsSummaryEvidenceUnavailable"), 0, []));
            Assert.Equal(loc.Text("OrbitRecommendationsSummaryEvidenceUnavailable"), Text(view, "OrbitRecommendationsSummaryStatusText"));

            view.SetRecommendationSummary(new(Now.AddMinutes(-4), Now, loc.Text("OrbitRecommendationsSummaryCount", 4), 4,
                [new("Stale recommendation", "This evidence is no longer current.")]));
            Assert.Equal(loc.Text("OrbitRecommendationsSummaryUnavailable"), Text(view, "OrbitRecommendationsSummaryStatusText"));
            Assert.Empty(Find<StackPanel>(view, "OrbitRecommendationsSummaryItems").Children);
            Assert.Equal(string.Empty, Text(view, "OrbitRecommendationsSummaryMoreText"));

            view.SetRecommendationSummary(new(Now.AddMinutes(1), Now, loc.Text("OrbitRecommendationsSummaryCount", 4), 4,
                [new("Future recommendation", "A future snapshot is not current evidence.")]));
            Assert.Equal(loc.Text("OrbitRecommendationsSummaryUnavailable"), Text(view, "OrbitRecommendationsSummaryStatusText"));
            Assert.Empty(Find<StackPanel>(view, "OrbitRecommendationsSummaryItems").Children);

            view.SetRecommendationSummary(new(null, Now, loc.Text("OrbitRecommendationsSummaryUnavailable"), 0, []));
            Assert.Equal(loc.Text("OrbitRecommendationsSummaryUnavailable"), Text(view, "OrbitRecommendationsSummaryStatusText"));
            Assert.Equal(loc.Text("OrbitRecommendationsSummaryNoSnapshotTime"), Text(view, "OrbitRecommendationsSummaryTimeText"));

            var refreshView = new SituationSubsystemView();
            var currentSnapshot = Snapshot();
            refreshView.Render(currentSnapshot, loc, Now);
            refreshView.SetRecommendationSummary(new(Now, Now, loc.Text("OrbitRecommendationsSummaryCount", 1), 1,
                [new("Review current evidence", "The current snapshot supports this recommendation.")]));
            Assert.Single(Find<StackPanel>(refreshView, "OrbitRecommendationsSummaryItems").Children);
            refreshView.Render(currentSnapshot, loc, Now.AddMinutes(4));
            Assert.Equal(loc.Text("OrbitRecommendationsSummaryUnavailable"), Text(refreshView, "OrbitRecommendationsSummaryStatusText"));
            Assert.Empty(Find<StackPanel>(refreshView, "OrbitRecommendationsSummaryItems").Children);
            Assert.Equal(string.Empty, Text(refreshView, "OrbitRecommendationsSummaryMoreText"));
        });

    [Fact]
    public void Orbit_empty_recommendation_status_requires_usable_current_evidence()
    {
        var missing = Snapshot() with
        {
            DataState = new(new("collector", null, "unavailable", null),
                new("collector", null, "unavailable", null),
                new("collector", null, "unavailable", null),
                new("filesystem", null, "unavailable", null),
                Available, Available, Available)
        };
        Assert.False(OrbitRecommendationEvidenceAvailability.HasCurrentEvidence(missing, Now));

        var cpuEvidence = missing with
        {
            DataState = missing.DataState! with { Cpu = Available },
            RecentCpu = [new(Now.AddSeconds(-10), 42)]
        };
        Assert.True(OrbitRecommendationEvidenceAvailability.HasCurrentEvidence(cpuEvidence, Now));
        Assert.False(OrbitRecommendationEvidenceAvailability.HasCurrentEvidence(cpuEvidence with
        {
            DataState = cpuEvidence.DataState! with { Cpu = new("collector", null, "unavailable", null) }
        }, Now));

        var disk = new ViewDisk("C:\\", 20, 100, Now) { IsLowSpace = false };
        var diskWithoutAggregateState = missing with
        {
            Disks = [disk]
        };
        Assert.True(OrbitRecommendationEvidenceAvailability.HasCurrentEvidence(diskWithoutAggregateState, Now));
        Assert.Empty(new RecommendationEngine().Evaluate(diskWithoutAggregateState, Now));
        var outsideDiskLimit = Enumerable.Range(0, 9)
            .Select(index => new ViewDisk($"{index}:\\", 0, 0, Now))
            .Append(disk)
            .ToArray();
        Assert.False(OrbitRecommendationEvidenceAvailability.HasCurrentEvidence(missing with
        {
            DataState = missing.DataState! with { Disks = Available },
            Disks = outsideDiskLimit
        }, Now));

        var unrelatedIncident = new ViewIncident("event", "Active", "windows_update", 90, "High", Now, 1);
        var currentCrash = unrelatedIncident with { Code = "windows_bugcheck", AtUtc = Now.AddHours(-1) };
        Assert.False(OrbitRecommendationEvidenceAvailability.HasCurrentEvidence(missing with { Incidents = [unrelatedIncident] }, Now));
        Assert.True(OrbitRecommendationEvidenceAvailability.HasCurrentEvidence(missing with { Incidents = [currentCrash] }, Now));
    }

    [Fact]
    public void Open_incident_records_without_justified_repair_have_distinct_localized_reason()
    {
        var snapshot = Snapshot() with
        {
            Incidents = [new ViewIncident("record", "Active", "other_diagnosis", 90, "High", Now.AddHours(-2), 1)]
        };
        var key = RecommendationText.EmptyStatusKey(snapshot, Now);
        Assert.Equal("OrbitRecommendationsSummaryOpenIncidentsNoRepair", key);
        foreach (var culture in new[] { "en", "cs-CZ", "de" })
        {
            var language = new DesktopLocalization(new TranslationPreferences(culture), CultureInfo.GetCultureInfo(culture));
            Assert.NotEqual(key, language.Text(key));
            Assert.NotEqual(language.Text("OrbitRecommendationsSummaryEmpty"), language.Text(key));
            Assert.NotEqual(language.Text("OrbitRecommendationsSummaryEvidenceUnavailable"), language.Text(key));
        }
        foreach (var state in new[] { "Resolved", "Failed", "unknown" })
            Assert.NotEqual(key, RecommendationText.EmptyStatusKey(snapshot with
            { Incidents = [snapshot.Incidents[0] with { State = state }] }, Now));
        Assert.NotEqual(key, RecommendationText.EmptyStatusKey(snapshot with
            { Incidents = [snapshot.Incidents[0] with { AtUtc = Now.AddSeconds(1) }] }, Now));
    }

    [Fact]
    public Task Orbit_hardware_inventory_is_embedded_and_load_is_explicitly_invoked() =>
        StaTest.RunAsync(() =>
        {
            var loc = new DesktopLocalization(new TranslationPreferences("en"), CultureInfo.GetCultureInfo("en"));
            var view = new SituationSubsystemView();
            var readRequests = 0;
            view.HardwareInventoryReadRequested = () => readRequests++;
            view.Render(Snapshot(), loc, Now);
            view.SelectOrbitArea(6);
            Assert.Equal(0, readRequests);

            const string current = "Graphics adapters\nPCI-enumerated";
            const string history = "Earlier adapter\nsource: Windows GPU inventory";
            var header = loc.Text("HardwareInventoryHistoryHeader", 1);
            view.PresentHardwareInventory(current, history, header, hasHistory: true);
            var inventory = Assert.IsType<HardwareInventoryView>(view.FindName("OrbitHardwareInventoryView"));
            Assert.Equal(current, inventory.CurrentTextElement.Text);
            Assert.Equal(history, inventory.HistoryTextElement.Text);
            Assert.Equal(header, inventory.HistoryExpanderElement.Header);
            Assert.True(inventory.ReadButtonElement.IsEnabled);

            inventory.ReadButtonElement.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, readRequests);
        });

    [Fact]
    public Task Orbit_product_components_keep_transport_and_windows_service_state_separate() =>
        StaTest.RunAsync(() =>
        {
            var loc = new DesktopLocalization(new TranslationPreferences("en"), CultureInfo.GetCultureInfo("en"));
            var view = new SituationSubsystemView();
            var ready = Snapshot() with
            {
                Degraded = true,
                ProductServiceStates = new(new(ServiceStateCoverage.ServiceControllerSource, Now.AddSeconds(-30), "available", null),
                    HostServiceStatus.Stopped, HostServiceStatus.Running)
            };

            view.Render(ready, loc, Now);
            Assert.Equal("HostAgent Service · Dashboard connection active", Text(view, "OrbitProductServiceText"));
            Assert.Contains(loc.Text("Running"), Text(view, "OrbitProductHelperText"));
            Assert.Contains(loc.Text("Stopped"), Text(view, "OrbitProductServiceDetails"));

            var evidence = ready.ProductServiceStates!.Evidence;
            (ViewDataState Evidence, string Label)[] limitations =
            [
                (evidence with { Status = "access_denied", Reason = "access_denied" }, "DataTrustAccessDenied"),
                (evidence with { Status = "unavailable", Reason = "collector_unavailable" }, "DataTrustUnavailable"),
                (evidence with { Status = "unknown", Reason = "incomplete_sample" }, "DataTrustUnknown"),
                (evidence with { AtUtc = Now.AddMinutes(-4) }, "DataTrustStale"),
                (evidence with { AtUtc = Now.AddSeconds(1) }, "DataTrustUnknown"),
                (evidence with { Source = "unverified" }, "DataTrustUnknown"),
                (evidence with { AtUtc = null }, "DataTrustUnknown")
            ];
            foreach (var (limited, label) in limitations)
            {
                view.Render(ready with { ProductServiceStates = ready.ProductServiceStates with { Evidence = limited } }, loc, Now);
                Assert.Equal(loc.Text("OrbitProductHelperLine", loc.Text(label)), Text(view, "OrbitProductHelperText"));
                Assert.Contains(loc.Text("OrbitProductServiceResponding"), Text(view, "OrbitProductServiceText"));
            }

            var missing = ready.ProductServiceStates with { Helper = null };
            view.Render(ready with { ProductServiceStates = missing }, loc, Now);
            Assert.Contains(loc.Text("DataTrustUnknown"), Text(view, "OrbitProductHelperText"));
            view.Render(ready with { ProductServiceStates = null, Services = [new("HostAgent.Helper", "Running")] }, loc, Now);
            Assert.Contains(loc.Text("DataTrustUnknown"), Text(view, "OrbitProductHelperText"));
            view.Render(ready, loc, Now.AddMinutes(4));
            Assert.Contains(loc.Text("OrbitProductServiceUnavailable"), Text(view, "OrbitProductServiceText"));
            Assert.Contains(loc.Text("DataTrustUnavailable"), Text(view, "OrbitProductHelperText"));
            view.Render(null, loc, Now);
            Assert.Contains(loc.Text("OrbitProductServiceUnavailable"), Text(view, "OrbitProductServiceText"));
            Assert.Contains(loc.Text("DataTrustUnavailable"), Text(view, "OrbitProductHelperText"));
            Assert.DoesNotContain(loc.Text("Running"), Text(view, "OrbitProductHelperText"));
        });

    [Theory]
    [InlineData("cs-CZ", "Služba HostAgent", "Pomocná služba HostAgent", "nebyla ověřena")]
    [InlineData("en", "HostAgent Service", "HostAgent Helper", "has not been checked")]
    [InlineData("de", "HostAgent-Dienst", "HostAgent-Hilfsdienst", "wurde nicht geprüft")]
    public Task Orbit_product_components_localize_status_and_expand_cached_details_without_navigation(
        string language, string serviceLabel, string helperLabel, string scope) =>
        StaTest.RunAsync(() =>
        {
            var loc = new DesktopLocalization(new TranslationPreferences(language), CultureInfo.GetCultureInfo(language));
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                var at = Now.AddSeconds(-30);
                view.Render(Snapshot() with
                {
                    ProductServiceStates = new(new(ServiceStateCoverage.ServiceControllerSource, at, "available", null),
                        HostServiceStatus.Running, HostServiceStatus.Stopped)
                }, loc, Now);
                window.Show();
                window.UpdateLayout();

                Assert.StartsWith(serviceLabel, Text(view, "OrbitProductServiceText"));
                Assert.StartsWith(helperLabel, Text(view, "OrbitProductHelperText"));
                Assert.Contains(loc.Text("Stopped"), Text(view, "OrbitProductHelperText"));
                Assert.Contains(scope, Text(view, "OrbitProductHelperScope"));
                var expanded = Find<Expander>(view, "OrbitProductTechnicalDetails");
                Assert.False(expanded.IsExpanded);
                Assert.False(Find<TextBlock>(view, "OrbitProductHelperDetails").IsVisible);

                var routes = new List<DesktopRoute>();
                var windowsAreas = new List<WindowsArea>();
                view.OrbitCenterRequested = routes.Add;
                view.WindowsAreaRequested = windowsAreas.Add;
                expanded.IsExpanded = true;
                window.UpdateLayout();
                Assert.True(Find<TextBlock>(view, "OrbitProductHelperDetails").IsVisible);
                Assert.Contains("HostAgent.Helper", Text(view, "OrbitProductHelperDetails"));
                Assert.Contains(ServiceStateCoverage.ServiceControllerSource, Text(view, "OrbitProductHelperDetails"));
                Assert.Contains(at.ToLocalTime().ToString("G", loc.Culture), Text(view, "OrbitProductHelperDetails"));
                Assert.Contains(Now.ToLocalTime().ToString("G", loc.Culture), Text(view, "OrbitProductServiceDetails"));
                Assert.Empty(routes);
                Assert.Empty(windowsAreas);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Orbit_center_and_topic_actions_route_only_to_their_existing_destinations() =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                window.Show();
                view.Render(Snapshot(), loc, Now);
                window.UpdateLayout();
                var centerRoutes = new List<DesktopRoute>();
                var windowsAreas = new List<WindowsArea>();
                var hardwareRequested = false;
                var securityRequested = false;
                var maintenanceRequested = false;
                view.OrbitCenterRequested = centerRoutes.Add;
                view.WindowsAreaRequested = windowsAreas.Add;
                view.HardwareManagementRequested = () => hardwareRequested = true;
                view.SecurityDetailsRequested = () => securityRequested = true;
                view.DiskMaintenanceRequested = () => maintenanceRequested = true;

                Find<Button>(view, "OrbitCenterIncidentsAction").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Empty(centerRoutes);
                Assert.Equal(Visibility.Visible, Find<StackPanel>(view, "OrbitCenterIncidentSummaryContent").Visibility);
                Find<Button>(view, "OrbitCenterOpenIncidentHistoryAction").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Find<Button>(view, "OrbitCenterRecommendationsAction").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(new[] { DesktopRoute.Events, DesktopRoute.Recommendations }, centerRoutes);

                var topicChoices = Choices(view, "SubsystemList");
                for (var index = 0; index < topicChoices.Length; index++)
                {
                    topicChoices[index].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    AssertTopicManagementActions(view, index == 5 ? Visibility.Visible : Visibility.Collapsed);
                }
                Choices(view, "SubsystemList")[5].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                AssertTopicManagementActions(view, Visibility.Visible);
                Find<Button>(view, "ProcessesManagementAction").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Find<Button>(view, "ServicesManagementAction").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Find<Button>(view, "ApplicationsManagementAction").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Find<Button>(view, "StartupManagementAction").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(new[] { WindowsArea.Processes, WindowsArea.Services, WindowsArea.Applications, WindowsArea.Startup }, windowsAreas);
                Choices(view, "SubsystemList")[0].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                AssertTopicManagementActions(view, Visibility.Collapsed);

                Choices(view, "SubsystemList")[3].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Find<Button>(view, "OrbitStorageInventoryAction").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Find<Button>(view, "OrbitDiskMaintenanceAction").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(WindowsArea.Disks, windowsAreas[^1]);
                Assert.True(maintenanceRequested);

                Choices(view, "SubsystemList")[2].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Find<Button>(view, "HardwareManagementAction").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Choices(view, "SubsystemList")[7].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Find<Button>(view, "SecurityManagementAction").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Find<Button>(view, "WindowsEventsManagementAction").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(WindowsArea.Events, windowsAreas[^1]);
                Assert.True(hardwareRequested);
                Assert.True(securityRequested);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Orbit_center_incidents_uses_only_loaded_partial_snapshot_and_routes_to_evidence() =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                window.Show();
                var incidents = Enumerable.Range(1, 7).Select(index => new ViewIncident(
                    $"incident-{index}", "Detected", $"CODE{index}", 90, "warning", Now.AddMinutes(-index), index)
                {
                    CreatedAtUtc = Now.AddMinutes(-index)
                }).ToArray();
                var snapshot = Snapshot() with { Incidents = incidents, SupportsIncidentHistory = true };
                var evidenceIds = new List<string?>();
                var routes = new List<DesktopRoute>();
                var incidentalReads = 0;
                view.IncidentEvidenceRequested = evidenceIds.Add;
                view.OrbitCenterRequested = routes.Add;
                view.LoadNetworkDiagnosticsAsync = _ => { incidentalReads++; return Task.FromResult<ViewNetworkDiagnostics?>(null); };
                view.Render(snapshot, loc, Now);
                view.SelectOrbitArea(5);
                Assert.Equal(Visibility.Visible, Find<WrapPanel>(view, "TopicManagementActions").Visibility);
                Assert.Equal(Visibility.Visible, Find<Button>(view, "ServicesManagementAction").Visibility);

                Find<Button>(view, "OrbitCenterIncidentsAction").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

                var rows = Find<StackPanel>(view, "OrbitCenterIncidentRows").Children.OfType<Button>().ToArray();
                var history = Find<Button>(view, "OrbitCenterOpenIncidentHistoryAction");
                Assert.Equal(Visibility.Collapsed, Find<WrapPanel>(view, "TopicManagementActions").Visibility);
                Assert.Equal(Visibility.Collapsed, Find<StackPanel>(view, "HardwareContent").Visibility);
                Assert.Equal(Visibility.Collapsed, Find<StackPanel>(view, "RamContent").Visibility);
                Assert.Equal(Visibility.Collapsed, Find<StackPanel>(view, "NetworkContent").Visibility);
                Assert.Equal(Visibility.Collapsed, Find<StackPanel>(view, "SecurityContent").Visibility);
                Assert.Equal(Visibility.Collapsed, Find<StackPanel>(view, "DiskContent").Visibility);
                Assert.Equal(5, rows.Length);
                Assert.Contains("část dostupných", Text(view, "OrbitCenterIncidentSnapshotStatusText"));
                Assert.Contains("Nedávné události", Text(view, "OrbitCenterIncidentScopeText"));
                Assert.Empty(routes);
                Assert.Equal(0, incidentalReads);
                Assert.True(history.IsEnabled);
                Assert.Same(history, Keyboard.FocusedElement);
                Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(rows[0])));
                rows[0].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(Visibility.Visible, Find<StackPanel>(view, "OrbitCenterSelectedIncidentPanel").Visibility);
                Assert.Empty(evidenceIds);
                Find<Button>(view, "OrbitCenterOpenSelectedIncidentEvidenceAction").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(new[] { "incident-1" }, evidenceIds);
                Assert.Empty(routes);

                history.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(new[] { DesktopRoute.Events }, routes);
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData("en")]
    [InlineData("cs-CZ")]
    [InlineData("de")]
    public Task Orbit_center_incident_rows_show_a_localized_loaded_summary_and_keep_the_evidence_route(string language) =>
        StaTest.RunAsync(() =>
        {
            var culture = CultureInfo.GetCultureInfo(language);
            var loc = new DesktopLocalization(new TranslationPreferences(language), culture);
            var incident = new ViewIncident("orbit-detail", "Detected", "service_stopped", 82, "Warning",
                Now.AddMinutes(-8), 3)
            {
                CreatedAtUtc = Now.AddMinutes(-12),
                UpdatedAtUtc = Now.AddMinutes(-8),
                AffectedService = "ExampleService"
            };
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            var evidenceIds = new List<string?>();
            view.IncidentEvidenceRequested = evidenceIds.Add;
            try
            {
                window.Show();
                view.Render(Snapshot() with { Incidents = [incident] }, loc, Now);
                Find<Button>(view, "OrbitCenterIncidentsAction").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

                var row = Assert.Single(Find<StackPanel>(view, "OrbitCenterIncidentRows").Children.OfType<Button>());
                var detailPanel = Find<StackPanel>(view, "OrbitCenterSelectedIncidentPanel");
                var openEvidence = Find<Button>(view, "OrbitCenterOpenSelectedIncidentEvidenceAction");
                Assert.Equal(Visibility.Collapsed, detailPanel.Visibility);
                Assert.Contains(loc.Text("IncidentDetailsAndLimitedEvidence"), AutomationProperties.GetName(row));
                row.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(Visibility.Visible, detailPanel.Visibility);
                var detail = Text(view, "OrbitCenterSelectedIncidentText");
                Assert.Contains(loc.Text("IncidentCodeStatusConfidence",
                    loc.Text("IncidentSummary", TechnicalText.Format(incident.Code, culture), incident.AtUtc.ToUniversalTime().ToString("u")),
                    TechnicalText.Format(incident.Code, culture), TechnicalText.Format(incident.State, culture), incident.Confidence), detail);
                Assert.Contains($"{loc.Text("DesignSeverity")}: {TechnicalText.Format(incident.Severity, culture)}", detail);
                Assert.Contains($"{loc.Text("Occurrences")}: 3", detail);
                Assert.Contains(loc.Text("IncidentHistoryCreated"), detail);
                Assert.Contains(loc.Text("IncidentHistoryUpdated"), detail);
                Assert.Contains(loc.Text("AffectedService", "ExampleService"), detail);
                Assert.Equal(loc.Text("ReviewSavedEvidence"), openEvidence.Content);

                openEvidence.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(new[] { "orbit-detail" }, evidenceIds);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Orbit_center_incidents_keeps_empty_stale_and_unknown_snapshots_explicit() =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            view.Render(Snapshot() with { Incidents = [] }, loc, Now);
            Find<Button>(view, "OrbitCenterIncidentsAction").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Contains("nepotvrzuje", Assert.IsType<TextBlock>(Find<StackPanel>(view, "OrbitCenterIncidentRows").Children[0]).Text);

            view.Render(Snapshot() with { GeneratedAtUtc = Now.AddMinutes(-4), Incidents = [new("old", "Active", "OLD", 50, "info", Now.AddMinutes(-5), 1)] }, loc, Now);
            Assert.Contains("může být neaktuální", Text(view, "OrbitCenterIncidentSnapshotStatusText"));
            Assert.Single(Find<StackPanel>(view, "OrbitCenterIncidentRows").Children.OfType<Button>());

            view.Render(Snapshot() with { GeneratedAtUtc = Now.AddSeconds(1), Incidents = [new("future", "Active", "FUTURE", 50, "info", Now.AddMinutes(-5), 1)] }, loc, Now);
            Assert.Contains("nelze potvrdit aktuálnost", Text(view, "OrbitCenterIncidentSnapshotStatusText"));
            Assert.Empty(Find<StackPanel>(view, "OrbitCenterIncidentRows").Children);
        });

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public Task Security_area_shows_independent_fresh_sources_and_partial_profile_values(string language) =>
        StaTest.RunAsync(() =>
        {
            var loc = new DesktopLocalization(new TranslationPreferences(language), CultureInfo.GetCultureInfo(language));
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                var defender = new ViewDefenderStatus("WMI", "active", Now, null,
                    "active", true, true, true);
                var firewall = new ViewFirewallPosture("COM", "local_settings", Now,
                    "partial", "profile_read_incomplete", 3,
                    [new("private", true, "available", null),
                     new("public", null, "access_denied", "access_denied")]);
                view.Render(Snapshot(), loc, Now);
                view.SetSecuritySources(defender, firewall,
                    new(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "available", Now, null, true, true));
                window.Show();
                Choices(view, "SubsystemList")[7].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                window.UpdateLayout();

                Assert.Equal(loc.Text("OrbitSecurityScope"), Text(view, "DetailStatus"));
                Assert.Contains(loc.Text("DefenderStatusActive"), Text(view, "OrbitSecurityDefenderStatusText"));
                Assert.Contains(loc.Text("FirewallStatusPartial"), Text(view, "OrbitSecurityFirewallStatusText"));
                Assert.Contains(loc.Text("OrbitSecuritySampledAt", Now.ToLocalTime().ToString("G", loc.Culture)),
                    Text(view, "OrbitSecurityDefenderStatusText"));
                Assert.Contains(loc.Text("OrbitSecuritySampledAt", Now.ToLocalTime().ToString("G", loc.Culture)),
                    Text(view, "OrbitSecurityFirewallStatusText"));
                Assert.Contains(loc.Text("FirewallProfileLine", loc.Text("FirewallProfile_private"),
                    loc.Text("FirewallProfileEnabled")), Text(view, "OrbitSecurityFirewallProfilesText"));
                Assert.Contains(loc.Text("FirewallProfileLine", loc.Text("FirewallProfile_public"),
                    loc.Text("FirewallProfileAccessDenied")), Text(view, "OrbitSecurityFirewallProfilesText"));
                Assert.Contains(loc.Text("FirewallReasonProfileReadIncomplete"),
                    Text(view, "OrbitSecurityFirewallStatusText"));
                Assert.Contains("WMI", Text(view, "OrbitSecurityDefenderDetailsText"));
                Assert.Contains("COM", Text(view, "OrbitSecurityFirewallDetailsText"));
                Assert.Contains(loc.Text("SecureBootStatusEnabled"), Text(view, "OrbitSecuritySecureBootStatusText"));
                Assert.Contains(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\State",
                    Text(view, "OrbitSecuritySecureBootDetailsText"));
                Assert.Contains(loc.Text("SecureBootEvidenceBooleanTrue"), Text(view, "OrbitSecuritySecureBootDetailsText"));
                Assert.False(Find<Expander>(view, "OrbitSecurityTechnicalDetailsExpander").IsExpanded);
                Assert.DoesNotContain("Secure", Text(view, "OrbitSecurityDefenderStatusText"), StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Secure", Text(view, "OrbitSecurityFirewallStatusText"), StringComparison.OrdinalIgnoreCase);
                Assert.Contains(loc.Text("OrbitSecuritySourceLimits"),
                    System.Windows.Automation.AutomationProperties.GetHelpText(Choices(view, "SubsystemList")[7]));
                Assert.Equal(System.Windows.Automation.AutomationLiveSetting.Polite,
                    System.Windows.Automation.AutomationProperties.GetLiveSetting(Find<TextBlock>(view, "OrbitSecurityDefenderStatusText")));
                Assert.Equal(loc.Text("DataTrustPartial"), Choices(view, "SubsystemList")[7].Tag);

                view.SetSecuritySources(new("WMI", "partial", Now, "protection_not_enabled", "active", true, false, true), firewall);
                Assert.Contains(loc.Text("DefenderReasonProtectionNotEnabled"),
                    Text(view, "OrbitSecurityDefenderStatusText"));
                Assert.DoesNotContain("protection_not_enabled", Text(view, "OrbitSecurityDefenderStatusText"));
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public Task Security_area_exposes_secure_boot_as_its_own_posture_source(string language) =>
        StaTest.RunAsync(() =>
        {
            var loc = new DesktopLocalization(new TranslationPreferences(language), CultureInfo.GetCultureInfo(language));
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                view.Render(Snapshot(), loc, Now);
                view.SetSecuritySources(null, null,
                    new(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "available", Now, null, true, true));
                window.Show();
                Choices(view, "SubsystemList")[7].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                window.UpdateLayout();

                var visibleSecurityText = string.Join(" ", VisualDescendants(Find<StackPanel>(view, "SecurityContent"))
                    .OfType<TextBlock>().Select(text => text.Text));
                Assert.Contains(loc.Text("OrbitSecuritySecureBootHeading"), visibleSecurityText);
                Assert.Contains(loc.Text("SecureBootStatusEnabled"), Text(view, "OrbitSecuritySecureBootStatusText"));
                Assert.Contains(loc.Text("OrbitSecuritySampledAt", Now.ToLocalTime().ToString("G", loc.Culture)),
                    Text(view, "OrbitSecuritySecureBootStatusText"));
                Assert.DoesNotContain("available", Text(view, "OrbitSecuritySecureBootStatusText"));
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public Task Security_area_shows_separate_TPM_and_BitLocker_freshness_and_denial(string language) =>
        StaTest.RunAsync(() =>
        {
            var loc = new DesktopLocalization(new TranslationPreferences(language), CultureInfo.GetCultureInfo(language));
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                view.Render(Snapshot(), loc, Now);
                view.SetSecuritySources(null, null, null, new(
                    new(TpmStatusEvidence.WmiSource, "available", Now, null, true, true, false, "2.0"),
                    new(BitLockerStatusEvidence.WmiSource, "partial", Now, "some_volume_status_unavailable", [
                        new("C:", "available", null, 1, 1, 100),
                        new("D:", "access_denied", "access_denied", null, null, null)])));
                window.Show();
                Choices(view, "SubsystemList")[7].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                window.UpdateLayout();

                Assert.Contains(loc.Text("TpmStatusAvailable"), Text(view, "OrbitSecurityTpmStatusText"));
                Assert.Contains(loc.Text("BitLockerStatusPartial"), Text(view, "OrbitSecurityBitLockerStatusText"));
                Assert.Contains(loc.Text("BitLockerProtectionOn"), Text(view, "OrbitSecurityBitLockerVolumesText"));
                Assert.Contains(loc.Text("BitLockerStatusAccessDenied"), Text(view, "OrbitSecurityBitLockerVolumesText"));
                Assert.Contains(TpmStatusEvidence.WmiSource, Text(view, "OrbitSecurityTpmDetailsText"));
                Assert.Contains(BitLockerStatusEvidence.WmiSource, Text(view, "OrbitSecurityBitLockerDetailsText"));
                Assert.Contains(Now.ToLocalTime().ToString("G", loc.Culture),
                    Text(view, "OrbitSecurityTpmDetailsText"));

                view.SetSecuritySources(null, null, null, new(
                    new(TpmStatusEvidence.TbsSource, "partial", Now, TpmStatusEvidence.TbsVersionOnlyReason, null, null, null, "2.0"),
                    new(BitLockerStatusEvidence.WmiSource, "unsupported", Now, "unsupported", [])));
                Assert.Contains(loc.Text("TpmStatusVersionOnly"), Text(view, "OrbitSecurityTpmStatusText"));
                Assert.Contains(TpmStatusEvidence.TbsSource, Text(view, "OrbitSecurityTpmDetailsText"));
                Assert.Contains("2.0", Text(view, "OrbitSecurityTpmDetailsText"));
                view.SetSecuritySources(null, null, null, new(
                    new(TpmStatusEvidence.TbsSource, "partial", Now, TpmStatusEvidence.TbsVersionOnlyReason, true, null, null, "2.0"),
                    new(BitLockerStatusEvidence.WmiSource, "unsupported", Now, "unsupported", [])));
                Assert.Contains(loc.Text("TpmStatusUnknown"), Text(view, "OrbitSecurityTpmStatusText"));
                Assert.Equal(loc.Text("TpmEvidenceUnavailable"), Text(view, "OrbitSecurityTpmDetailsText"));

                view.SetSecuritySources(null, null, null, new(
                    new(TpmStatusEvidence.WmiSource, "access_denied", Now, "access_denied", null, null, null, null),
                    new(BitLockerStatusEvidence.WmiSource, "unsupported", Now, "unsupported", [])));
                Assert.Contains(loc.Text("TpmStatusAccessDenied"), Text(view, "OrbitSecurityTpmStatusText"));
                Assert.Contains(loc.Text("BitLockerStatusUnsupported"), Text(view, "OrbitSecurityBitLockerStatusText"));
                Assert.Empty(Text(view, "OrbitSecurityBitLockerVolumesText"));
                Assert.DoesNotContain("access_denied", Text(view, "OrbitSecurityTpmStatusText"));

                view.SetSecuritySources(null, null, null, new(
                    new(TpmStatusEvidence.WmiSource, "stale", Now.AddMinutes(-16), "sample_expired", null, null, null, null),
                    new(BitLockerStatusEvidence.WmiSource, "stale", Now.AddMinutes(-16), "sample_expired", [])));
                Assert.Contains(loc.Text("TpmStatusStale"), Text(view, "OrbitSecurityTpmStatusText"));
                Assert.Contains(loc.Text("BitLockerStatusStale"), Text(view, "OrbitSecurityBitLockerStatusText"));
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public Task Security_area_keeps_each_source_freshness_and_denial_distinct_without_navigation(string language) =>
        StaTest.RunAsync(() =>
        {
            var loc = new DesktopLocalization(new TranslationPreferences(language), CultureInfo.GetCultureInfo(language));
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                var areas = new List<WindowsArea>();
                var securityDetailsOpened = false;
                view.WindowsAreaRequested = areas.Add;
                view.SecurityDetailsRequested = () => securityDetailsOpened = true;
                view.Render(Snapshot(), loc, Now);
                view.SetSecuritySources(null, null);
                window.Show();
                Choices(view, "SubsystemList")[7].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Contains(loc.Text("DefenderStatusUnavailable"), Text(view, "OrbitSecurityDefenderStatusText"));
                Assert.Contains(loc.Text("FirewallStatusUnavailable"), Text(view, "OrbitSecurityFirewallStatusText"));
                Assert.Contains(loc.Text("SecureBootStatusUnavailable"), Text(view, "OrbitSecuritySecureBootStatusText"));
                view.SetSecuritySources(
                    new("WMI", "active", Now, null, "active", true, true, true),
                    new("COM", "access_denied", Now.AddMinutes(-2), "access_denied", null, null, []),
                    new(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "available", Now.AddMinutes(-3), null, false, true));
                window.UpdateLayout();
                Assert.Contains(loc.Text("DefenderStatusActive"), Text(view, "OrbitSecurityDefenderStatusText"));
                Assert.Contains(loc.Text("FirewallStatusAccessDenied"), Text(view, "OrbitSecurityFirewallStatusText"));
                Assert.Contains(loc.Text("SecureBootStatusDisabled"), Text(view, "OrbitSecuritySecureBootStatusText"));
                Assert.Contains(loc.Text("OrbitSecuritySampledAt", Now.AddMinutes(-3).ToLocalTime().ToString("G", loc.Culture)),
                    Text(view, "OrbitSecuritySecureBootStatusText"));
                Assert.Contains("HKLM\\SYSTEM\\CurrentControlSet\\Control\\SecureBoot\\State",
                    Text(view, "OrbitSecuritySecureBootDetailsText"));
                Assert.Contains(loc.Text("SecureBootEvidenceBooleanFalse"), Text(view, "OrbitSecuritySecureBootDetailsText"));
                Assert.Contains(loc.Text("OrbitSecuritySampledAt", Now.AddMinutes(-2).ToLocalTime().ToString("G", loc.Culture)),
                    Text(view, "OrbitSecurityFirewallStatusText"));
                Assert.Contains(loc.Text("FirewallProfilesUnavailable"), Text(view, "OrbitSecurityFirewallProfilesText"));
                Assert.Empty(areas);
                Assert.False(securityDetailsOpened);

                view.SetSecuritySources(null,
                    new("COM", "partial", Now.AddMinutes(-16), "sample_expired", null, null,
                        [new("private", true, "available", null)]),
                    new(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "available", Now.AddMinutes(-16), null, true, true));
                Assert.Contains(loc.Text("DefenderStatusUnavailable"), Text(view, "OrbitSecurityDefenderStatusText"));
                Assert.Contains(loc.Text("FirewallStatusStale"), Text(view, "OrbitSecurityFirewallStatusText"));
                Assert.Contains(loc.Text("SecureBootStatusStale"), Text(view, "OrbitSecuritySecureBootStatusText"));
                Assert.Contains(loc.Text("FirewallProfilesUnavailable"), Text(view, "OrbitSecurityFirewallProfilesText"));

                view.SetSecuritySources(new("WMI", "stale", null, "invalid_sample", null, null, null, null),
                    new("COM", "local_settings", null, "stale", "invalid_sample", null, []),
                    new(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "stale", null, "invalid_sample", null, null));
                Assert.Contains(loc.Text("DefenderStatusStale"), Text(view, "OrbitSecurityDefenderStatusText"));
                Assert.Contains(loc.Text("FirewallStatusStale"), Text(view, "OrbitSecurityFirewallStatusText"));
                Assert.Contains(loc.Text("SecureBootStatusStale"), Text(view, "OrbitSecuritySecureBootStatusText"));

                view.SetSecuritySources(new("WMI", "unknown", Now, "future", null, null, null, null),
                    new("COM", "local_settings", Now.AddMinutes(16), "available", null, null, []),
                    new(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "available", Now.AddMinutes(1), null, true, true));
                Assert.Contains(loc.Text("OrbitSecurityUnknown"), Text(view, "OrbitSecurityDefenderStatusText"));
                Assert.Contains(loc.Text("FirewallStatusStale"), Text(view, "OrbitSecurityFirewallStatusText"));
                Assert.Contains(loc.Text("SecureBootStatusStale"), Text(view, "OrbitSecuritySecureBootStatusText"));

                view.SetSecuritySources(new("WMI", "access_denied", Now, "access_denied", null, null, null, null),
                    new("COM", "local_settings", null, "unknown", "waiting_for_sample", null, []),
                    new(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "access_denied", Now, "access_denied", null, null));
                Assert.Contains(loc.Text("DefenderStatusAccessDenied"), Text(view, "OrbitSecurityDefenderStatusText"));
                Assert.Contains(loc.Text("FirewallStatusUnknown"), Text(view, "OrbitSecurityFirewallStatusText"));
                Assert.Contains(loc.Text("SecureBootStatusAccessDenied"), Text(view, "OrbitSecuritySecureBootStatusText"));
                view.SetSecuritySources(null, null,
                    new(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "unknown", Now, "invalid_sample", null, null));
                Assert.Contains(loc.Text("SecureBootStatusUnknown"), Text(view, "OrbitSecuritySecureBootStatusText"));
                view.SetSecuritySources(null, null,
                    new("unexpected-source", "available", Now, null, true, true));
                Assert.Contains(loc.Text("SecureBootStatusUnknown"), Text(view, "OrbitSecuritySecureBootStatusText"));
                view.SetSecuritySources(null, null,
                    new(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "available", Now, "status_query_failed", true, true));
                Assert.Contains(loc.Text("SecureBootStatusUnknown"), Text(view, "OrbitSecuritySecureBootStatusText"));
                view.SetSecuritySources(null, null,
                    new(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "available", Now, null, false, true));
                Assert.Contains(loc.Text("SecureBootStatusDisabled"), Text(view, "OrbitSecuritySecureBootStatusText"));
                view.SetSecuritySources(null, null,
                    new(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "available", Now, null, false, false));
                Assert.Contains(loc.Text("SecureBootStatusNotSupported"), Text(view, "OrbitSecuritySecureBootStatusText"));
                view.SetSecuritySources(null, null,
                    new(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "available", Now, null, true, false));
                Assert.Contains(loc.Text("SecureBootStatusUnknown"), Text(view, "OrbitSecuritySecureBootStatusText"));
                view.SetSecuritySources(null, null,
                    new(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "available", Now, null, true, true));
                Assert.Contains(loc.Text("SecureBootStatusEnabled"), Text(view, "OrbitSecuritySecureBootStatusText"));
                view.SetSecuritySources(null, null,
                    new(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "available", Now, null, true, null));
                Assert.Contains(loc.Text("SecureBootStatusUnknown"), Text(view, "OrbitSecuritySecureBootStatusText"));
                view.SetSecuritySources(new("WMI", "active", Now, null, "active", true, true, true), null);
                Assert.Equal(loc.Text("DataTrustPartial"), Choices(view, "SubsystemList")[7].Tag);
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData(900)]
    [InlineData(420)]
    public Task Network_detail_shows_passive_counts_and_stored_probe_results_without_identifiers(double width) =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView { CanOpenNetworkTools = true };
            var window = new Window { Content = view, Width = width, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                window.Show();
                var snapshot = Snapshot() with
                {
                    ConnectedAdapters = 2,
                    NetworkChecks = new(Now, true, [new("Gateway", "Succeeded"), new("InternetIp", "Succeeded"),
                        new("DnsResolution", "Succeeded")])
                };
                var openTools = false;
                view.NetworkToolsRequested = () => openTools = true;
                view.LoadNetworkDiagnosticsAsync = _ => Task.FromResult<ViewNetworkDiagnostics?>(new(
                    Available with { Source = "network" },
                    [new("Up", 1, 1) { AdapterId = "private-guid", Ipv4GatewayCount = 1,
                        Ipv6GatewayCount = 0, Ipv4DnsCount = 1, Ipv6DnsCount = 1 }], false,
                    [new("Gateway", new("ICMP", Now, "available", null), 12, 0),
                        new("InternetIp", new("ICMP", Now, "partial", "response_loss"), 24, 33.3),
                        new("DnsResolution", new("DNS", Now, "available", null), 8, null)]));
                view.Render(snapshot, loc, Now);
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(width >= 760 ? Visibility.Visible : Visibility.Collapsed, Find<Grid>(view, "Map").Visibility);
                Choices(view, "SubsystemList")[4].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                window.UpdateLayout();
                Assert.Equal(Visibility.Visible, Find<StackPanel>(view, "NetworkContent").Visibility);

                Assert.Contains(loc.Text("NetworkActiveAdaptersThisDoesNotVerifyInternetAccess", 2), Text(view, "NetworkCurrentText"));
                Assert.Contains("Adaptér 1", Text(view, "NetworkAdaptersText"));
                Assert.Contains("IPv4 1", Text(view, "NetworkAdaptersText"));
                Assert.Contains("IPv6 1", Text(view, "NetworkAdaptersText"));
                Assert.DoesNotContain("private-guid", Text(view, "NetworkAdaptersText"));
                Assert.Contains(loc.Text("NetDetailIcmpAverageRtt", 12d), Text(view, "NetworkIcmpText"));
                Assert.Contains(loc.Text("NetDetailPartialResponse"), Text(view, "NetworkIcmpText"));
                Assert.Contains(loc.Text("NetDetailLoss", 33.3d), Text(view, "NetworkIcmpText"));
                Assert.Contains(loc.Text("NetDetailElapsed", 8d), Text(view, "NetworkDnsText"));
                Assert.Contains(loc.Text("OrbitNetworkProbesEnabled", Now.ToLocalTime().ToString("G", loc.Culture)),
                    Text(view, "NetworkProbeSettingsText"));
                var toolsAction = Find<Button>(view, "NetworkToolsAction");
                Assert.Equal(Visibility.Visible, toolsAction.Visibility);
                Assert.False(openTools);
                toolsAction.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.True(openTools);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Network_adapter_list_keeps_all_26_rows_in_a_bounded_accessible_scroll_view() =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                window.Show();
                view.LoadNetworkDiagnosticsAsync = _ => Task.FromResult<ViewNetworkDiagnostics?>(new(
                    Available with { Source = "network" },
                    Enumerable.Range(1, 26).Select(index => new ViewNetworkAdapter("Up", index, index)
                    {
                        AdapterId = $"private-id-{index}", Ipv4GatewayCount = 1
                    }).ToArray(), false, []));
                view.Render(Snapshot(), loc, Now);
                Choices(view, "SubsystemList")[4].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

                var text = Text(view, "NetworkAdaptersText");
                var scroll = Find<ScrollViewer>(view, "NetworkAdaptersScrollViewer");
                Assert.Contains(loc.Text("NetDetailAdapterCount", 26), text);
                Assert.Contains("Adaptér 1", text);
                Assert.Contains("Adaptér 26", text);
                Assert.DoesNotContain("private-id-", text);
                Assert.Equal(220, scroll.MaxHeight);
                Assert.True(scroll.Focusable);
                Assert.True(scroll.IsTabStop);
                foreach (var language in new[] { "cs-CZ", "en", "de" })
                {
                    loc.SelectLanguage(language);
                    loc.Apply(window);
                    Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(scroll)));
                    Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetHelpText(scroll)));
                    Assert.Equal(loc.Text("NetworkAdaptersListName"), AutomationProperties.GetName(scroll));
                    Assert.Equal(loc.Text("NetworkAdaptersListHelp"), AutomationProperties.GetHelpText(scroll));
                }
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Network_rates_use_completion_time_for_delayed_responses_and_still_reject_future_samples() =>
        StaTest.RunAsync(async () =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            var completionTime = Now;
            view.NetworkRateClock = () => completionTime;
            var pending = new TaskCompletionSource<ViewNetworkDiagnostics?>(TaskCreationOptions.RunContinuationsAsynchronously);
            view.LoadNetworkDiagnosticsAsync = _ => pending.Task;
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                view.Render(Snapshot(), loc, Now);
                window.Show();
                Choices(view, "SubsystemList")[4].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Contains(loc.Text("OrbitNetworkRateUnavailable"), Text(view, "NetworkRateStateText"));

                completionTime = Now.AddSeconds(3);
                pending.SetResult(new ViewNetworkDiagnostics(Available with { Source = "network" }, [], false, [])
                {
                    RateState = new("NetworkInterface.GetIPStatistics", Now.AddSeconds(2), "available", null),
                    RateIdentityScope = "managed_windows_adapter_guid_and_ipv4_index",
                    Rates = [new("Wi-Fi", "Up", Now.AddSeconds(2), TimeSpan.FromSeconds(2), 1024, 512, null)]
                });
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Contains(loc.Text("OrbitNetworkRateCurrent", "1 s"), Text(view, "NetworkRatesText"));

                completionTime = Now.AddSeconds(20);
                view.Render(Snapshot(), loc, Now);
                Assert.Contains(loc.Text("OrbitNetworkRateStale", "18 s"), Text(view, "NetworkRateStateText"));

                completionTime = Now.AddSeconds(3);
                view.LoadNetworkDiagnosticsAsync = _ => Task.FromResult<ViewNetworkDiagnostics?>(new(
                    Available with { Source = "network" }, [], false, [])
                {
                    RateState = new("NetworkInterface.GetIPStatistics", Now.AddSeconds(4), "available", null),
                    Rates = [new("Wi-Fi", "Up", Now.AddSeconds(4), TimeSpan.FromSeconds(2), 1024, 512, null)]
                });
                Choices(view, "SubsystemList")[4].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Contains(loc.Text("OrbitNetworkRateUnknown"), Text(view, "NetworkRatesText"));
                completionTime = Now.AddSeconds(5);
                view.Render(Snapshot(), loc, Now);
                Assert.Contains(loc.Text("OrbitNetworkRateUnknown"), Text(view, "NetworkRatesText"));
                Assert.DoesNotContain(loc.Text("OrbitNetworkRateCurrent", "1 s"), Text(view, "NetworkRatesText"));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Network_radio_checked_and_click_start_one_load_while_pending_and_can_reopen_after_completion() =>
        StaTest.RunAsync(async () =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            view.NetworkRateClock = () => Now;
            var loads = 0;
            var pending = new TaskCompletionSource<ViewNetworkDiagnostics?>(TaskCreationOptions.RunContinuationsAsynchronously);
            view.LoadNetworkDiagnosticsAsync = _ => { loads++; return pending.Task; };
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                view.Render(Snapshot(), loc, Now);
                window.Show();
                var network = Choices(view, "SubsystemList")[4];
                network.RaiseEvent(new RoutedEventArgs(ToggleButton.CheckedEvent));
                network.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(1, loads);

                pending.SetResult(new ViewNetworkDiagnostics(Available with { Source = "network" }, [], false, [])
                {
                    RateState = new("NetworkInterface.GetIPStatistics", Now, "available", null),
                    Rates = []
                });
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                network.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(2, loads);
                Assert.Contains(loc.Text("NetDetailLoading"), Text(view, "NetworkDiagnosticStateText"));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Network_rates_are_per_adapter_local_receive_and_send_with_collapsed_provenance() =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            view.NetworkRateClock = () => Now;
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                view.LoadNetworkDiagnosticsAsync = _ => Task.FromResult<ViewNetworkDiagnostics?>(new(
                    Available with { Source = "network" }, [], false, [])
                {
                    RateState = new("NetworkInterface.GetIPStatistics", Now, "available", null),
                    RateIdentityScope = "managed_windows_adapter_guid_and_ipv4_index",
                    Rates =
                    [
                        new("Wi-Fi", "Up", Now, TimeSpan.FromSeconds(2), 0, 0, null)
                        { AdapterId = "private-guid-wifi", InterfaceIndex = 7 },
                        new("VPN", "Up", Now, TimeSpan.FromSeconds(2), 1024, 512, null)
                        { AdapterId = "private-guid-vpn", InterfaceIndex = 8 }
                    ]
                });
                view.Render(Snapshot(), loc, Now);
                window.Show();
                Choices(view, "SubsystemList")[4].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

                var summary = Text(view, "NetworkRatesText");
                Assert.Contains("Wi-Fi", summary);
                Assert.Contains("VPN", summary);
                Assert.Contains("Příjem", summary);
                Assert.Contains("Odesílání", summary);
                Assert.Contains("0 B/s", summary);
                Assert.Contains(loc.Text("OrbitNetworkRateCurrent", "0 s"), summary);
                Assert.DoesNotContain("private-guid", summary);
                Assert.DoesNotContain("Internet", summary);
                Assert.Contains("maximální rychlost internetového připojení", Text(view, "NetworkRateScopeText"));
                Assert.False(Find<Expander>(view, "NetworkRateDetailsExpander").IsExpanded);
                Assert.Contains("private-guid-wifi", Text(view, "NetworkRateDetailsText"));
                Assert.Contains("NetworkInterface.GetIPStatistics", Text(view, "NetworkRateDetailsText"));
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData("waiting", "partial", "waiting_for_second_sample", 0)]
    [InlineData("denied", "partial", "access_denied", 0)]
    [InlineData("stale", "available", null, -20)]
    [InlineData("unknown", "partial", "interface_identity_ambiguous", 0)]
    public Task Network_rates_never_present_invalid_or_stale_values_as_current(
        string _, string reportStatus, string? reason, int ageSeconds) =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            view.NetworkRateClock = () => Now;
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                var at = Now.AddSeconds(ageSeconds);
                view.LoadNetworkDiagnosticsAsync = _ => Task.FromResult<ViewNetworkDiagnostics?>(new(
                    Available with { Source = "network" }, [], false, [])
                {
                    RateState = new("NetworkInterface.GetIPStatistics", Now, reportStatus, null),
                    RateIdentityScope = "managed_windows_adapter_guid_and_ipv4_index",
                    Rates = [new("Wi-Fi", "Up", at, TimeSpan.FromSeconds(2),
                        reason is null ? 1024 : null, reason is null ? 512 : null, reason)
                    { AdapterId = "private-guid", InterfaceIndex = 7 }]
                });
                view.Render(Snapshot(), loc, Now);
                window.Show();
                Choices(view, "SubsystemList")[4].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

                var summary = Text(view, "NetworkRatesText");
                Assert.Contains("Wi-Fi", summary);
                Assert.DoesNotContain("1024", summary);
                Assert.DoesNotContain("512", summary);
                Assert.DoesNotContain("private-guid", summary);
                Assert.DoesNotContain("KiB/s", summary);
                var state = Text(view, "NetworkRateStateText");
                Assert.DoesNotContain(loc.Text("OrbitNetworkRateCurrent", "0 s"), state);
                if (reason == "waiting_for_second_sample") Assert.Contains(loc.Text("OrbitNetworkRateWaiting"), state);
                if (reason == "access_denied") Assert.Contains(loc.Text("OrbitNetworkRateDenied"), state);
                if (ageSeconds < 0) Assert.Contains(loc.Text("OrbitNetworkRateStale", "20 s"), state);
                if (reason == "interface_identity_ambiguous") Assert.Contains(loc.Text("OrbitNetworkRateUnknown"), summary);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Network_rates_distinguish_known_empty_from_unavailable() =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            view.NetworkRateClock = () => Now;
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                view.LoadNetworkDiagnosticsAsync = _ => Task.FromResult<ViewNetworkDiagnostics?>(new(
                    Available with { Source = "network" }, [], false, [])
                { RateState = new("NetworkInterface.GetIPStatistics", Now, "unknown", "no_interfaces"), Rates = [] });
                view.Render(Snapshot(), loc, Now);
                window.Show();
                Choices(view, "SubsystemList")[4].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Contains(loc.Text("OrbitNetworkRateEmpty"), Text(view, "NetworkRateStateText"));

                view.LoadNetworkDiagnosticsAsync = _ => Task.FromResult<ViewNetworkDiagnostics?>(new(
                    Available with { Source = "network" }, [], false, [])
                { RateState = new("NetworkInterface.GetIPStatistics", Now, "unavailable", "access_denied"), Rates = [] });
                view.Render(Snapshot(), loc, Now);
                Assert.Contains(loc.Text("OrbitNetworkRateDenied"), Text(view, "NetworkRateStateText"));
                Assert.DoesNotContain(loc.Text("OrbitNetworkRateEmpty"), Text(view, "NetworkRateStateText"));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Network_rates_explain_when_response_limit_omits_adapters() =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            view.NetworkRateClock = () => Now;
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                view.LoadNetworkDiagnosticsAsync = _ => Task.FromResult<ViewNetworkDiagnostics?>(new(
                    Available with { Source = "network" }, [], false, [])
                {
                    RateState = new("NetworkInterface.GetIPStatistics", Now, "partial", "response_limit"),
                    RateIdentityScope = "managed_windows_adapter_guid_and_ipv4_index",
                    Rates = [new("Wi-Fi", "Up", Now, TimeSpan.FromSeconds(2), null, null, "waiting_for_second_sample")
                    { AdapterId = "private-guid", InterfaceIndex = 7 }],
                    RateTruncated = true,
                    RateOmittedCount = 3
                });
                view.Render(Snapshot(), loc, Now);
                window.Show();
                Choices(view, "SubsystemList")[4].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

                Assert.Contains(loc.Text("OrbitNetworkRatePartialOmitted", 3), Text(view, "NetworkRateStateText"));
                Assert.DoesNotContain("private-guid", Text(view, "NetworkRatesText"));
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData(-20, "stale")]
    [InlineData(20, "future")]
    [InlineData(null, "missing")]
    public Task Network_empty_report_requires_a_current_report_timestamp(int? ageSeconds, string expectedState) =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            view.NetworkRateClock = () => Now;
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                view.LoadNetworkDiagnosticsAsync = _ => Task.FromResult<ViewNetworkDiagnostics?>(new(
                    Available with { Source = "network" }, [], false, [])
                {
                    RateState = new("NetworkInterface.GetIPStatistics",
                        ageSeconds is { } age ? Now.AddSeconds(age) : null, "unknown", "no_interfaces"),
                    Rates = [],
                    RateIdentityScope = "managed_windows_adapter_guid_and_ipv4_index"
                });
                view.Render(Snapshot(), loc, Now);
                window.Show();
                Choices(view, "SubsystemList")[4].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

                var state = Text(view, "NetworkRateStateText");
                Assert.DoesNotContain(loc.Text("OrbitNetworkRateEmpty"), state);
                Assert.Contains(expectedState == "stale"
                    ? loc.Text("OrbitNetworkRateStale", "20 s")
                    : loc.Text("OrbitNetworkRateUnknown"), state);
                Assert.Empty(Text(view, "NetworkRatesText"));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Network_detail_distinguishes_disabled_stale_denied_and_unknown_probe_data() =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                window.Show();
                var staleAt = Now.AddMinutes(-4);
                var snapshot = Snapshot() with { NetworkChecks = new(Now, false, []) };
                view.LoadNetworkDiagnosticsAsync = _ => Task.FromResult<ViewNetworkDiagnostics?>(new(
                    new("network", Now, "unavailable", "access_denied"), [], false,
                    [new("Gateway", new("ICMP", Now, "unavailable", "probe_disabled"), null, null),
                        new("InternetIp", new("ICMP", staleAt, "partial", "response_loss"), 14, 100),
                        new("DnsResolution", new("DNS", Now, "partial", "secret-target=1.2.3.4"), null, null)]));
                view.Render(snapshot, loc, Now);
                Choices(view, "SubsystemList")[4].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

                Assert.Contains(loc.Text("OrbitNetworkProbesDisabled", Now.ToLocalTime().ToString("G", loc.Culture)),
                    Text(view, "NetworkProbeSettingsText"));
                Assert.Contains(loc.Text("DataTrustAccessDenied"), Text(view, "NetworkDiagnosticStateText"));
                Assert.Contains(loc.Text("NetDetailDisabled"), Text(view, "NetworkIcmpText"));
                Assert.Contains(loc.Text("DataTrustStale"), Text(view, "NetworkIcmpText"));
                Assert.DoesNotContain(loc.Text("NetDetailLoss", 100d), Text(view, "NetworkIcmpText"));
                Assert.Contains(loc.Text("DataTrustPartial"), Text(view, "NetworkDnsText"));
                Assert.DoesNotContain("secret-target", Text(view, "NetworkDnsText"));
                Assert.Equal(Visibility.Collapsed, Find<Button>(view, "NetworkToolsAction").Visibility);

                view.LoadNetworkDiagnosticsAsync = _ => Task.FromResult<ViewNetworkDiagnostics?>(new(
                    Available with { Source = "network" }, [], false, []));
                var staleChecks = new ViewNetworkChecks(Now.AddMinutes(-4), true, []);
                view.Render(Snapshot() with { NetworkChecks = staleChecks }, loc, Now);
                Assert.Contains(loc.Text("OrbitNetworkProbeSettingsStale", staleChecks.AtUtc.ToLocalTime().ToString("G", loc.Culture)),
                    Text(view, "NetworkProbeSettingsText"));
                Assert.Contains(loc.Text("NetDetailEmpty"), Text(view, "NetworkAdaptersText"));

                view.Render(Snapshot(), loc, Now);
                Assert.Contains(loc.Text("OrbitNetworkProbeSettingsUnknown"), Text(view, "NetworkProbeSettingsText"));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Network_missing_diagnostic_report_keeps_probe_labels_and_reports_unavailable() =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                view.LoadNetworkDiagnosticsAsync = _ => Task.FromResult<ViewNetworkDiagnostics?>(null);
                view.Render(Snapshot(), loc, Now);
                window.Show();
                Choices(view, "SubsystemList")[4].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Contains(loc.Text("NetDetailGateway"), Text(view, "NetworkIcmpText"));
                Assert.Contains(loc.Text("NetDetailInternet"), Text(view, "NetworkIcmpText"));
                Assert.Contains(loc.Text("NetDetailDns"), Text(view, "NetworkDnsText"));
                Assert.Contains(loc.Text("NetDetailUnavailable"), Text(view, "NetworkDiagnosticStateText"));
                Assert.Contains(loc.Text("NetDetailUnavailable"), Text(view, "NetworkIcmpText"));
                view.Render(null, loc, Now);
                Assert.Contains(loc.Text("SubsystemNoCurrentValue"), Text(view, "NetworkCurrentText"));
                Assert.Equal(loc.Text("OrbitNetworkIncidentsUnavailable"), Text(view, "NetworkCurrentIncidentsText"));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Network_probe_shows_measured_full_packet_loss_without_inventing_latency() =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                view.LoadNetworkDiagnosticsAsync = _ => Task.FromResult<ViewNetworkDiagnostics?>(new(
                    Available with { Source = "network" }, [], false,
                    [new("Gateway", new("ICMP", Now, "unavailable", "read_timeout"), null, 100),
                        new("InternetIp", new("ICMP", Now, "unavailable", "read_timeout"), null, 100),
                        new("DnsResolution", new("DNS", Now, "unavailable", "read_timeout"), null, null)]));
                view.Render(Snapshot(), loc, Now);
                window.Show();
                Choices(view, "SubsystemList")[4].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

                Assert.Contains(loc.Text("NetDetailLoss", 100d), Text(view, "NetworkIcmpText"));
                Assert.DoesNotContain(" ms", Text(view, "NetworkIcmpText"));
                Assert.Contains(loc.Text("NetDetailTimeout"), Text(view, "NetworkIcmpText"));
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public Task Network_detail_uses_localized_headings_and_probe_state(string language) =>
        StaTest.RunAsync(() =>
        {
            var loc = new DesktopLocalization(new TranslationPreferences(language), CultureInfo.GetCultureInfo(language));
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                view.LoadNetworkDiagnosticsAsync = _ => Task.FromResult<ViewNetworkDiagnostics?>(new(
                    Available with { Source = "network" }, [], false,
                    [new("Gateway", new("ICMP", Now, "unavailable", "probe_disabled"), null, null),
                        new("InternetIp", new("ICMP", Now, "unavailable", "probe_disabled"), null, null),
                        new("DnsResolution", new("DNS", Now, "unavailable", "probe_disabled"), null, null)]));
                view.Render(Snapshot() with { NetworkChecks = new(Now, false, []) }, loc, Now);
                window.Show();
                Choices(view, "SubsystemList")[4].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

                Assert.Equal(loc.Text("OrbitNetworkCurrentHeading"), Text(view, "NetworkCurrentHeading"));
                Assert.Equal(loc.Text("OrbitNetworkRateHeading"), Text(view, "NetworkRateHeading"));
                Assert.Equal(loc.Text("OrbitNetworkRateScope"), Text(view, "NetworkRateScopeText"));
                Assert.Equal(loc.Text("NetDetailPassive"), Text(view, "NetworkAdaptersHeading"));
                Assert.Equal(loc.Text("OrbitNetworkIncidentsHeading"), Text(view, "NetworkIncidentsHeading"));
                Assert.Contains(loc.Text("OrbitNetworkProbesDisabled", Now.ToLocalTime().ToString("G", loc.Culture)),
                    Text(view, "NetworkProbeSettingsText"));
                Assert.Contains(loc.Text("NetDetailGateway"), Text(view, "NetworkIcmpText"));
                Assert.Contains(loc.Text("NetDetailDns"), Text(view, "NetworkDnsText"));
                Assert.Contains(loc.Text("OrbitNetworkNoThroughputHistory"),
                    Text(view, "NetworkThroughputLimitText"));
                Assert.Contains(loc.Text("OrbitNetworkLatestProbeSampleOnly"),
                    Text(view, "NetworkProbeHistoryLimitText"));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Network_incidents_use_only_known_codes_and_preserve_exact_evidence_ids() =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                string? selected = null;
                var codes = new[] { "gateway_failure", "dns_failure", "internet_connectivity_failure",
                    "gateway_unreachable", "dns_resolution_failure", "internet_unreachable", "network_unavailable" };
                var known = codes.Select((code, index) => new ViewIncident("incident-" + index, "Active", code, 75,
                    "High", Now.AddMinutes(-index), 1)).ToArray();
                var unrelated = known[0] with { Id = "unrelated-id", Code = "disk_capacity" };
                view.IncidentEvidenceRequested = id => selected = id;
                window.Show();
                view.Render(Snapshot() with { Incidents = known.Append(unrelated).ToArray() }, loc, Now);
                Choices(view, "SubsystemList")[4].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

                var currentLinks = Find<StackPanel>(view, "NetworkCurrentIncidentLinks").Children.OfType<Button>().ToArray();
                var historicalLinks = Find<StackPanel>(view, "NetworkHistoricalIncidentLinks").Children.OfType<Button>().ToArray();
                Assert.Equal(3, currentLinks.Length);
                Assert.Equal(4, historicalLinks.Length);
                Assert.Equal(codes.Take(3).Select(code => "incident-" + Array.IndexOf(codes, code)).OrderBy(id => id),
                    currentLinks.Select(button => (string)button.Tag).OrderBy(id => id));
                historicalLinks.Single(button => Equals(button.Tag, "incident-4"))
                    .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal("incident-4", selected);
                Assert.Contains(loc.Text("OrbitNetworkStoredIncidentsCount", 3), Text(view, "NetworkCurrentIncidentsText"));
                Assert.Contains(loc.Text("OrbitNetworkLegacyIncidentRecordsCount", 4), Text(view, "NetworkHistoricalIncidentsText"));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Delayed_network_read_cannot_replace_a_new_area_detail() =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            var pending = new TaskCompletionSource<ViewNetworkDiagnostics?>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                view.LoadNetworkDiagnosticsAsync = _ => pending.Task;
                view.Render(Snapshot(), loc, Now);
                window.Show();
                var choices = Choices(view, "SubsystemList");
                choices[4].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Contains(loc.Text("NetDetailLoading"), Text(view, "NetworkDiagnosticStateText"));
                choices[0].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                pending.SetResult(new(Available, [], false, []));
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

                Assert.Equal("CPU", Text(view, "DetailTitle"));
                Assert.Equal(Visibility.Collapsed, Find<StackPanel>(view, "NetworkContent").Visibility);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Delayed_network_read_cannot_replace_a_newer_network_snapshot() =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            var first = new TaskCompletionSource<ViewNetworkDiagnostics?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource<ViewNetworkDiagnostics?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            view.LoadNetworkDiagnosticsAsync = _ => ++calls == 1 ? first.Task : second.Task;
            try
            {
                view.Render(Snapshot(), loc, Now);
                window.Show();
                Choices(view, "SubsystemList")[4].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                view.Render(Snapshot() with { GeneratedAtUtc = Now.AddSeconds(1), ConnectedAdapters = 3 },
                    loc, Now.AddSeconds(1));
                Assert.Equal(2, calls);

                first.SetResult(Report("Up", Now));
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Contains(loc.Text("NetDetailLoading"), Text(view, "NetworkDiagnosticStateText"));
                Assert.DoesNotContain("Aktivní", Text(view, "NetworkAdaptersText"));

                second.SetResult(Report("Down", Now.AddSeconds(1)));
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Contains("Neaktivní", Text(view, "NetworkAdaptersText"));
                Assert.Contains(loc.Text("NetworkActiveAdaptersThisDoesNotVerifyInternetAccess", 3),
                    Text(view, "NetworkCurrentText"));
            }
            finally { window.Close(); }

            static ViewNetworkDiagnostics Report(string status, DateTimeOffset at) => new(
                new("network", at, "available", null), [new(status, 1, 1)], false,
                [new("Gateway", new("ICMP", at, "available", null), 1, 0),
                    new("InternetIp", new("ICMP", at, "available", null), 1, 0),
                    new("DnsResolution", new("DNS", at, "available", null), 1, null)]);
        });

    [Fact]
    public Task Ram_detail_keeps_zero_capacity_valid_and_marks_legacy_or_mismatched_capacity_unknown() =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                window.Show();
                view.Render(Snapshot() with { PhysicalMemory = new(1_073_741_824, 1_073_741_824, Now) }, loc, Now);
                Choices(view, "SubsystemList")[1].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Contains(loc.Text("RamCurrentPercent", "0"), Text(view, "RamCapacityText"));
                Assert.Contains(ByteSizeConverter.Format(1_073_741_824, loc.Culture), Text(view, "RamCapacityText"));
                Assert.Contains(ByteSizeConverter.Format(0, loc.Culture), Text(view, "RamCapacityText"));

                view.Render(Snapshot(), loc, Now);
                Assert.Contains(loc.Text("RamCapacityUnavailable"), Text(view, "RamCapacityText"));
                Assert.Contains(loc.Text("DataTrustUnknown"), Text(view, "RamCapacityText"));

                view.Render(Snapshot() with { PhysicalMemory = new(1_073_741_824, 0, Now.AddTicks(1)) }, loc, Now);
                Assert.Contains(loc.Text("DataTrustUnavailable"), Text(view, "RamCapacityText"));
                var staleAt = Now.AddMinutes(-4);
                var stale = Available with { AtUtc = staleAt };
                view.Render(Snapshot() with
                {
                    Memory = new(staleAt, 95),
                    DataState = new(Available, stale, Available, Available, Available, Available, Available),
                    PhysicalMemory = new(1_073_741_824, 0, staleAt)
                }, loc, Now);
                Assert.Contains(loc.Text("DataTrustStale"), Text(view, "RamCapacityText"));
                var chart = Find<Canvas>(view, "RamHistoryChart");
                Assert.True(chart.IsVisible);
                Assert.True(chart.ActualWidth > 1 && chart.ActualHeight > 1,
                    $"Expected laid out visible RAM chart, width={chart.ActualWidth}, height={chart.ActualHeight}.");
                view.SetRamHistory([
                    new(Now.AddHours(-2), 25), new(Now.AddMinutes(-105), 30), new(Now.AddMinutes(-90), 35),
                    new(Now.AddMinutes(-75), 40), new(Now.AddMinutes(-10), 45), new(Now.AddMinutes(-5), 48), new(Now, 50)
                ], loaded: true);
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(2, chart.Children.OfType<Polyline>().Count());
                Assert.Equal(1, SituationSubsystemView.CountHistoryGaps([
                    new(Now.AddHours(-2), 25), new(Now.AddHours(-1), 30), new(Now.AddMinutes(-40), 40),
                    new(Now.AddMinutes(-20), 45), new(Now, 50)]));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Ram_incidents_use_exact_memory_code_and_preserve_the_existing_evidence_route() =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                string? selected = null;
                var matching = new ViewIncident("0123456789abcdef0123456789abcdef", "Active", "memory_pressure", 75, "High", Now, 1);
                var unrelated = matching with { Id = "1123456789abcdef0123456789abcdef", Code = "disk_capacity" };
                view.IncidentEvidenceRequested = id => selected = id;
                window.Show();
                view.Render(Snapshot() with { Incidents = [matching, unrelated] }, loc, Now);
                Choices(view, "SubsystemList")[1].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                var link = Assert.Single(Find<StackPanel>(view, "RamIncidentLinks").Children.OfType<Button>());
                link.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(matching.Id, selected);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Hardware_area_links_saved_device_problem_to_exact_incident_evidence()
        => StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                const string incidentId = "0123456789abcdef0123456789abcdef";
                string? selected = null;
                view.IncidentEvidenceRequested = id => selected = id;
                window.Show();
                view.Render(Snapshot() with
                {
                    Incidents = [new(incidentId, "Detected", "device_health_problem", 70, "Warning", Now, 1)]
                }, loc, Now);
                Choices(view, "SubsystemList")[6].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

                Assert.Equal(Visibility.Visible, Find<StackPanel>(view, "HardwareContent").Visibility);
                Assert.Contains(loc.Text("OrbitHardwareIncidentsCount", 1), Text(view, "OrbitHardwareIncidentsText"));
                var button = Assert.Single(Find<StackPanel>(view, "OrbitHardwareIncidentLinks").Children.OfType<Button>());
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(incidentId, selected);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Hardware_area_does_not_call_an_empty_or_stale_incident_list_healthy()
        => StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                window.Show();
                view.Render(Snapshot(), loc, Now);
                Choices(view, "SubsystemList")[6].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Contains("Neznamená to potvrzení", Text(view, "OrbitHardwareIncidentsText"));
                Assert.Empty(Find<StackPanel>(view, "OrbitHardwareIncidentLinks").Children);

                view.Render(Snapshot() with { GeneratedAtUtc = Now.AddHours(-1), Incidents =
                    [new("0123456789abcdef0123456789abcdef", "Detected", "device_health_problem", 70, "Warning", Now, 1)] }, loc, Now);
                Assert.Contains("zastaralý", Text(view, "OrbitHardwareIncidentsText"), StringComparison.OrdinalIgnoreCase);
                Assert.Empty(Find<StackPanel>(view, "OrbitHardwareIncidentLinks").Children);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Ram_process_failure_keeps_the_current_memory_reading_and_rejects_future_process_data() =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                window.Show();
                var snapshot = Snapshot() with { Memory = new(Now, 68) };
                view.LoadRamProcessLoadAsync = _ => Task.FromResult<ViewProcessLoad?>(new([], [], 0, 0, 0,
                    Available, new("processes", Now, "unavailable", "access_denied")));
                view.Render(snapshot, loc, Now);
                Choices(view, "SubsystemList")[1].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Contains(loc.Text("RamCurrentPercent", "68"), Text(view, "RamCapacityText"));
                Assert.Contains(loc.Text("DataTrustAccessDenied"), Text(view, "RamTopStateText"));
                Assert.Contains(loc.Text("RamTopUnavailable"), Text(view, "RamTopProcessesText"));

                view.LoadRamProcessLoadAsync = _ => Task.FromResult<ViewProcessLoad?>(new([],
                    [new(101, "Future", null, 1024)], 1, 0, 1, Available,
                    new("processes", Now.AddSeconds(1).AddTicks(1), "available", null)));
                view.Render(snapshot with { GeneratedAtUtc = Now.AddSeconds(1) }, loc, Now.AddSeconds(1));
                Assert.Contains(loc.Text("RamCurrentPercent", "68"), Text(view, "RamCapacityText"));
                Assert.DoesNotContain("Future", Text(view, "RamTopProcessesText"));
                Assert.Contains(loc.Text("DataTrustUnknown"), Text(view, "RamTopStateText"));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Delayed_process_ranking_cannot_replace_a_newer_or_other_area_detail() =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            var first = new TaskCompletionSource<ViewProcessLoad?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource<ViewProcessLoad?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            view.LoadRamProcessLoadAsync = _ => ++calls == 1 ? first.Task : second.Task;
            try
            {
                window.Show();
                view.Render(Snapshot(), loc, Now);
                var list = Choices(view, "SubsystemList");
                list[1].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                list[4].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                view.Render(Snapshot() with { GeneratedAtUtc = Now.AddSeconds(1) }, loc, Now.AddSeconds(1));
                first.SetResult(Load("Old process"));
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(loc.Text("Network"), Text(view, "DetailTitle"));
                Assert.DoesNotContain("Old process", Text(view, "RamTopProcessesText"));

                list[1].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                second.SetResult(Load("Current process"));
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Contains("Current process", Text(view, "RamTopProcessesText"));
            }
            finally { window.Close(); }

            ViewProcessLoad Load(string name) => new([], [new(101, name, null, 1024)], 1, 0, 1,
                Available, Available);
        });

    [Fact]
    public Task Sustained_memory_recommendation_opens_the_existing_read_only_apps_route() =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                var recent = Enumerable.Range(0, 5).Select(index => new ViewMetric(Now.AddMinutes(-4 + index), 95)).ToArray();
                GuidedAction? requested = null;
                view.GuidedActionRequested = action => requested = action;
                window.Show();
                view.Render(Snapshot() with { Memory = new(Now, 95), RecentMemory = recent }, loc, Now);
                Choices(view, "SubsystemList")[1].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Contains(loc.Text("InvestigateMemoryPressure"), Text(view, "RamRecommendationText"));
                var action = Find<Button>(view, "RamRecommendationAction");
                Assert.Equal(Visibility.Visible, action.Visibility);
                action.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(GuidedAction.Apps, requested);
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Keyboard_outline_remains_visible_and_independent_of_map_and_list_selection(bool dark) =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 800, Height = 650, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            OrbitTheme.SetPalette(window, dark);
            try
            {
                view.Render(Snapshot(), loc, Now);
                window.Show();
                window.Activate();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var map = Choices(view, "Map");
                var list = Choices(view, "SubsystemList");
                var selectedMap = map[0];
                var nextMap = map[1];
                var selectedList = list[0];
                var nextList = list[1];
                var card = Assert.IsType<SolidColorBrush>(window.FindResource("CardBrush")).Color;

                Assert.True(selectedMap.Focus());
                AssertChoice(selectedMap, true, true, card);
                Assert.False(selectedList.IsVisible);
                RaisePreviewKey(selectedMap, Key.Right);
                AssertChoice(selectedMap, true, false, card);
                AssertChoice(nextMap, false, true, card);

                Find<ToggleButton>(view, "UseList").IsChecked = true;
                window.UpdateLayout();
                Assert.False(nextMap.IsVisible);
                Assert.Same(nextList, Keyboard.FocusedElement);
                AssertChoice(nextList, false, true, card);
                AssertChoice(selectedList, true, false, card);

                var title = Find<TextBlock>(view, "DetailTitle");
                var broughtIntoView = false;
                title.RequestBringIntoView += (_, _) => broughtIntoView = true;
                RaisePreviewKey(nextList, Key.Enter);
                Assert.Same(title, Keyboard.FocusedElement);
                Assert.True(broughtIntoView);
                AssertChoice(nextList, true, false, card);
                Assert.True(nextMap.IsChecked == true);
                var detail = Find<Border>(view, "Detail");
                window.UpdateLayout();
                var closeLabel = loc.Text("SubsystemCloseDetail");
                var close = Assert.Single(VisualDescendants(detail).OfType<Button>(),
                    button => Equals(button.Content, closeLabel));
                Assert.True(close.Focus());
                AssertChoice(nextList, true, false, card);
                RaisePreviewKey(close, Key.Escape);
                Assert.Equal(Visibility.Collapsed, detail.Visibility);
                Assert.Same(nextList, Keyboard.FocusedElement);
                AssertChoice(nextList, true, true, card);
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData("cs-CZ", false)]
    [InlineData("cs-CZ", true)]
    [InlineData("de", false)]
    [InlineData("de", true)]
    [InlineData("en", false)]
    [InlineData("en", true)]
    public Task Expanded_orbit_center_does_not_cover_any_area_or_action(string language, bool dark) =>
        StaTest.RunAsync(() =>
        {
            using var preferences = new DesktopLocalizationTests.PreferencesFixture();
            var loc = new DesktopLocalization(preferences.Preferences, CultureInfo.GetCultureInfo(language));
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 1268, Height = 874, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.SetPalette(window, dark);
            try
            {
                view.Render(Snapshot(), loc, Now);
                view.SetRecommendationSummary(new(Now, Now, loc.Text("OrbitRecommendationsSummaryCount", 4), 4,
                [
                    new(string.Join(" ", Enumerable.Repeat("Recommendation", 7)), string.Join(" ", Enumerable.Repeat("Evidence details", 12))),
                    new(string.Join(" ", Enumerable.Repeat("Recommendation", 7)), string.Join(" ", Enumerable.Repeat("Evidence details", 12)))
                ]));
                window.Show();
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var center = Find<Border>(view, "Center");
                var map = Find<Grid>(view, "Map");
                var guided = Find<Button>(view, "OrbitGuidedRecommendationsAction");
                var choices = Choices(view, "Map");
                foreach (var width in new[] { 1268, 760 })
                {
                    view.Width = width;
                    window.UpdateLayout();
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Equal(Visibility.Visible, map.Visibility);
                    Assert.True(center.ActualHeight > 160);
                    Assert.All(choices, choice =>
                    {
                        Assert.True(choice.IsVisible);
                        Assert.False(Bounds(choice, view).IntersectsWith(Bounds(center, view)),
                            $"{language}/{dark}/{width}: {choice.Content} overlaps center.");
                        Assert.False(Bounds(choice, view).IntersectsWith(Bounds(guided, view)));
                    });
                    Assert.False(Bounds(center, view).IntersectsWith(Bounds(guided, view)));
                }
                var button = Find<Button>(view, "OrbitCenterRecommendationsAction");
                Assert.True(button.Focus());
                Find<ToggleButton>(view, "UseList").IsChecked = true;
                window.UpdateLayout();
                Assert.Equal(Visibility.Collapsed, map.Visibility);
                Assert.True(button.IsVisible);
                Assert.Same(button, Keyboard.FocusedElement);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Compact_orbit_map_reserves_a_readable_center_cell_without_covering_areas() =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 1268, Height = 874, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                view.Render(Snapshot(), loc, Now);
                window.Show();
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

                var map = Find<Grid>(view, "Map");
                var listToggle = Find<ToggleButton>(view, "UseList");
                var center = Find<Border>(view, "Center");
                var guidedRecommendations = Find<Button>(view, "OrbitGuidedRecommendationsAction");
                var mapChoices = Choices(view, "Map");
                Assert.Equal(Visibility.Visible, map.Visibility);
                Assert.Equal(Visibility.Visible, mapChoices[0].Visibility);
                Assert.True(guidedRecommendations.IsVisible);
                AssertEightIdentities(mapChoices, Choices(view, "SubsystemList"));
                Assert.All(mapChoices, choice =>
                {
                    var choiceBounds = Bounds(choice, view);
                    var centerBounds = Bounds(center, view);
                    Assert.True(choice.IsVisible);
                    Assert.False(string.IsNullOrWhiteSpace(System.Windows.Automation.AutomationProperties.GetName(choice)));
                    Assert.False(choiceBounds.IntersectsWith(centerBounds),
                        $"Orbit area {System.Windows.Automation.AutomationProperties.GetAutomationId(choice)} bounds {choiceBounds} overlap center {centerBounds}.");
                    Assert.False(choiceBounds.IntersectsWith(Bounds(guidedRecommendations, view)),
                        $"Orbit area {System.Windows.Automation.AutomationProperties.GetAutomationId(choice)} overlaps the guided-recommendations action.");
                });
                Assert.True(center.ActualWidth >= 300, $"Center width was only {center.ActualWidth:0}px.");
                Assert.True(Find<TextBlock>(view, "CenterAgent").ActualWidth >= 280);
                Assert.True(Find<TextBlock>(view, "CenterCollection").ActualWidth >= 280);

                // The responsive layout is automatic at the exact map-fit
                // boundaries, and preserves keyboard focus when it switches.
                // Explicit UserControl dimensions keep the assertions in DIPs
                // instead of depending on the test runner's window chrome.
                Assert.True(mapChoices[0].Focus());
                view.Width = 759;
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.True(view.ActualWidth < 760, $"Test view did not reach compact-width boundary: {view.ActualWidth:0} DIP.");
                Assert.Equal(Visibility.Collapsed, map.Visibility);
                Assert.Equal(Visibility.Visible, Find<TextBlock>(view, "ListHeading").Visibility);
                AssertEightIdentities(mapChoices, Choices(view, "SubsystemList"));
                Assert.Equal(Visibility.Collapsed, listToggle.Visibility);
                Assert.DoesNotContain(mapChoices, choice => choice.IsVisible);
                Assert.True(Choices(view, "SubsystemList").All(choice => choice.IsVisible));
                Assert.Same(Choices(view, "SubsystemList")[0], Keyboard.FocusedElement);

                view.Width = 760;
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.True(view.ActualWidth >= 760, $"Test view did not reach map-width boundary: {view.ActualWidth:0} DIP.");
                Assert.Equal(Visibility.Visible, map.Visibility);
                Assert.Equal(Visibility.Collapsed, Find<TextBlock>(view, "ListHeading").Visibility);
                Assert.All(mapChoices, choice => Assert.True(choice.IsVisible));
                Assert.Same(mapChoices[0], Keyboard.FocusedElement);
                Assert.All(mapChoices, choice => Assert.False(Bounds(choice, view).IntersectsWith(Bounds(center, view)),
                    $"Orbit area {System.Windows.Automation.AutomationProperties.GetAutomationId(choice)} overlaps the center at the 760-DIP map boundary."));

                Assert.True(mapChoices[0].Focus());
                window.Height = 449;
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.True(window.ActualHeight < 450, $"Test window did not reach short-viewport boundary: {window.ActualHeight:0} DIP.");
                Assert.Equal(Visibility.Collapsed, map.Visibility);
                Assert.Equal(Visibility.Visible, Find<TextBlock>(view, "ListHeading").Visibility);
                Assert.Same(Choices(view, "SubsystemList")[0], Keyboard.FocusedElement);

                window.Height = 874;
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.True(window.ActualHeight >= 450);
                Assert.Equal(Visibility.Visible, map.Visibility);
                Assert.Equal(Visibility.Visible, mapChoices[0].Visibility);
                Assert.Same(mapChoices[0], Keyboard.FocusedElement);

                view.Width = 1268;
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.True(mapChoices[0].Focus());
                listToggle.IsChecked = true;
                window.UpdateLayout();
                Assert.Equal(Visibility.Collapsed, map.Visibility);
                Assert.Equal(Visibility.Visible, Choices(view, "SubsystemList")[0].Visibility);
                Assert.Same(Choices(view, "SubsystemList")[0], Keyboard.FocusedElement);
                Assert.True(center.ActualWidth >= 900, $"List center did not use the available width: {center.ActualWidth:0}px.");
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData("cs-CZ", false)]
    [InlineData("cs-CZ", true)]
    [InlineData("en", false)]
    [InlineData("en", true)]
    [InlineData("de", false)]
    [InlineData("de", true)]
    public Task Shared_detail_keeps_selection_and_publishes_controls_in_both_layouts(string language, bool dark) =>
        StaTest.RunAsync(() =>
        {
            using var preferences = new DesktopLocalizationTests.PreferencesFixture();
            var loc = new DesktopLocalization(preferences.Preferences, CultureInfo.GetCultureInfo(language));
            var view = new SituationSubsystemView();
            var viewport = new ScrollViewer
            {
                Content = view,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Height = 520
            };
            var window = new Window { Content = viewport, Width = 1000, Height = 650, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.SetPalette(window, dark);
            try
            {
                view.Render(Snapshot(), loc, Now);
                view.Width = 1600;
                window.Show();
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.True(viewport.ViewportHeight > 450);
                Assert.Equal(1600, view.ActualWidth, 0);
                var detail = Find<Border>(view, "Detail");
                Assert.Equal(Visibility.Collapsed, detail.Visibility);
                var map = Choices(view, "Map");
                var list = Choices(view, "SubsystemList");
                Assert.True(view.ActualWidth >= 1520,
                    $"Test view did not reach the side-by-side threshold: {view.ActualWidth:0} DIP.");
                Assert.All(map, choice => Assert.True(choice.IsVisible));
                AssertEightIdentities(map, list);
                string[] labels = ["CPU", "RAM", "GPU", loc.Text("OrbitAreaDisksAndStorage"), loc.Text("Network"),
                    loc.Text("ProcessesAndServices"), loc.Text("OrbitAreaHardwareAndDevices"), loc.Text("OrbitAreaSecurityAndSystem")];
                Assert.Equal(labels, map.Select(System.Windows.Automation.AutomationProperties.GetName));
                Assert.Equal(labels, list.Select(System.Windows.Automation.AutomationProperties.GetName));
                var peer = new WindowAutomationPeer(window);
                Assert.Contains(Descendants(peer), item => item.GetAutomationControlType() == AutomationControlType.RadioButton &&
                    item.GetAutomationId() == "MapMemory" && item.GetName() == "RAM");

                var memoryMap = map[1];
                var memoryList = list[1];
                var cpuList = list[0];
                var memoryPeer = new RadioButtonAutomationPeer(memoryMap);
                Assert.IsAssignableFrom<ISelectionItemProvider>(memoryPeer.GetPattern(PatternInterface.SelectionItem)).Select();
                Assert.True(memoryList.IsChecked == true);
                Assert.Equal("RAM", Text(view, "DetailTitle"));
                Assert.Contains("0 %", Text(view, "DetailValue"));
                Assert.Equal(1, Grid.GetColumn(detail));
                Assert.Equal(0, Grid.GetRow(detail));
                Assert.True(Find<Border>(view, "Center").ActualWidth >= 280,
                    $"Wide map center collapsed to {Find<Border>(view, "Center").ActualWidth:0}px with side-by-side details.");

                view.Width = 800;
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(800, view.ActualWidth, 0);
                Assert.Equal(0, Grid.GetColumn(detail));
                Assert.Equal(1, Grid.GetRow(detail));
                Assert.True(Find<Border>(view, "Center").ActualWidth >= 280,
                    $"Compact map center collapsed to {Find<Border>(view, "Center").ActualWidth:0}px after opening details.");

                view.Width = 500;
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(500, view.ActualWidth, 0);
                Assert.Same(detail, Find<Border>(view, "Detail"));
                Assert.Equal(0, Grid.GetColumn(detail));
                Assert.Equal(1, Grid.GetRow(detail));
                Assert.Equal(2, Find<UniformGrid>(view, "SubsystemList").Columns);
                Assert.All(map, choice => Assert.False(choice.IsVisible));
                Assert.All(list, choice => Assert.True(choice.IsVisible));
                view.Render(null, loc, Now);
                Assert.True(memoryMap.IsChecked == true && memoryList.IsChecked == true);
                Assert.Equal(loc.Text("DataTrustUnknown"), Text(view, "DetailStatus"));
                Assert.Equal(loc.Text("SubsystemNoCurrentValue"), Text(view, "DetailValue"));
                view.Render(Snapshot(), loc, Now);
                cpuList.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.True(map[0].IsChecked == true);
                Assert.Equal("CPU", Text(view, "DetailTitle"));
                var toggle = Find<ToggleButton>(view, "ShowDetail");
                toggle.IsChecked = false;
                Assert.Equal(Visibility.Collapsed, detail.Visibility);
                toggle.IsChecked = true;
                Assert.Equal(Visibility.Visible, detail.Visibility);
                Assert.Equal("CPU", Text(view, "DetailTitle"));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Source_status_controls_values_empty_lists_and_provenance() => StaTest.RunAsync(() =>
    {
        var loc = TestLocalization.CzechStandard();
        var view = new SituationSubsystemView();
        var snapshot = Snapshot();
        var data = snapshot.DataState!;
        var missing = loc.Text("SubsystemNoCurrentValue");
        var valueName = "DetailValue";
        var statusName = "DetailStatus";

        view.Render(snapshot with { DataState = null }, loc, Now);
        Assert.Equal(loc.Text("DataTrustUnknown"), Text(view, statusName));
        Assert.Equal(missing, Text(view, valueName));
        view.Render(snapshot, loc, Now);
        Assert.Contains("0 %", Text(view, valueName));
        view.Render(snapshot with { Cpu = new(Now.AddSeconds(-1), 98) }, loc, Now);
        Assert.Equal(missing, Text(view, valueName));
        Assert.Contains(loc.Text("DataTrustInvalid"), Text(view, statusName));

        var denied = new ViewDataState("cpu-memory", Now.AddMinutes(-4), "unavailable", "access_denied");
        view.Render(snapshot with { DataState = data with { Cpu = denied } }, loc, Now);
        Assert.Contains(loc.Text("DataTrustAccessDenied"), Text(view, statusName));
        Assert.Contains("cpu-memory", Text(view, statusName));
        Assert.Equal(missing, Text(view, valueName));
        view.Render(snapshot with { DataState = data with { Cpu = Available with { AtUtc = Now.AddMinutes(-4) } } }, loc, Now);
        Assert.Contains(loc.Text("DataTrustStale"), Text(view, statusName));
        Assert.Equal(missing, Text(view, valueName));
        view.Render(snapshot with { DataState = data with { Cpu = Available with { AtUtc = Now.AddSeconds(1) } } }, loc, Now);
        Assert.Contains(loc.Text("DataTrustUnknown"), Text(view, statusName));
        Assert.Equal(missing, Text(view, valueName));

        var list = Choices(view, "SubsystemList");
        list[3].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        view.Render(snapshot, loc, Now);
        Assert.Equal(loc.Text("DataTrustEmpty"), Text(view, valueName));
        var partial = Available with { Status = "partial", Reason = "incomplete_sample" };
        view.Render(snapshot with { DataState = data with { Disks = partial } }, loc, Now);
        Assert.Contains(loc.Text("DataTrustPartial"), Text(view, statusName));
        Assert.Equal(missing, Text(view, valueName));
        view.Render(snapshot with { DataState = data with { Disks = partial }, Disks = [new("C:", 0, 1024, Now)] }, loc, Now);
        Assert.Contains(loc.Text("SubsystemExcerpt"), Text(view, valueName));
        Assert.Contains("C:", Text(view, valueName));
        Assert.Contains("0 B", Text(view, valueName));
        Assert.Contains("1 KiB", Text(view, valueName));
        list[4].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal(loc.Text("NetworkActiveAdaptersThisDoesNotVerifyInternetAccess", 0), Text(view, "NetworkCurrentText"));
        list[5].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Contains(loc.Text("DataTrustEmpty"), Text(view, valueName));
        Assert.Contains(loc.Text("WinInventoryProcesses"), Text(view, statusName));
        Assert.Contains(loc.Text("WinToolServices"), Text(view, statusName));
        view.Render(snapshot with { DataState = data with { Processes = denied } }, loc, Now);
        Assert.Contains(loc.Text("DataTrustAccessDenied"), Text(view, statusName));
        Assert.Contains(loc.Text("SubsystemNoCurrentValue"), Text(view, valueName));
    });

    [Theory]
    [InlineData(900d, "cs-CZ")]
    [InlineData(420d, "en")]
    [InlineData(420d, "de")]
    public Task Disk_detail_reuses_capacity_history_health_incidents_recommendations_and_safe_routes(double width, string language) =>
        StaTest.RunAsync(() =>
        {
            using var preferences = new DesktopLocalizationTests.PreferencesFixture();
            var loc = new DesktopLocalization(preferences.Preferences, CultureInfo.GetCultureInfo(language));
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = width, Height = 820, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                window.Show();
                var from = Now.AddHours(-24);
                var readValues = Enumerable.Repeat<double?>(1_048_576, 96).ToArray();
                readValues[20] = readValues[21] = null;
                var writeValues = Enumerable.Repeat<double?>(524_288, 96).ToArray();
                var readState = new ViewDataState("disk_history", Now.AddMinutes(-1), "partial", "incomplete_sample");
                var writeState = new ViewDataState("disk_history", Now.AddMinutes(-1), "available", null);
                var history = new ViewDiskHistory(from, Now, 15,
                [
                    new("read", "B/s", "disk_history", "partial", "incomplete_sample", readValues,
                        new(Now.AddMinutes(-1), 1_048_576), readState) { LatestValidSampleAtUtc = Now.AddMinutes(-15) },
                    new("write", "B/s", "disk_history", "available", null, writeValues,
                        new(Now.AddMinutes(-1), 524_288), writeState) { LatestValidSampleAtUtc = Now.AddMinutes(-15) }
                ]);
                view.LoadDiskHistoryAsync = () => Task.FromResult<ViewDiskHistory?>(history);
                var evidenceId = "disk-capacity-c";
                string? openedIncident = null;
                var openedStorage = false;
                var openedMaintenance = false;
                view.IncidentEvidenceRequested = id => openedIncident = id;
                view.GuidedActionRequested = action => openedStorage = action == GuidedAction.Storage;
                view.DiskMaintenanceRequested = () => openedMaintenance = true;
                var snapshot = Snapshot() with
                {
                    Disks =
                    [
                        new("C:\\", 50L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024, Now) { IsLowSpace = true },
                        new("D:\\", 80L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024, Now)
                    ],
                    DiskHealth = [new("PhysicalDrive0", "FailurePredicted", "smart_failure_predicted"), new("PhysicalDrive1", "NoFailurePredicted", null)],
                    DiskHealthState = new("smart", Now, "partial", "incomplete_sample"),
                    Incidents =
                    [
                        new(evidenceId, "Active", "disk_capacity:C:", 90, "High", Now, 1),
                        new("wrong-volume", "Active", "disk_capacity:E:", 90, "High", Now, 1)
                    ],
                    DataState = Snapshot().DataState! with { Disks = new("filesystem", Now, "available", null) }
                };
                view.Render(snapshot, loc, Now);
                window.UpdateLayout();
                Choices(view, "SubsystemList")[3].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

                Assert.Equal(Visibility.Visible, Find<StackPanel>(view, "DiskContent").Visibility);
                Assert.Contains(loc.Text("OrbitDiskCapacityVolume", "C:\\", ByteSizeConverter.Format(50L * 1024 * 1024 * 1024, loc.Culture),
                    ByteSizeConverter.Format(100L * 1024 * 1024 * 1024, loc.Culture), "50"), Text(view, "DiskCapacityText"));
                Assert.Contains(loc.Text("DataTrustMeta", "filesystem", Now.ToLocalTime().ToString("G", loc.Culture)),
                    Text(view, "DiskCapacityText"));
                Assert.Equal(loc.Text("OrbitDiskHistoryHostScope"), Text(view, "OrbitDiskHistoryScopeText"));
                Assert.Contains(loc.Text("DiskHistoryRead"), Text(view, "OrbitDiskHistoryText"));
                Assert.Contains(loc.Text("DiskHistoryWrite"), Text(view, "OrbitDiskHistoryText"));
                Assert.DoesNotContain("C:\\", Text(view, "OrbitDiskHistoryText"));
                Assert.Equal(3, Find<Canvas>(view, "OrbitDiskHistoryChart").Children.OfType<Polyline>().Count());
                Assert.Contains(loc.Text("OrbitDiskHealthNoKnownPredictions"), Text(view, "OrbitDiskHealthText"));
                Assert.Contains(loc.Text("OrbitDiskHealthNotPerVolume"), Text(view, "OrbitDiskHealthText"));
                Assert.DoesNotContain("PhysicalDrive0", Text(view, "OrbitDiskHealthText"));
                var incidentLinks = Find<StackPanel>(view, "OrbitDiskIncidentLinks").Children.OfType<Button>().ToArray();
                Assert.Single(incidentLinks);
                incidentLinks[0].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(evidenceId, openedIncident);
                Assert.Equal(loc.Text("OrbitDiskRecommendationsCount", 1), Text(view, "OrbitDiskRecommendationsText"));
                var recommendation = Find<StackPanel>(view, "OrbitDiskRecommendationLinks").Children.OfType<StackPanel>().Single();
                var storageAction = recommendation.Children.OfType<Button>().Single();
                storageAction.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.True(openedStorage);
                var maintenance = Find<Button>(view, "OrbitDiskMaintenanceAction");
                Assert.Equal(loc.Text("OrbitDiskMaintenanceHint"), Text(view, "OrbitDiskMaintenanceHint"));
                maintenance.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.True(openedMaintenance);
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public Task Disk_failure_warning_shows_fresh_device_evidence_and_links_incident_without_volume_mapping(string language) =>
        StaTest.RunAsync(() =>
        {
            using var preferences = new DesktopLocalizationTests.PreferencesFixture();
            var loc = new DesktopLocalization(preferences.Preferences, CultureInfo.GetCultureInfo(language));
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 900, Height = 760, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            try
            {
                window.Show();
                const string incidentId = "disk-failure-physical-0";
                var failure = new ViewDiskHealth("PhysicalDrive0", "FailurePredicted", "smart_failure_predicted")
                { ObservedAtUtc = Now };
                var noFailure = new ViewDiskHealth("PhysicalDrive1", "NoFailurePredicted", null)
                { ObservedAtUtc = Now };
                var snapshot = Snapshot() with
                {
                    DiskHealth = [failure, noFailure],
                    DiskHealthState = new("disk.health", Now, "available", null),
                    Incidents = [new ViewIncident(incidentId, "Detected", "disk_failure_predicted", 100,
                        "Warning", Now, 1) { AffectedDisk = "PhysicalDrive0" }]
                };
                string? openedIncident = null;
                view.IncidentEvidenceRequested = id => openedIncident = id;
                view.Render(snapshot, loc, Now);
                Choices(view, "SubsystemList")[3].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

                var healthText = Text(view, "OrbitDiskHealthText");
                Assert.Contains(loc.Text("DataTrustAvailable"), healthText);
                Assert.Contains(loc.Text("OrbitDiskHealthFailure", "PhysicalDrive0", Now.ToLocalTime().ToString("G", loc.Culture)), healthText);
                Assert.Contains(loc.Text("OrbitDiskHealthNoPrediction", 1), healthText);
                Assert.Contains(loc.Text("OrbitDiskHealthNextStep"), healthText);
                Assert.Contains(loc.Text("OrbitDiskHealthScope"), healthText);
                Assert.DoesNotContain("C:\\", healthText);
                var links = Find<StackPanel>(view, "OrbitDiskIncidentLinks").Children.OfType<Button>().ToArray();
                var link = Assert.Single(links);
                Assert.Contains(loc.Text("OrbitDiskFailureIncidentEvidence", "PhysicalDrive0",
                    Now.ToLocalTime().ToString("G", loc.Culture), TechnicalText.Format("Warning", loc.Culture)),
                    Assert.IsType<string>(link.Content));
                link.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(incidentId, openedIncident);

                view.Render(snapshot with { DiskHealthState = new("disk.health", Now, "partial", "incomplete_sample") }, loc, Now);
                healthText = Text(view, "OrbitDiskHealthText");
                Assert.Contains(loc.Text("DataTrustPartial"), healthText);
                Assert.Contains(loc.Text("OrbitDiskHealthFailure", "PhysicalDrive0", Now.ToLocalTime().ToString("G", loc.Culture)), healthText);
                Assert.Contains(loc.Text("OrbitDiskHealthNoPrediction", 1), healthText);
                Assert.DoesNotContain("C:\\", healthText);

                var stale = Now.AddMinutes(-10);
                view.Render(snapshot with
                {
                    DiskHealthState = new("disk.health", stale, "available", null),
                    DiskHealth = [failure with { ObservedAtUtc = stale }]
                }, loc, Now);
                healthText = Text(view, "OrbitDiskHealthText");
                Assert.Contains(loc.Text("DataTrustStale"), healthText);
                Assert.DoesNotContain("PhysicalDrive0", healthText);
                Assert.DoesNotContain(loc.Text("OrbitDiskHealthFailure", "PhysicalDrive0", stale.ToLocalTime().ToString("G", loc.Culture)), healthText);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Disk_detail_keeps_partial_empty_stale_and_unavailable_capacity_distinct() => StaTest.RunAsync(() =>
    {
        var loc = TestLocalization.CzechStandard();
        var view = new SituationSubsystemView();
        var window = new Window { Content = view, Width = 500, Height = 820, ShowInTaskbar = false };
        loc.Apply(window);
        OrbitTheme.ApplyToDialog(window, null);
        try
        {
            window.Show();
            var available = new ViewDisk("C:\\", 5, 10, Now);
            var partial = new ViewDataState("filesystem", Now, "partial", "incomplete_sample");
            var state = Snapshot().DataState!;
            view.Render(Snapshot() with { Disks = [available], DataState = state with { Disks = partial } }, loc, Now);
            Choices(view, "SubsystemList")[3].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Contains(loc.Text("DataTrustPartial"), Text(view, "DiskCapacityText"));
            Assert.Contains("C:\\", Text(view, "DiskCapacityText"));

            var staleAt = Now.AddMinutes(-4);
            view.Render(Snapshot() with { Disks = [available with { AtUtc = staleAt }],
                DataState = state with { Disks = new("filesystem", staleAt, "available", null) } }, loc, Now);
            Assert.Contains(loc.Text("DataTrustStale"), Text(view, "DiskCapacityText"));
            Assert.DoesNotContain("C:\\", Text(view, "DiskCapacityText"));

            view.Render(Snapshot() with { Disks = [available],
                DataState = state with { Disks = new("filesystem", Now, "unavailable", "access_denied") } }, loc, Now);
            Assert.Contains(loc.Text("DataTrustAccessDenied"), Text(view, "DiskCapacityText"));
            Assert.DoesNotContain("C:\\", Text(view, "DiskCapacityText"));

            view.Render(Snapshot() with { Disks = [available], DataState = null }, loc, Now);
            Assert.Contains(loc.Text("DataTrustUnknown"), Text(view, "DiskCapacityText"));
            Assert.DoesNotContain("C:\\", Text(view, "DiskCapacityText"));

            view.Render(Snapshot() with { Disks = [], DataState = state with { Disks = new("filesystem", Now, "available", null) } }, loc, Now);
            Assert.Contains(loc.Text("DataTrustEmpty"), Text(view, "DiskCapacityText"));
            Assert.DoesNotContain("C:\\", Text(view, "DiskCapacityText"));

            view.Render(Snapshot() with { Disks = [available with { AtUtc = Now.AddTicks(1) }],
                DataState = state with { Disks = new("filesystem", Now, "available", null) } }, loc, Now);
            Assert.Contains(loc.Text("DataTrustInvalid"), Text(view, "DiskCapacityText"));
            Assert.DoesNotContain("C:\\", Text(view, "DiskCapacityText"));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Disk_space_recommendation_opens_a_targeted_preview_only_in_developer_mode() => StaTest.RunAsync(() =>
    {
        var loc = TestLocalization.CzechStandard();
        var view = new SituationSubsystemView { CanOpenDiskCleanup = true };
        string? cleanupTarget = null;
        var genericMaintenanceOpened = false;
        view.DiskCleanupRequested = drive =>
        {
            cleanupTarget = drive;
            return Task.CompletedTask;
        };
        view.DiskMaintenanceRequested = () => genericMaintenanceOpened = true;
        var disk = new ViewDisk("C:\\", 5L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024, Now) { IsLowSpace = true };
        var snapshot = Snapshot() with
        {
            Disks = [disk],
            DataState = Snapshot().DataState! with { Disks = new("filesystem", Now, "available", null) }
        };
        var window = new Window { Content = view, Width = 900, Height = 820, ShowInTaskbar = false };
        loc.Apply(window);
        OrbitTheme.ApplyToDialog(window, null);
        try
        {
            window.Show();
            view.Render(snapshot, loc, Now);
            Choices(view, "SubsystemList")[3].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

            var recommendation = Find<StackPanel>(view, "OrbitDiskRecommendationLinks").Children.OfType<StackPanel>().Single();
            var targetButton = recommendation.Children.OfType<Button>().Single(button =>
                Equals(button.Content, loc.Text("OrbitDiskMaintenancePreviewForVolume", "C:")));
            targetButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal("C:\\", cleanupTarget);
            Assert.False(genericMaintenanceOpened);

            Find<Button>(view, "OrbitDiskMaintenanceAction").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.True(genericMaintenanceOpened);

            view.CanOpenDiskCleanup = false;
            recommendation = Find<StackPanel>(view, "OrbitDiskRecommendationLinks").Children.OfType<StackPanel>().Single();
            Assert.DoesNotContain(recommendation.Children.OfType<Button>(), button =>
                Equals(button.Content, loc.Text("OrbitDiskMaintenancePreviewForVolume", "C:")));
            Assert.Contains(recommendation.Children.OfType<TextBlock>(), text =>
                text.Text == loc.Text("OrbitDiskCleanupDeveloperRequired"));
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("C:", "C:")]
    [InlineData("C:\\", "C:")]
    public void Cleanup_volume_target_normalizes_root_separator_without_changing_volume(string reported, string expected)
    {
        Assert.Equal(expected, MaintenanceWindow.NormalizeDriveTarget(reported));
    }

    [Fact]
    public Task Delayed_disk_history_does_not_replace_a_new_area_detail() => StaTest.RunAsync(() =>
    {
        var loc = TestLocalization.CzechStandard();
        var view = new SituationSubsystemView();
        var window = new Window { Content = view, Width = 900, Height = 820, ShowInTaskbar = false };
        loc.Apply(window);
        OrbitTheme.ApplyToDialog(window, null);
        try
        {
            window.Show();
            var pending = new TaskCompletionSource<ViewDiskHistory?>(TaskCreationOptions.RunContinuationsAsynchronously);
            view.LoadDiskHistoryAsync = () => pending.Task;
            view.LoadNetworkDiagnosticsAsync = _ => Task.FromResult<ViewNetworkDiagnostics?>(null);
            view.Render(Snapshot(), loc, Now);
            Choices(view, "SubsystemList")[3].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Contains(loc.Text("DiskHistoryLoading"), Text(view, "OrbitDiskHistoryText"));
            Choices(view, "SubsystemList")[4].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            pending.SetResult(null);
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal(Visibility.Visible, Find<StackPanel>(view, "NetworkContent").Visibility);
            Assert.Equal(Visibility.Collapsed, Find<StackPanel>(view, "DiskContent").Visibility);
            Assert.Equal(loc.Text("NetworkActiveAdaptersThisDoesNotVerifyInternetAccess", 0), Text(view, "NetworkCurrentText"));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Disk_history_validates_window_against_response_time_and_accepts_empty_legal_window() => StaTest.RunAsync(() =>
    {
        var loc = TestLocalization.CzechStandard();
        var view = new SituationSubsystemView();
        var window = new Window { Content = view, Width = 900, Height = 820, ShowInTaskbar = false };
        loc.Apply(window);
        OrbitTheme.ApplyToDialog(window, null);
        try
        {
            window.Show();
            var legalThrough = DateTimeOffset.UtcNow;
            var staleOverviewTime = legalThrough.AddMinutes(-1);
            var legalFrom = legalThrough.AddHours(-24);
            view.LoadDiskHistoryAsync = () => Task.FromResult<ViewDiskHistory?>(new(
                legalFrom, legalThrough, 15,
                [
                    new("read", "B/s", "disk_history", "available", null, Enumerable.Repeat<double?>(null, 96).ToArray(),
                        null, new("disk_history", legalThrough, "available", null)),
                    new("write", "B/s", "disk_history", "available", null, Enumerable.Repeat<double?>(null, 96).ToArray(),
                        null, new("disk_history", legalThrough, "available", null))
                ]));
            view.Render(Snapshot(), loc, staleOverviewTime);
            Choices(view, "SubsystemList")[3].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            window.UpdateLayout();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Contains(loc.Text("DiskHistoryWindowEmpty", legalFrom.ToLocalTime(),
                legalThrough.ToLocalTime()), Text(view, "OrbitDiskHistoryText"));
            Assert.DoesNotContain(loc.Text("OrbitDiskHistoryUnavailable"), Text(view, "OrbitDiskHistoryText"));

            var detail = Find<Border>(view, "Detail");
            var close = Assert.Single(VisualDescendants(detail).OfType<Button>(),
                button => Equals(button.Content, loc.Text("SubsystemCloseDetail")));
            close.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var futureThrough = DateTimeOffset.UtcNow.AddHours(1);
            view.LoadDiskHistoryAsync = () => Task.FromResult<ViewDiskHistory?>(new(
                futureThrough.AddHours(-24), futureThrough, 15,
                [
                    new("read", "B/s", "disk_history", "available", null, Enumerable.Repeat<double?>(null, 96).ToArray(),
                        null, new("disk_history", futureThrough, "available", null)),
                    new("write", "B/s", "disk_history", "available", null, Enumerable.Repeat<double?>(null, 96).ToArray(),
                        null, new("disk_history", futureThrough, "available", null))
                ]));
            Choices(view, "SubsystemList")[3].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Contains(loc.Text("OrbitDiskHistoryUnavailable"), Text(view, "OrbitDiskHistoryText"));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Short_viewport_uses_all_eight_list_choices_and_preserves_the_open_detail() => StaTest.RunAsync(() =>
    {
        var loc = TestLocalization.CzechStandard();
        var view = new SituationSubsystemView();
        var viewport = new ScrollViewer { Content = view, Height = 565 };
        var window = new Window { Content = viewport, Width = 900, Height = 650, ShowInTaskbar = false };
        loc.Apply(window);
        OrbitTheme.SetPalette(window, false);
        try
        {
            view.Render(Snapshot(), loc, Now);
            window.Show();
            window.Activate();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var map = Choices(view, "Map");
            var list = Choices(view, "SubsystemList");
            var detail = Find<Border>(view, "Detail");
            AssertEightIdentities(map, list);
            Assert.All(map, choice => Assert.True(choice.IsVisible));
            Assert.True(map[7].Focus());
            RaisePreviewKey(map[7], Key.Space);
            var title = Find<TextBlock>(view, "DetailTitle");
            Assert.Same(title, Keyboard.FocusedElement);
            Assert.Equal(0, Grid.GetColumn(detail));
            Assert.Equal(1, Grid.GetRow(detail));

            viewport.Height = 300;
            window.UpdateLayout();
            Assert.All(map, choice => Assert.False(choice.IsVisible));
            Assert.All(list, choice => Assert.True(choice.IsVisible));
            Assert.Same(detail, Find<Border>(view, "Detail"));
            Assert.Equal(Visibility.Visible, detail.Visibility);
            Assert.Equal(0, Grid.GetColumn(detail));
            Assert.Equal(1, Grid.GetRow(detail));
            Assert.True(list[7].IsChecked == true);
            Assert.Equal(loc.Text("OrbitAreaSecurityAndSystem"), Text(view, "DetailTitle"));
            Assert.Same(title, Keyboard.FocusedElement);
            view.Render(Snapshot(), loc, Now);
            Assert.Same(title, Keyboard.FocusedElement);

            RaisePreviewKey(title, Key.Escape);
            Assert.Equal(Visibility.Collapsed, detail.Visibility);
            Assert.Same(list[7], Keyboard.FocusedElement);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Unsupported_areas_and_stale_summary_remain_explicitly_unknown() => StaTest.RunAsync(() =>
    {
        var loc = TestLocalization.CzechStandard();
        var view = new SituationSubsystemView();
        var snapshot = Snapshot();
        view.Render(snapshot, loc, Now);
        Assert.Contains(loc.Text("DataTrustUnknown"), Text(view, "CenterAgent"));
        Assert.Contains(loc.Text("DataTrustPartial"), Text(view, "CenterCollection"));
        Assert.DoesNotContain("0", Text(view, "CenterCollection"));

        var list = Choices(view, "SubsystemList");
        list[2].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Contains(loc.Text("DataTrustUnavailable"), Text(view, "GpuEngineStatusText"));
        Assert.Contains(loc.Text("DataTrustWaiting"), Text(view, "GpuEngineStatusText"));
        Assert.Equal(loc.Text("OrbitGpuEngineNoRows"), Text(view, "GpuEngineRowsText"));

        list[6].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal(loc.Text("DataTrustUnknown"), Text(view, "DetailStatus"));
        Assert.Equal(loc.Text("SubsystemNoCurrentValue"), Text(view, "DetailValue"));

        list[7].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal(loc.Text("OrbitSecurityScope"), Text(view, "DetailStatus"));
        Assert.Contains(loc.Text("DefenderStatusUnavailable"), Text(view, "OrbitSecurityDefenderStatusText"));
        Assert.Contains(loc.Text("FirewallStatusUnavailable"), Text(view, "OrbitSecurityFirewallStatusText"));
        Assert.Equal(loc.Text("FirewallProfilesUnavailable"), Text(view, "OrbitSecurityFirewallProfilesText"));

        view.Render(snapshot with { GeneratedAtUtc = Now.AddMinutes(-4) }, loc, Now);
        Assert.Contains(loc.Text("DataTrustUnknown"), Text(view, "CenterCollection"));
    });

    [Fact]
    public Task Collection_summary_requires_a_usable_value_with_matching_provenance() => StaTest.RunAsync(() =>
    {
        var loc = TestLocalization.CzechStandard();
        var view = new SituationSubsystemView();
        var unknown = new ViewDataState("collector", null, "unknown", "missing_sample");
        var snapshot = Snapshot() with
        {
            DataState = new(Available, unknown, unknown, unknown, unknown, unknown, unknown)
        };
        var cpu = Choices(view, "SubsystemList")[0];

        view.Render(snapshot with { Cpu = new(Now, 101) }, loc, Now);
        Assert.Contains(loc.Text("DataTrustUnknown"), Text(view, "CenterCollection"));
        Assert.Equal(loc.Text("DataTrustUnavailable"), cpu.Tag);
        view.Render(snapshot with { Cpu = new(Now.AddSeconds(-1), 0) }, loc, Now);
        Assert.Contains(loc.Text("DataTrustUnknown"), Text(view, "CenterCollection"));
        Assert.Equal(loc.Text("DataTrustUnavailable"), cpu.Tag);
        view.Render(snapshot, loc, Now);
        Assert.Contains(loc.Text("DataTrustPartial"), Text(view, "CenterCollection"));
        Assert.Equal(loc.Text("DataTrustAvailable"), cpu.Tag);
    });

    private static RadioButton[] Choices(SituationSubsystemView view, string panel) =>
        Find<Panel>(view, panel).Children.OfType<RadioButton>().ToArray();

    private static void AssertTopicManagementActions(SituationSubsystemView view, Visibility expected)
    {
        foreach (var name in new[]
        {
            "ProcessesManagementAction", "ServicesManagementAction",
            "ApplicationsManagementAction", "StartupManagementAction"
        })
            Assert.Equal(expected, Find<Button>(view, name).Visibility);
    }

    private static void AssertEightIdentities(RadioButton[] map, RadioButton[] list)
    {
        string[] ids = ["Cpu", "Memory", "Gpu", "Disks", "Network", "Processes", "Hardware", "Security"];
        Assert.Equal(ids.Select(id => "Map" + id), map.Select(System.Windows.Automation.AutomationProperties.GetAutomationId));
        Assert.Equal(ids.Select(id => "SubsystemList" + id), list.Select(System.Windows.Automation.AutomationProperties.GetAutomationId));
    }

    private static DashboardSnapshot Snapshot() => new(Now, "Shadow", true, false,
        new(Now, 0), new(Now, 0), null, [], [], [], 0, [], [], [], [])
    {
        DataState = new(Available, Available, Available, Available, Available, Available, Available)
    };

    private static PowerDiagnosticsSnapshot PowerSnapshot(DateTimeOffset measuredAt) => new(measuredAt,
        DiagnosticsRunState.Succeeded, null, null,
        new(DataAvailability.Available, PowerSourceKind.Ac, BatteryChargingState.NoBattery,
            BatteryChargeLevel.Unknown, false, null, null, null, null, "Windows API"),
        new(DataAvailability.Available, Guid.NewGuid(), "Balanced", PowerTimeout.Unknown, PowerTimeout.Unknown,
            PowerTimeout.Unknown, PowerTimeout.Unknown, null, [], "Windows API"),
        new(DataAvailability.Available, null, null, null, null, null, HibernateAvailability.Unknown,
            null, null, null, null, null, null, "Windows API"),
        new(DataAvailability.Available, false, null, null, null, null, null, null, "no_battery", false, "Windows API"),
        PowerCfgVerificationSnapshot.NotRun(), [], "Windows API", false);

    private static SituationSubsystemView CreatePreferenceView(
        INotificationPreferenceStore store,
        DesktopLocalization localization,
        DashboardSnapshot snapshot)
    {
        var view = new SituationSubsystemView
        {
            NotificationPreferenceTarget = PreferenceTarget,
            NotificationPreferencePersistence = new NotificationPreferenceCoordinator(store)
        };
        view.Render(snapshot, localization, Now);
        return view;
    }

    private static void Preview(SituationSubsystemView view) =>
        Find<Button>(view, "OrbitNotificationPreviewAction")
            .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void Confirm(SituationSubsystemView view) =>
        Find<CheckBox>(view, "OrbitNotificationConfirmSimulation").IsChecked = true;

    private static void AssertPreferenceUi(
        SituationSubsystemView view,
        DesktopLocalization localization,
        NotificationPreferences preferences,
        long revision,
        string statusKey,
        NotificationPreferences? displayedPreferences = null,
        bool readbackStale = false)
    {
        var displayed = displayedPreferences ?? preferences;
        Assert.Equal(displayed.LocalInApp.Enabled, Find<CheckBox>(view, "OrbitNotificationLocalPreference").IsChecked);
        Assert.Equal(displayed.PushoverPush.Enabled, Find<CheckBox>(view, "OrbitNotificationPushPreference").IsChecked);
        Assert.Equal(displayed.Heartbeat.Enabled, Find<CheckBox>(view, "OrbitNotificationHeartbeatPreference").IsChecked);
        Assert.Equal(localization.Text(statusKey, revision), Text(view, "OrbitNotificationSettingsStatusText"));
        Assert.Equal(
            localization.Text(readbackStale
                    ? "OrbitNotificationPersistenceReadbackStale"
                    : "OrbitNotificationPersistenceReadback",
                localization.Text(preferences.LocalInApp.Enabled ? "OrbitNotificationEnabled" : "OrbitNotificationDisabled"),
                localization.Text(preferences.PushoverPush.Enabled ? "OrbitNotificationEnabled" : "OrbitNotificationDisabled"),
                localization.Text(preferences.Heartbeat.Enabled ? "OrbitNotificationEnabled" : "OrbitNotificationDisabled"),
                revision),
            Text(view, "OrbitNotificationReadbackText"));
    }

    private static FakePreferenceStore CreatePreferenceStore(NotificationPreferences preferences, long revision) =>
        new(CreateRecord(preferences, revision));

    private static NotificationPreferenceRecord CreateRecord(NotificationPreferences preferences, long revision) =>
        new(PreferenceTarget, revision, NotificationPreferencesCodec.Serialize(preferences).Bytes);

    private static T Find<T>(SituationSubsystemView view, string name) => Assert.IsAssignableFrom<T>(view.FindName(name));
    private static string Text(SituationSubsystemView view, string name) => Find<TextBlock>(view, name).Text;

    private static Rect Bounds(FrameworkElement element, Visual ancestor) =>
        element.TransformToAncestor(ancestor).TransformBounds(new Rect(new Point(), element.RenderSize));

    private sealed class TranslationPreferences(string language) : IDesktopPreferences
    {
        public string? ReadLanguage() => language;
        public void SaveLanguage(string value) { }
        public DesktopMode ReadDesktopMode() => DesktopMode.Standard;
        public void SaveDesktopMode(DesktopMode mode) { }
    }

    private static IEnumerable<AutomationPeer> Descendants(AutomationPeer peer) =>
        (peer.GetChildren() ?? []).SelectMany(child => new[] { child }.Concat(Descendants(child)));

    private static void RaisePreviewKey(UIElement target, Key key)
    {
        var source = Assert.IsAssignableFrom<PresentationSource>(PresentationSource.FromVisual(target));
        target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        });
    }

    private static void AssertChoice(RadioButton choice, bool selected, bool focused, Color card)
    {
        choice.UpdateLayout();
        Assert.Equal(selected, choice.IsChecked == true);
        var outline = Assert.Single(VisualDescendants(choice).OfType<Control>(),
            control => control.Name == "KeyboardFocusOutline");
        Assert.Equal(focused, outline.IsVisible);
        if (!focused) return;

        var shape = Assert.Single(VisualDescendants(outline).OfType<Rectangle>());
        Assert.True(shape.IsVisible && shape.RenderSize.Width > 0 && shape.RenderSize.Height > 0);
        Assert.True(shape.StrokeThickness >= 2 && shape.StrokeDashArray.Count > 0);
        var stroke = Assert.IsType<SolidColorBrush>(shape.Stroke);
        Assert.Equal(byte.MaxValue, stroke.Color.A);
        Assert.Equal(1, stroke.Opacity);
        Assert.True(Contrast(stroke.Color, card) >= 4.5, "Focus outline must contrast with its card.");
    }

    private static IEnumerable<DependencyObject> VisualDescendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var descendant in VisualDescendants(child)) yield return descendant;
        }
    }

    private static double Contrast(Color a, Color b)
    {
        static double Linear(byte value)
        {
            var channel = value / 255d;
            return channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
        }
        static double Luminance(Color color) => 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
        var first = Luminance(a);
        var second = Luminance(b);
        return (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);
    }

    private sealed class FakePreferenceStore(NotificationPreferenceRecord? initialRecord)
        : INotificationPreferenceStore
    {
        private TaskCompletionSource _readEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public NotificationPreferenceRecord? CurrentRecord { get; set; } = initialRecord;
        public NotificationPreferenceStoreReadStatus ReadStatus { get; set; } =
            NotificationPreferenceStoreReadStatus.Available;
        public TaskCompletionSource? ReadGate { get; set; }
        public Task ReadEntered => _readEntered.Task;
        public NotificationPreferences? Preferences => CurrentRecord is null
            ? null
            : NotificationPreferencesCodec.Decode(CurrentRecord.Bytes).Preferences;

        public async Task<NotificationPreferenceStoreReadResult> ReadAsync(
            NotificationPreferenceTarget target,
            CancellationToken cancellationToken = default)
        {
            var gate = ReadGate;
            if (gate is not null)
            {
                ReadGate = null;
                _readEntered.TrySetResult();
                await gate.Task;
            }

            if (ReadStatus != NotificationPreferenceStoreReadStatus.Available)
                return new(ReadStatus, null, PersistenceCodes.Unavailable);
            if (CurrentRecord is null || !Equals(CurrentRecord.Target, target))
                return new(NotificationPreferenceStoreReadStatus.Corrupt, CurrentRecord, PersistenceCodes.Corrupt);

            return new(NotificationPreferenceStoreReadStatus.Available, CurrentRecord, PersistenceCodes.Success);
        }

        public Task<NotificationPreferenceStoreCasResult> CompareExchangeAsync(
            NotificationPreferenceTarget target,
            long expectedRevision,
            ReadOnlyMemory<byte> proposedBytes,
            CancellationToken cancellationToken = default)
        {
            if (CurrentRecord is null || !Equals(CurrentRecord.Target, target))
                return Task.FromResult(new NotificationPreferenceStoreCasResult(
                    NotificationPreferenceStoreCasStatus.Missing,
                    CurrentRecord,
                    PersistenceCodes.Missing));
            if (CurrentRecord.Revision != expectedRevision)
                return Task.FromResult(new NotificationPreferenceStoreCasResult(
                    NotificationPreferenceStoreCasStatus.Conflict,
                    CurrentRecord,
                    PersistenceCodes.RevisionConflict));

            CurrentRecord = new(target, expectedRevision + 1, proposedBytes);
            return Task.FromResult(new NotificationPreferenceStoreCasResult(
                NotificationPreferenceStoreCasStatus.Committed,
                CurrentRecord,
                PersistenceCodes.Success));
        }
    }
}
