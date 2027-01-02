using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using HostAgent.AutomationCenter;
using HostAgent.Core.Dashboard;
using HostAgent.Desktop;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class LocalAutomationDiskSpaceRuleViewTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private const long Gigabyte = 1024L * 1024 * 1024;

    [Fact]
    public void Panel_stays_off_and_reads_nothing_until_explicit_opt_in()
    {
        RunSta(() =>
        {
            var reads = 0;
            var view = CreateView(() => { ++reads; return new LocalDiskSpaceSource(Snapshot(Disk(4 * Gigabyte, 100 * Gigabyte)), "connected"); }, reviewRoute: _ => { });
            var host = Host(view);
            try
            {
                Assert.False(view.IsOptedIn);
                Assert.Equal(0, reads);
                Assert.Equal("Off", view.StatusText);
                Assert.False(view.IsReviewEnabled);

                view.SetOptInForTest(true);
                Assert.Equal(1, reads);
                Assert.Equal("Low free space observed", view.StatusText);
                Assert.True(view.IsReviewEnabled);
                Assert.Contains("B free", view.MeasurementText, StringComparison.Ordinal);
            }
            finally { host.Close(); }
        });
    }

    [Fact]
    public void Review_button_raises_the_exact_route_once_per_explicit_click()
    {
        RunSta(() =>
        {
            var routeCalls = new List<string>();
            var otherCalls = 0;
            var view = CreateView(
                () => new LocalDiskSpaceSource(Snapshot(Disk(4 * Gigabyte, 100 * Gigabyte)), "connected"),
                reviewRoute: drive => { routeCalls.Add(drive); ++otherCalls; });
            var host = Host(view);
            try
            {
                view.SetOptInForTest(true);
                Assert.True(view.IsReviewEnabled);
                Assert.Empty(routeCalls);

                Assert.Contains("maintenance", view.ReviewButtonText, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("read-only maintenance preview", view.ReviewNoteText, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("real Temp quarantine", view.ReviewButtonText, StringComparison.OrdinalIgnoreCase);
                view.ClickReviewForTest();
                Assert.Equal(["C:"], routeCalls);
            }
            finally { host.Close(); }
        });
    }

    [Theory]
    [InlineData("en", "Open real Temp quarantine review", "not a simulation", "separately confirm", "does not itself free disk space")]
    [InlineData("cs-CZ", "Otevřít skutečnou kontrolu karantény Temp", "nikoli simulaci", "samostatně potvrďte", "sama neuvolňuje místo")]
    [InlineData("de", "Echte Temp-Quarantäneprüfung öffnen", "keine Simulation", "separat bestätigen", "gibt selbst keinen Speicher frei")]
    public void Real_typed_route_is_distinguished_from_a_read_only_review_and_never_executes_on_opt_in(
        string language, string button, string real, string confirm, string noFreeSpace)
    {
        RunSta(() =>
        {
            var calls = 0;
            var developer = true;
            var view = new LocalAutomationDiskSpaceRuleView(new AutomationLocalization(CultureInfo.GetCultureInfo(language)),
                () => new LocalDiskSpaceSource(Snapshot(Disk(4 * Gigabyte, 100 * Gigabyte)), "connected"),
                () => Now, "C:", _ => true, () => developer, null,
                scopedReviewRoute: _ => ++calls, maintenanceSession: new AutomationMaintenanceSession());
            var host = Host(view);
            try
            {
                Assert.Equal(button, view.ReviewButtonText);
                Assert.Contains(real, view.ReviewNoteText, StringComparison.Ordinal);
                Assert.Contains(confirm, view.ReviewNoteText, StringComparison.Ordinal);
                Assert.Contains(noFreeSpace, view.ReviewNoteText, StringComparison.Ordinal);
                Assert.False(view.IsReviewEnabled);
                view.SetOptInForTest(true);
                Assert.True(view.IsReviewEnabled);
                Assert.Equal(0, calls);
                developer = false;
                view.ClickReviewForTest();
                Assert.Equal(0, calls);
                Assert.False(view.IsReviewEnabled);
                developer = true;
                view.Reload();
                view.ClickReviewForTest();
                Assert.Equal(1, calls);
            }
            finally { host.Close(); }
        });
    }

    [Fact]
    public void Typed_rule_route_keeps_exact_threshold_and_live_opt_in_revalidation()
    {
        RunSta(() =>
        {
            var state=new MutableSource(new LocalDiskSpaceSource(Snapshot(Disk(4*Gigabyte,100*Gigabyte)),"connected"));
            var session=new AutomationMaintenanceSession();
            AutomationMaintenanceReviewRequest? request=null;
            var view=new LocalAutomationDiskSpaceRuleView(new AutomationLocalization(CultureInfo.GetCultureInfo("en")),
                ()=>state.Source,()=>Now,"C:",_=>true,()=>true,null,
                scopedReviewRoute:value=>request=value,maintenanceSession:session);
            var host=Host(view);
            try
            {
                view.SetOptInForTest(true);
                view.SetThresholdForTest("5");
                view.ClickReviewForTest();
                Assert.NotNull(request);
                Assert.Equal("C:",request.Volume);
                Assert.Equal(5d,request.Configuration.PrimaryThreshold);
                Assert.True(request.Revalidate());
                view.SetThresholdForTest("6");
                Assert.False(request.Revalidate());
                view.SetThresholdForTest("5");
                state.Source=state.Source with {State="stale"};
                Assert.False(request.Revalidate());
                state.Source=state.Source with {State="connected"};
                view.SetOptInForTest(false);
                Assert.False(request.Revalidate());
            }
            finally{host.Close();}
        });
    }

    [Fact]
    public void Review_click_revalidates_current_source_even_before_the_timer_ticks()
    {
        RunSta(() =>
        {
            var state = new MutableSource(new LocalDiskSpaceSource(Snapshot(Disk(4 * Gigabyte, 100 * Gigabyte)), "connected"));
            var routes = 0;
            var view = CreateView(() => state.Source, reviewRoute: _ => ++routes);
            var host = Host(view);
            try
            {
                view.SetOptInForTest(true);
                Assert.True(view.IsReviewEnabled);
                state.Source = state.Source with { State = "stale" };
                view.ClickReviewForTest();
                Assert.Equal(0, routes);
                Assert.False(view.IsReviewEnabled);
                Assert.Empty(view.MeasurementText);
            }
            finally { host.Close(); }
        });
    }

    [Fact]
    public void Without_a_current_recommendation_the_review_is_disabled()
    {
        RunSta(() =>
        {
            var routeCalls = 0;
            // 4 % free is low, but null CPU history removes the actual recommendation inputs, so the
            // review route is absent. The observation may still appear, but review must stay disabled.
            var view = CreateView(
                () => new LocalDiskSpaceSource(Snapshot(Disk(4 * Gigabyte, 100 * Gigabyte)) with { RecentCpu = null! }, "connected"),
                reviewRoute: _ => ++routeCalls);
            var host = Host(view);
            try
            {
                view.SetOptInForTest(true);
                Assert.Equal("Low free space observed", view.StatusText);
                Assert.Contains("no current supported review", view.ReasonText, StringComparison.OrdinalIgnoreCase);
                Assert.False(view.IsReviewEnabled);
                view.ClickReviewForTest();
                Assert.Equal(0, routeCalls);
            }
            finally { host.Close(); }
        });
    }

    [Fact]
    public void Disconnect_degraded_and_clock_rollback_all_clear_evidence()
    {
        RunSta(() =>
        {
            var state = new MutableSource(new LocalDiskSpaceSource(Snapshot(Disk(4 * Gigabyte, 100 * Gigabyte)), "connected"));
            var clock = Now;
            var view = CreateView(() => state.Source, () => clock);
            var host = Host(view);
            try
            {
                view.SetOptInForTest(true);
                Assert.Equal("Low free space observed", view.StatusText);

                state.Source = state.Source with { State = "stale" };
                view.Reload();
                Assert.Equal("Unavailable", view.StatusText);
                Assert.False(view.IsReviewEnabled);

                state.Source = new LocalDiskSpaceSource(Snapshot(Disk(4 * Gigabyte, 100 * Gigabyte)), "connected");
                view.Reload();
                Assert.Equal("Low free space observed", view.StatusText);

                clock = Now.AddMinutes(-5);
                view.Reload();
                Assert.Equal("Unavailable", view.StatusText);
                Assert.Contains("backwards", view.ReasonText, StringComparison.OrdinalIgnoreCase);

                clock = Now;
                state.Source = new LocalDiskSpaceSource(Snapshot(Disk(4 * Gigabyte, 100 * Gigabyte)), "connected");
                view.Reload();
                Assert.Equal("Low free space observed", view.StatusText);
            }
            finally { host.Close(); }
        });
    }

    [Fact]
    public void Hidden_minimized_and_closed_panel_never_reads_or_repopulates()
    {
        RunSta(() =>
        {
            var reads = 0;
            var view = CreateView(() => { ++reads; return new LocalDiskSpaceSource(Snapshot(Disk(4 * Gigabyte, 100 * Gigabyte)), "connected"); });
            var host = Host(view);
            try
            {
                view.SetOptInForTest(true);
                Assert.Equal("Low free space observed", view.StatusText);
                var count = reads;
                host.WindowState = WindowState.Minimized;
                PumpDispatcher();
                Assert.False(view.IsTimerRunning);
                Assert.Empty(view.StatusText);
                view.Reload();
                Assert.Equal(count, reads);

                host.WindowState = WindowState.Normal;
                PumpDispatcher();
                Assert.True(view.IsTimerRunning);
                Assert.Equal("Low free space observed", view.StatusText);

                host.Close();
                Assert.True(view.IsStopped);
                Assert.False(view.IsTimerRunning);
                Assert.Empty(view.StatusText);
                view.Reload();
                view.SetOptInForTest(true);
                Assert.Empty(view.StatusText);
            }
            finally { if (!view.IsStopped) host.Close(); }
        });
    }

    [Fact]
    public void Invalid_threshold_is_blocked_and_never_offers_review()
    {
        RunSta(() =>
        {
            var routeCalls = 0;
            var view = CreateView(() => new LocalDiskSpaceSource(Snapshot(Disk(4 * Gigabyte, 100 * Gigabyte)), "connected"),
                reviewRoute: _ => ++routeCalls);
            var host = Host(view);
            try
            {
                view.SetOptInForTest(true);
                view.SetThresholdForTest("NaN");
                Assert.Equal("Unavailable", view.StatusText);
                Assert.False(view.IsReviewEnabled);
                view.SetThresholdForTest("0");
                Assert.Equal("Unavailable", view.StatusText);
                view.SetThresholdForTest("26");
                Assert.Equal("Unavailable", view.StatusText);
                view.SetThresholdForTest("5");
                Assert.Equal("Low free space observed", view.StatusText);
                view.ClickReviewForTest();
                Assert.Equal(1, routeCalls);
            }
            finally { host.Close(); }
        });
    }

    [Fact]
    public void Provider_exception_never_becomes_evidence()
    {
        RunSta(() =>
        {
            var view = CreateView(() => throw new InvalidOperationException("provider boom"));
            var host = Host(view);
            try
            {
                view.SetOptInForTest(true);
                Assert.Equal("Unavailable", view.StatusText);
                Assert.DoesNotContain("provider boom", view.ReasonText, StringComparison.Ordinal);
                Assert.Empty(view.MeasurementText);
            }
            finally { host.Close(); }
        });
    }

    [Theory]
    [InlineData("en", "Low free space evidence", "Off", "Low free space observed", "Unavailable")]
    [InlineData("cs-CZ", "nedostatku místa", "Vypnuto", "Pozorován nedostatek volného místa", "Nedostupné")]
    [InlineData("de", "wenig freien Speicher", "Aus", "Wenig freier Speicher beobachtet", "Nicht verfügbar")]
    public void Title_and_status_are_localized_without_raw_codes(string language, string title, string off, string low, string blocked)
    {
        RunSta(() =>
        {
            var view = new LocalAutomationDiskSpaceRuleView(
                new AutomationLocalization(CultureInfo.GetCultureInfo(language)),
                () => new LocalDiskSpaceSource(Snapshot(Disk(4 * Gigabyte, 100 * Gigabyte)), "connected"),
                () => Now, "C:", _ => true, () => true, null);
            var host = Host(view);
            try
            {
                Assert.Contains(title, view.HeaderText, StringComparison.Ordinal);
                Assert.Equal(off, view.StatusText);
                view.SetOptInForTest(true);
                Assert.Equal(low, view.StatusText);
                Assert.DoesNotContain("low_free_space_review_available", view.ReasonText, StringComparison.Ordinal);
                view.SetThresholdForTest("NaN");
                Assert.Equal(blocked, view.StatusText);
                Assert.DoesNotContain("invalid_config", view.ReasonText, StringComparison.Ordinal);
            }
            finally { host.Close(); }
        });
    }

    [Theory]
    [InlineData("en")]
    [InlineData("cs-CZ")]
    [InlineData("de")]
    public void Threshold_label_and_accessible_name_show_valid_range(string language)
    {
        RunSta(() =>
        {
            var view = new LocalAutomationDiskSpaceRuleView(new AutomationLocalization(CultureInfo.GetCultureInfo(language)),
                () => new LocalDiskSpaceSource(Snapshot(Disk(50 * Gigabyte, 100 * Gigabyte)), "connected"),
                () => Now, "C:", _ => true, () => true, null);
            var host = Host(view);
            try
            {
                Assert.Contains("1\u201325 %", view.ThresholdLabelText, StringComparison.Ordinal);
                Assert.Equal(view.ThresholdLabelText, view.ThresholdAccessibleName);
                view.SetOptInForTest(true);
                foreach (var valid in new[] { "1", "25" })
                {
                    view.SetThresholdForTest(valid);
                    Assert.NotEmpty(view.MeasurementText);
                }
                foreach (var invalid in new[] { "0", "25.1", "50" })
                {
                    view.SetThresholdForTest(invalid);
                    Assert.Empty(view.MeasurementText);
                    Assert.False(view.IsReviewEnabled);
                }
            }
            finally { host.Close(); }
        });
    }

    [Theory]
    [InlineData("en", "dashboard limitations")]
    [InlineData("cs-CZ", "omezení přehledu")]
    [InlineData("de", "Dashboard-Einschränkungen")]
    public void Limited_read_only_reason_is_localized_and_never_opens_maintenance(string language,string reason)
    {
        RunSta(() =>
        {
            var snapshot=Snapshot(Disk(4*Gigabyte,100*Gigabyte)) with
            {
                Degraded=true, Health=LocalAutomationTelemetryScopeTests.ObservedHealth(), AutomationReadOnlyEvidenceReady=true
            };
            var calls=0;
            var view=new LocalAutomationDiskSpaceRuleView(new AutomationLocalization(CultureInfo.GetCultureInfo(language)),
                ()=>new LocalDiskSpaceSource(snapshot,"connected"),()=>Now,"C:",_=>true,()=>true,_=>calls++);
            var host=Host(view);
            try
            {
                view.SetOptInForTest(true);
                Assert.Contains(reason,view.ReasonText,StringComparison.OrdinalIgnoreCase);
                Assert.False(view.IsReviewEnabled);
                Assert.Equal(0,calls);
            }
            finally { host.Close(); }
        });
    }

    [Fact]
    public void Simulation_window_without_a_disk_source_hides_the_panel_and_keeps_synthetic_gates()
    {
        RunSta(() =>
        {
            var window = new AutomationSimulationWindow(new AutomationLocalization(CultureInfo.GetCultureInfo("en")));
            try
            {
                window.Show();
                PumpDispatcher();
                Assert.False(window.HasLowFreeSpaceView);
                Assert.Equal(Visibility.Collapsed, ((ContentControl)window.FindName("LowFreeSpaceHost")).Visibility);
                Assert.True(window.KillSwitchActive);
                Assert.False(window.IsCreatePreviewEnabled);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Simulation_window_with_a_disk_source_shows_a_separate_panel()
    {
        RunSta(() =>
        {
            var window = new AutomationSimulationWindow(
                new AutomationLocalization(CultureInfo.GetCultureInfo("en")),
                liveSourceProvider: null,
                utcNow: () => Now,
                selectedVolume: "C:",
                supportedDefaultVolume: _ => true,
                developerModeGate: () => true,
                reviewRoute: null,
                diskSourceProvider: () => new LocalDiskSpaceSource(Snapshot(Disk(4 * Gigabyte, 100 * Gigabyte)), "connected"));
            try
            {
                window.Show();
                PumpDispatcher();
                Assert.True(window.HasLowFreeSpaceView);
                var view = Assert.IsType<LocalAutomationDiskSpaceRuleView>(window.FindName("LowFreeSpaceHost") is ContentControl host ? host.Content : null);
                Assert.Contains("read-only", view.HeaderText, StringComparison.OrdinalIgnoreCase);
                Assert.False(view.IsOptedIn);
                view.SetOptInForTest(true);
                Assert.Equal("Low free space observed", view.StatusText);
                Assert.False(view.IsReviewEnabled); // No route callback was supplied, so no click can open anything.
                Assert.True(window.KillSwitchActive);
            }
            finally { window.Close(); }
        });
    }

    private static LocalAutomationDiskSpaceRuleView CreateView(
        Func<LocalDiskSpaceSource> source,
        Func<DateTimeOffset>? now = null,
        Action<string>? reviewRoute = null)
        => new(new AutomationLocalization(CultureInfo.GetCultureInfo("en")), source, now ?? (() => Now),
            "C:", _ => true, () => true, reviewRoute);

    private static Window Host(LocalAutomationDiskSpaceRuleView view)
    {
        var window = new Window { Content = view, Width = 420, Height = 640 };
        window.Closed += (_, _) => view.Stop();
        window.Show();
        PumpDispatcher();
        return window;
    }

    private static ViewDisk Disk(long free, long capacity) => new("C:", free, capacity, Now);

    private static DashboardSnapshot Snapshot(params ViewDisk[] disks)
    {
        var at = disks[0].AtUtc;
        var state = new ViewDataState("volumes", at, "available", null);
        return new DashboardSnapshot(Now, "Confirmation", false, false, null, null, null,
            disks, [], [], 1, [], [], [], [])
        {
            DataState = new ViewOverviewData(state, state, state, state, state, state, state)
        };
    }

    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void RunSta(Action action) => StaTest.RunAsync(action, TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();

    private sealed class MutableSource
    {
        public MutableSource(LocalDiskSpaceSource source) => Source = source;
        public LocalDiskSpaceSource Source { get; set; }
    }
}
