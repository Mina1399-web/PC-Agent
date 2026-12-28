using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using HostAgent.AutomationCenter;
using HostAgent.Core.Dashboard;
using HostAgent.Desktop;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class LocalAutomationCpuGuidanceViewTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Live_panel_requires_explicit_opt_in_and_does_not_leak_guidance_before_it()
    {
        RunSta(() =>
        {
            var sourceReads = 0;
            var clockReads = 0;
            var view = CreateView(() => { ++sourceReads; return new LocalCpuGuidanceSource(Snapshot(Samples(90, 90, 90)), "connected"); }, () => { ++clockReads; return Now; });
            var host = Host(view);
            try
            {
                Assert.False(view.IsOptedIn);
                Assert.Equal(0, sourceReads);
                Assert.Equal(0, clockReads);
                Assert.Equal("Off", view.StatusText);
                Assert.DoesNotContain("contiguous", view.ReasonText, StringComparison.OrdinalIgnoreCase);

                view.SetOptInForTest(true);
                Assert.True(view.IsOptedIn);
                Assert.Equal(1, sourceReads);
                Assert.Equal(1, clockReads);
                Assert.Equal("Guidance available", view.StatusText);
                Assert.Contains("contiguous", view.ReasonText, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("one-minute minima", view.ReasonText, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("observed_trailing_minima", view.ReasonText, StringComparison.Ordinal);
                Assert.DoesNotContain("kill", view.ReasonText, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void A_fresh_shaped_cached_fixture_reports_observed_minute_coverage_under_opt_in()
    {
        RunSta(() =>
        {
            var view = CreateView(() => new LocalCpuGuidanceSource(Snapshot(Samples(10, 90, 90, 90)), "connected"), () => Now);
            var host = Host(view);
            try
            {
                view.SetOptInForTest(true);
                Assert.Contains("3", view.CoverageText, StringComparison.Ordinal);
                Assert.Contains("120", view.CoverageText, StringComparison.Ordinal);
                Assert.Contains("minima", view.ReasonText, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void Invalid_numeric_config_is_rejected_with_localized_message_and_no_guidance()
    {
        RunSta(() =>
        {
            var view = CreateView(() => new LocalCpuGuidanceSource(Snapshot(Samples(90, 90, 90)), "connected"), () => Now);
            var host = Host(view);
            try
            {
                view.SetOptInForTest(true);
                view.SetThresholdsForTest("NaN", "120");
                Assert.Equal("Unavailable", view.StatusText);
                Assert.Contains("not valid", view.ReasonText, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(string.Empty, view.CoverageText);

                view.SetThresholdsForTest("85", "5");
                Assert.Contains("not valid", view.ReasonText, StringComparison.OrdinalIgnoreCase);
                view.SetThresholdsForTest("1e2", "120");
                Assert.Equal("Unavailable", view.StatusText);
                view.SetThresholdsForTest("85,5", "120");
                Assert.Equal("Unavailable", view.StatusText);
                view.SetThresholdsForTest("85.5", "120");
                Assert.Equal("Guidance available", view.StatusText);
                view.SetThresholdsForTest("85", "3600");
                Assert.Equal("Not enough evidence", view.StatusText);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void Disconnected_expired_and_rolled_back_clock_all_clear_guidance()
    {
        RunSta(() =>
        {
            var state = new MutableSource(new LocalCpuGuidanceSource(Snapshot(Samples(90, 90, 90)), "connected"));
            var clock = Now;
            var view = CreateView(() => state.Source, () => clock);
            var host = Host(view);
            try
            {
                view.SetOptInForTest(true);
                Assert.Equal("Guidance available", view.StatusText);

                state.Source = state.Source with { State = "stale" };
                view.Reload();
                Assert.Equal("Unavailable", view.StatusText);
                Assert.Equal(string.Empty, view.CoverageText);

                state.Source = new LocalCpuGuidanceSource(Snapshot(Samples(90, 90, 90)), "connected");
                view.Reload();
                Assert.Equal("Guidance available", view.StatusText);

                clock = Now.AddMinutes(-5);
                view.Reload();
                Assert.Equal("Unavailable", view.StatusText);
                // Fresh-shaped evidence at the rolled back time must not clear the high-water mark.
                clock = Now.AddMinutes(-4);
                state.Source = new LocalCpuGuidanceSource(Snapshot(SamplesAt(clock, 90, 90, 90), clock), "connected");
                view.Reload();
                Assert.Equal("Unavailable", view.StatusText);
                Assert.Empty(view.CoverageText);
                clock = Now;
                state.Source = new LocalCpuGuidanceSource(Snapshot(Samples(90, 90, 90)), "connected");
                view.Reload();
                Assert.Equal("Guidance available", view.StatusText);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void Expired_snapshot_is_insufficient_but_not_shown_as_guidance()
    {
        RunSta(() =>
        {
            var stale = Snapshot(Samples(90, 90, 90)) with { GeneratedAtUtc = Now.AddMinutes(-4) };
            var view = CreateView(() => new LocalCpuGuidanceSource(stale, "connected"), () => Now);
            var host = Host(view);
            try
            {
                view.SetOptInForTest(true);
                Assert.Equal("Not enough evidence", view.StatusText);
                Assert.Equal(string.Empty, view.CoverageText);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void Provider_exception_never_becomes_guidance()
    {
        RunSta(() =>
        {
            var view = CreateView(() => throw new InvalidOperationException("provider boom"), () => Now);
            var host = Host(view);
            try
            {
                view.SetOptInForTest(true);
                Assert.Equal("Unavailable", view.StatusText);
                Assert.Equal(string.Empty, view.CoverageText);
                Assert.DoesNotContain("provider boom", view.ReasonText, StringComparison.Ordinal);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void Hidden_unloaded_and_disabled_panel_never_reads_or_repopulates()
    {
        RunSta(() =>
        {
            var reads = 0;
            var view = CreateView(() => { ++reads; return new LocalCpuGuidanceSource(Snapshot(Samples(90, 90, 90)), "connected"); }, () => Now);
            var host = Host(view);
            try
            {
                view.SetOptInForTest(true);
                Assert.Equal("Guidance available", view.StatusText);
                Assert.True(view.IsTimerRunning);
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
                Assert.Equal("Guidance available", view.StatusText);
                count = reads;
                host.Hide();
                PumpDispatcher();
                Assert.False(view.IsTimerRunning);
                Assert.Empty(view.StatusText);
                view.Reload();
                view.SetThresholdsForTest("90", "120");
                Assert.Equal(count, reads);
                Assert.Empty(view.StatusText);

                host.Show();
                PumpDispatcher();
                Assert.True(view.IsTimerRunning);
                Assert.Equal("Guidance available", view.StatusText);
                count = reads;
                host.Content = null;
                PumpDispatcher();
                Assert.False(view.IsTimerRunning);
                view.Reload();
                Assert.Equal(count, reads);
                Assert.Empty(view.StatusText);

                host.Content = view;
                PumpDispatcher();
                Assert.Equal("Guidance available", view.StatusText);
                view.SetOptInForTest(false);
                count = reads;
                view.Reload();
                Assert.Equal(count, reads);
                Assert.Equal("Off", view.StatusText);
            }
            finally { host.Close(); }
        });
    }

    [Fact]
    public void Actual_snapshot_kill_switch_is_not_the_simulation_switch_and_blocks_guidance()
    {
        RunSta(() =>
        {
            var state = Snapshot(Samples(90, 90, 90)) with { KillSwitch = true };
            var window = new AutomationSimulationWindow(new AutomationLocalization(CultureInfo.GetCultureInfo("en")),
                () => new LocalCpuGuidanceSource(state, "connected"), () => Now);
            try
            {
                window.Show();
                PumpDispatcher();
                var view = Assert.IsType<LocalAutomationCpuGuidanceView>(window.LiveGuidance);
                view.SetOptInForTest(true);
                Assert.Equal("Unavailable", view.StatusText);
                Assert.Contains("main switch", view.ReasonText);
                Assert.True(window.KillSwitchActive);
                Assert.Equal(0, window.AdapterExecuteCallCount);
                state = state with { KillSwitch = false };
                view.Reload();
                Assert.Equal("Guidance available", view.StatusText);
                Assert.True(window.KillSwitchActive);
                Assert.Equal(0, window.AdapterExecuteCallCount);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Clock_provider_exception_and_reentrant_close_fail_closed()
    {
        RunSta(() =>
        {
            var shouldThrow = false;
            var shouldClose = false;
            Window? host = null;
            var view = CreateView(() =>
            {
                if (shouldClose) host!.Close();
                return new LocalCpuGuidanceSource(Snapshot(Samples(90, 90, 90)), "connected");
            }, () => shouldThrow ? throw new InvalidOperationException("clock failure") : Now);
            host = Host(view);
            try
            {
                view.SetOptInForTest(true);
                Assert.Equal("Guidance available", view.StatusText);
                shouldThrow = true;
                view.Reload();
                Assert.Equal("Unavailable", view.StatusText);
                Assert.DoesNotContain("clock failure", view.ReasonText, StringComparison.Ordinal);
                shouldThrow = false;
                shouldClose = true;
                view.Reload();
                Assert.True(view.IsStopped);
                Assert.Empty(view.StatusText);
                Assert.False(view.IsTimerRunning);
            }
            finally { if (!view.IsStopped) host.Close(); }
        });
    }

    [Fact]
    public void Close_stops_timer_and_ignores_later_reloads()
    {
        RunSta(() =>
        {
            var view = CreateView(() => new LocalCpuGuidanceSource(Snapshot(Samples(90, 90, 90)), "connected"), () => Now);
            var host = Host(view);
            view.SetOptInForTest(true);
            Assert.Equal("Guidance available", view.StatusText);

            host.Close();

            Assert.True(view.IsStopped);
            Assert.False(view.IsTimerRunning);
            Assert.Equal(string.Empty, view.StatusText);
            Assert.Equal(string.Empty, view.ReasonText);

            view.Reload();
            view.SetOptInForTest(true);
            Assert.Equal(string.Empty, view.StatusText);
        });
    }

    [Fact]
    public void Simulation_window_without_a_live_source_hides_the_live_panel_and_keeps_gates()
    {
        RunSta(() =>
        {
            var window = new AutomationSimulationWindow(new AutomationLocalization(CultureInfo.GetCultureInfo("en")));
            try
            {
                window.Show();
                PumpDispatcher();
                Assert.False(window.HasLiveGuidance);
                var hostControl = Assert.IsType<ContentControl>(window.FindName("LiveGuidanceHost"));
                Assert.Equal(Visibility.Collapsed, hostControl.Visibility);
                Assert.True(window.KillSwitchActive);
                Assert.False(window.IsCreatePreviewEnabled);
                Assert.False(window.IsConfirmEnabled);
                Assert.False(window.IsExecuteEnabled);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Simulation_window_with_a_live_source_shows_separate_panel_and_keeps_synthetic_gates()
    {
        RunSta(() =>
        {
            var window = new AutomationSimulationWindow(
                new AutomationLocalization(CultureInfo.GetCultureInfo("en")),
                () => new LocalCpuGuidanceSource(Snapshot(Samples(90, 90, 90)), "connected"),
                () => Now);
            try
            {
                window.Show();
                PumpDispatcher();
                Assert.True(window.HasLiveGuidance);
                var hostControl = Assert.IsType<ContentControl>(window.FindName("LiveGuidanceHost"));
                var view = Assert.IsType<LocalAutomationCpuGuidanceView>(hostControl.Content);
                Assert.Contains("read-only", view.HeaderText, StringComparison.OrdinalIgnoreCase);
                Assert.False(view.IsOptedIn);

                Assert.True(window.KillSwitchActive);
                Assert.False(window.IsCreatePreviewEnabled);
                Assert.False(window.IsConfirmEnabled);
                Assert.Contains("No active preview", Text(window, "PreviewStatusText"), StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData("en", "Live CPU guidance", "Off", "Guidance available", "one-minute minima", "Unavailable")]
    [InlineData("cs-CZ", "Živé doporučení pro CPU", "Vypnuto", "Doporučení k dispozici", "minutových minim", "Nedostupné")]
    [InlineData("de", "Live-CPU-Hinweis", "Aus", "Hinweis verfügbar", "Minutenminima", "Nicht verfügbar")]
    public void Title_and_status_are_localized(string language, string titleFragment, string offStatus, string eligible, string coverage, string blocked)
    {
        RunSta(() =>
        {
            var view = new LocalAutomationCpuGuidanceView(
                new AutomationLocalization(CultureInfo.GetCultureInfo(language)),
                () => new LocalCpuGuidanceSource(Snapshot(Samples(90, 90, 90)), "connected"),
                () => Now);
            var host = Host(view);
            try
            {
                Assert.Contains(titleFragment, view.HeaderText, StringComparison.Ordinal);
                Assert.Equal(offStatus, view.StatusText);
                Assert.Equal(string.Empty, view.CoverageText);
                view.SetOptInForTest(true);
                Assert.Equal(eligible, view.StatusText);
                Assert.Contains(coverage, view.CoverageText, StringComparison.Ordinal);
                Assert.DoesNotContain("observed_trailing_minima", view.ReasonText, StringComparison.Ordinal);
                view.SetThresholdsForTest("NaN", "120");
                Assert.Equal(blocked, view.StatusText);
                Assert.DoesNotContain("invalid_config", view.ReasonText, StringComparison.Ordinal);
                Assert.Empty(view.CoverageText);
            }
            finally
            {
                host.Close();
            }
        });
    }

    private static LocalAutomationCpuGuidanceView CreateView(Func<LocalCpuGuidanceSource> source, Func<DateTimeOffset> now) =>
        new(new AutomationLocalization(CultureInfo.GetCultureInfo("en")), source, now);

    private static Window Host(LocalAutomationCpuGuidanceView view)
    {
        var window = new Window { Content = view, Width = 400, Height = 600 };
        window.Closed += (_, _) => view.Stop();
        window.Show();
        PumpDispatcher();
        return window;
    }

    private static string Text(Window window, string name) =>
        Assert.IsType<TextBlock>(window.FindName(name)).Text;

    private static DashboardSnapshot Snapshot(IReadOnlyList<ViewMetric> recent, DateTimeOffset? at = null)
    {
        var cpu = recent[^1];
        var state = new ViewDataState("GetSystemTimes", cpu.AtUtc, "available", null);
        return new DashboardSnapshot(at ?? Now, "Confirmation", false, false, cpu, null, null,
            [], [], [], 1, [], [], recent, [])
        {
            DataState = new ViewOverviewData(state, state, state, state, state, state, state)
        };
    }

    private static ViewMetric[] Samples(params double[] values) => SamplesAt(Now, values);

    private static ViewMetric[] SamplesAt(DateTimeOffset at, params double[] values) =>
        values.Select((value, index) =>
            new ViewMetric(at - TimeSpan.FromMinutes(values.Length - 1 - index), value)).ToArray();

    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void RunSta(Action action) =>
        StaTest.RunAsync(action, TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();

    private sealed class MutableSource
    {
        public MutableSource(LocalCpuGuidanceSource source) => Source = source;
        public LocalCpuGuidanceSource Source { get; set; }
    }
}
