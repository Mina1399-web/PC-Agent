using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using HostAgent.Core.Dashboard;
using HostAgent.Desktop;
using HostAgent.NotificationCenter.Models;
using HostAgent.NotificationCenter.Persistence;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class LocalIncidentNotificationViewTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly ViewDataState Available = new("collector", Now, "available", null);
    private static readonly string IncidentA = Guid.Parse("11111111-1111-1111-1111-111111111111").ToString("N");
    private static readonly string IncidentB = Guid.Parse("22222222-2222-2222-2222-222222222222").ToString("N");

    [Fact]
    public Task Present_renders_only_adapter_eligible_known_rows() => StaTest.RunAsync(() =>
    {
        var loc = Localization("en");
        var preferences = EnabledPreferences(revision: 7);
        var snapshot = Snapshot(
            Incident(IncidentA, "Active", "disk_capacity", "High", Now.AddSeconds(-20)),
            Incident(IncidentB, "Detected", "service_crash", "Warning", Now.AddSeconds(-10)),
            Incident(IncidentId(9), "Active", @"C:\private\raw_denial", "Critical", Now.AddSeconds(-5)));
        var expected = LocalIncidentNotificationAdapter.Evaluate(snapshot, true, preferences, Now, Now);
        var view = new LocalIncidentNotificationView(() => Now);

        view.Present(snapshot, true, preferences, Now, loc);

        Assert.Equal(expected.Candidates.Count, view.RowCount);
        Assert.Equal(2, view.RowCount);
        Assert.Equal(Row(loc, "DesignWarning", "DesignServiceCrash", Now.AddSeconds(-10)), view.RowTexts[0]);
        Assert.Equal(Row(loc, "DesignHigh", "DesignDiskCapacity", Now.AddSeconds(-20)), view.RowTexts[1]);
        Assert.Equal(Visibility.Collapsed, view.StatusVisibility);
        Assert.True(view.RefreshTimerEnabled);

        var rendered = string.Join("\n", view.RowTexts);
        Assert.DoesNotContain(IncidentA, rendered);
        Assert.DoesNotContain(IncidentB, rendered);
        Assert.DoesNotContain("disk_capacity", rendered);
        Assert.DoesNotContain("service_crash", rendered);
        Assert.DoesNotContain("C:\\private", rendered);
        Assert.DoesNotContain("raw_denial", rendered);
    });

    [Fact]
    public Task Invalid_inputs_and_revision_changes_clear_rows_without_raw_reasons() => StaTest.RunAsync(() =>
    {
        var loc = Localization("en");
        var preferences = EnabledPreferences(revision: 5);
        var snapshot = Snapshot(
            Incident(IncidentA, "Active", "disk_capacity", "High", Now.AddSeconds(-20)));
        var view = new LocalIncidentNotificationView(() => Now);

        view.Present(snapshot, true, preferences, Now, loc);
        Assert.Single(view.RowTexts);

        view.Present(snapshot, false, preferences, Now, loc);
        AssertCleared(view);

        view.Present(snapshot with { KillSwitch = true }, true, preferences, Now, loc);
        AssertCleared(view);

        view.Present(snapshot, true, DisabledPreferences(revision: 6), Now, loc);
        AssertCleared(view);

        view.Present(snapshot, true, preferences, Now.AddMinutes(-4), loc);
        AssertCleared(view);

        view.Present(snapshot with { GeneratedAtUtc = Now.AddMinutes(-4) }, true, preferences, Now, loc);
        AssertCleared(view);

        view.Present(snapshot, true, Preferences(
            new ChannelPreference(true, new NotificationFilter(
                NotificationCategoryFilter.Security,
                NotificationSeverityFilter.All)),
            revision: 7), Now, loc);
        AssertCleared(view);

        view.Present(snapshot with { DataState = null }, true, preferences, Now, loc);
        AssertCleared(view);

        view.Present(null, true, preferences, Now, loc);
        AssertCleared(view);
    });

    [Theory]
    [InlineData("en", "Current local incidents")]
    [InlineData("cs-CZ", "Aktuální místní incidenty")]
    [InlineData("de", "Aktuelle lokale Vorfälle")]
    public Task Rows_localize_known_code_severity_and_time(string language, string heading)
        => StaTest.RunAsync(() =>
        {
            var loc = Localization(language);
            var atUtc = Now.AddSeconds(-20);
            var view = new LocalIncidentNotificationView(() => Now);

            view.Present(
                Snapshot(Incident(IncidentA, "Active", "disk_capacity", "High", atUtc)),
                true,
                EnabledPreferences(),
                Now,
                loc);

            var row = Assert.Single(view.RowTexts);
            Assert.Equal(Row(loc, "DesignHigh", "DesignDiskCapacity", atUtc), row);
            Assert.Equal(heading, view.HeadingText);
            Assert.DoesNotContain("disk_capacity", row, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(loc.Text("DesignHigh"), row);
            Assert.Contains(loc.Text("DesignDiskCapacity"), row);
            Assert.Contains(atUtc.ToLocalTime().ToString("G", loc.Culture), row);
        });

    [Fact]
    public Task Injected_clock_expiry_recomputes_and_stops_the_timer() => StaTest.RunAsync(() =>
    {
        var loc = Localization("en");
        var atUtc = Now.AddSeconds(-20);
        var current = Now;
        var view = new LocalIncidentNotificationView(() => current);

        view.Present(
            Snapshot(Incident(IncidentA, "Active", "disk_capacity", "High", atUtc)),
            true,
            EnabledPreferences(),
            Now,
            loc);

        Assert.Single(view.RowTexts);
        Assert.True(view.RefreshTimerEnabled);
        var expectedExpiry = Now.AddSeconds(1);
        Assert.Equal(expectedExpiry, view.NextRefreshAtUtc!.Value);

        current = Now.Add(LocalIncidentNotificationAdapter.MaximumIncidentAge).AddSeconds(1);
        view.Refresh();

        Assert.Empty(view.RowTexts);
        Assert.Equal(Visibility.Visible, view.StatusVisibility);
        Assert.False(view.RefreshTimerEnabled);
        Assert.Null(view.NextRefreshAtUtc);
    });

    [Fact]
    public Task Rows_are_bounded_by_adapter_and_duplicate_ids_never_render() => StaTest.RunAsync(() =>
    {
        var loc = Localization("en");
        var preferences = EnabledPreferences();
        var incidents = Enumerable.Range(1, 10)
            .Select(index => Incident(
                IncidentId(index),
                "Active",
                "disk_capacity",
                "High",
                Now.AddSeconds(-index)))
            .ToArray();
        var view = new LocalIncidentNotificationView(() => Now);

        view.Present(Snapshot(incidents), true, preferences, Now, loc);
        view.Refresh();
        view.Refresh();

        Assert.Equal(LocalIncidentNotificationAdapter.MaximumCandidates, view.RowCount);
        Assert.Equal(view.RowCount, view.RowTexts.Distinct().Count());

        var duplicate = Snapshot(
            Incident(IncidentA, "Active", "disk_capacity", "High", Now.AddSeconds(-20)),
            Incident(IncidentA, "Active", "service_crash", "Warning", Now.AddSeconds(-10)));
        Assert.Empty(LocalIncidentNotificationAdapter.Evaluate(duplicate, true, preferences, Now, Now).Candidates);

        view.Present(duplicate, true, preferences, Now, loc);

        Assert.Empty(view.RowTexts);
        Assert.Equal(Visibility.Visible, view.StatusVisibility);
        Assert.False(view.RefreshTimerEnabled);
    });

    [Fact]
    public Task Unload_clears_rows_and_stops_the_refresh_timer() => StaTest.RunAsync(() =>
    {
        var loc = Localization("en");
        var view = new LocalIncidentNotificationView(() => Now);
        view.Present(
            Snapshot(Incident(IncidentA, "Active", "disk_capacity", "High", Now.AddSeconds(-20))),
            true,
            EnabledPreferences(),
            Now,
            loc);
        Assert.Single(view.RowTexts);
        Assert.True(view.RefreshTimerEnabled);

        view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));

        Assert.Empty(view.RowTexts);
        Assert.Equal(string.Empty, view.HeadingText);
        Assert.Equal(string.Empty, view.StatusText);
        Assert.False(view.RefreshTimerEnabled);
        Assert.Null(view.NextRefreshAtUtc);

        view.Refresh();
        Assert.Empty(view.RowTexts);
    });

    [Fact]
    public Task Intermediate_data_state_expiry_and_clock_rollback_never_leave_rows() => StaTest.RunAsync(() =>
    {
        var loc = Localization("en");
        var now = Now;
        var view = new LocalIncidentNotificationView(() => now);
        var old = new ViewDataState("collector", Now.AddSeconds(-179), "available", null);
        var snapshot = Snapshot(Incident(IncidentA, "Active", "disk_capacity", "High", Now.AddSeconds(-5))) with
        {
            DataState = new(old, Available, Available, Available, Available, Available, Available)
        };
        view.Present(snapshot, true, EnabledPreferences(), Now, loc);
        Assert.Single(view.RowTexts);
        now = Now.AddSeconds(2);
        view.Refresh();
        AssertCleared(view);
        Assert.Equal("Current local incident data is unavailable.", view.StatusText);

        now = Now;
        view.Present(snapshot, true, EnabledPreferences(), Now, loc);
        AssertCleared(view);
    });

    [Fact]
    public Task Newer_disabled_revision_and_disconnect_cannot_be_undone_by_late_input() => StaTest.RunAsync(() =>
    {
        var loc = Localization("en");
        var now = Now;
        var view = new LocalIncidentNotificationView(() => now);
        var snapshot = Snapshot(Incident(IncidentA, "Active", "disk_capacity", "High", Now.AddSeconds(-5)));
        view.Present(snapshot, true, EnabledPreferences(4), Now, loc);
        Assert.Single(view.RowTexts);
        view.Present(snapshot, false, DisabledPreferences(5), Now, loc);
        AssertCleared(view);
        now = Now.AddSeconds(1);
        var fresh = snapshot with { GeneratedAtUtc = now };
        view.Present(fresh, true, EnabledPreferences(4), now, loc);
        AssertCleared(view);
        view.Present(fresh, true, DisabledPreferences(5), now, loc);
        AssertCleared(view);
        Assert.Equal("Local notifications are disabled.", view.StatusText);
        view.Present(fresh, true, EnabledPreferences(5), now, loc);
        AssertCleared(view);
        view.Present(fresh, true, DisabledPreferences(5), now, loc);
        AssertCleared(view);
        now = Now.AddSeconds(2);
        view.Present(fresh with { GeneratedAtUtc = now }, true, EnabledPreferences(6), now, loc);
        Assert.Single(view.RowTexts);
        view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        view.Present(fresh with { GeneratedAtUtc = now }, true, EnabledPreferences(6), now, loc);
        Assert.Empty(view.RowTexts);
        Assert.False(view.RefreshTimerEnabled);
    });

    private static void AssertCleared(LocalIncidentNotificationView view)
    {
        Assert.Empty(view.RowTexts);
        Assert.Equal(Visibility.Visible, view.StatusVisibility);
        Assert.False(view.RefreshTimerEnabled);
        Assert.DoesNotContain("snapshot_", view.StatusText);
        Assert.DoesNotContain("preferences_", view.StatusText);
        Assert.DoesNotContain("local_in_app_disabled", view.StatusText);
        Assert.DoesNotContain("filtered_out", view.StatusText);
    }

    private static DesktopLocalization Localization(string language) =>
        new(new TranslationPreferences(language), CultureInfo.GetCultureInfo(language));

    private static string Row(
        DesktopLocalization localization,
        string severityKey,
        string codeKey,
        DateTimeOffset atUtc) =>
        string.Format(
            localization.Culture,
            "{0} · {1} · {2}",
            localization.Text(severityKey),
            localization.Text(codeKey),
            atUtc.ToLocalTime().ToString("G", localization.Culture));

    private static string IncidentId(int value) =>
        Guid.Parse($"{value:x8}-0000-0000-0000-000000000000").ToString("N");

    private static DashboardSnapshot Snapshot(params ViewIncident[] incidents) =>
        new(Now, "Shadow", true, false,
            new ViewMetric(Now, 10), new ViewMetric(Now, 20), null,
            [], [], [], 0, incidents, [], [], [])
        {
            DataState = new(Available, Available, Available, Available, Available, Available, Available)
        };

    private static ViewIncident Incident(
        string id, string state, string code, string severity, DateTimeOffset atUtc) =>
        new(id, state, code, 90, severity, atUtc, 1);

    private static NotificationPreferences Enabled() =>
        NotificationPreferences.DefaultOff.WithEnabled(NotificationChannel.LocalInApp, true);

    private static NotificationPreferenceLoadResult EnabledPreferences(long revision = 1) =>
        PreferencesWithTarget(
            LocalNotificationPreferenceStoreInitializer.CurrentUserTarget.TargetId,
            revision,
            Enabled());

    private static NotificationPreferenceLoadResult DisabledPreferences(long revision = 1) =>
        PreferencesWithTarget(
            LocalNotificationPreferenceStoreInitializer.CurrentUserTarget.TargetId,
            revision,
            NotificationPreferences.DefaultOff);

    private static NotificationPreferenceLoadResult Preferences(
        ChannelPreference localInApp, long revision) =>
        PreferencesWithTarget(
            LocalNotificationPreferenceStoreInitializer.CurrentUserTarget.TargetId,
            revision,
            NotificationPreferences.DefaultOff with { LocalInApp = localInApp });

    private static NotificationPreferenceLoadResult PreferencesWithTarget(
        string targetId, long revision, NotificationPreferences preferences) =>
        new(
            true,
            PersistenceCodes.Success,
            new NotificationPreferenceTarget(targetId),
            revision,
            preferences,
            preferences);

    private sealed class TranslationPreferences(string language) : IDesktopPreferences
    {
        public string? ReadLanguage() => language;
        public void SaveLanguage(string value) { }
        public DesktopMode ReadDesktopMode() => DesktopMode.Standard;
        public void SaveDesktopMode(DesktopMode mode) { }
    }
}
