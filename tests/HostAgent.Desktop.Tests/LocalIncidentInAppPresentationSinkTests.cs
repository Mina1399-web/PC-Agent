using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using HostAgent.Core.Dashboard;
using HostAgent.Desktop;
using HostAgent.NotificationCenter.Models;
using HostAgent.NotificationCenter.Persistence;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class LocalIncidentInAppPresentationSinkTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly ViewDataState Available = new("collector", Now, "available", null);
    private static readonly string IncidentA = Id(1);

    [Fact]
    public Task Visible_surface_inserts_exact_acknowledged_row_without_user_seen_or_delivery_claim() =>
        StaTest.RunAsync(() =>
    {
        var history = new StackPanel();
        var surface = Surface(history);
        var snapshot = Snapshot(Incident(IncidentA, Now.AddSeconds(-10)));
        var preferences = EnabledPreferences();
        var sink = Sink(surface, history, snapshot, preferences);
        using var visible = Show(surface);
        var request = new LocalIncidentPresentationRequest(
            LocalIncidentNotificationAdapter.Evaluate(snapshot, true, preferences, Now, Now).Candidates[0],
            1);

        var acknowledgement = sink.Present(request);

        Assert.NotNull(acknowledgement);
        Assert.Equal(LocalIncidentPresentationAckOutcome.Presented, acknowledgement!.Outcome);
        Assert.Equal(request.Candidate, acknowledgement.AcknowledgedCandidate);
        Assert.Equal(request.Sequence, acknowledgement.AttemptSequence);
        Assert.True(LocalIncidentPresentationAcknowledgement.IsValidDedupIdentity(acknowledgement.DedupIdentity));
        var row = Assert.IsType<TextBlock>(Assert.Single(history.Children));
        Assert.Contains("High", row.Text);
        Assert.Contains("Low disk space", row.Text);
        Assert.DoesNotContain(IncidentA, row.Text);
        Assert.DoesNotContain("disk_capacity", row.Text);
        Assert.Contains("not a claim that you read it", row.Text);
        Assert.DoesNotContain("sent elsewhere", row.Text, StringComparison.OrdinalIgnoreCase);
        GC.KeepAlive(visible);
    });

    [Fact]
    public Task Offscreen_row_does_not_consume_candidate_and_presents_once_after_scrolling_into_view() =>
        StaTest.RunAsync(() =>
        {
            var history = new StackPanel();
            var surface = new Grid { Width = 600, Height = 100 };
            surface.Children.Add(history);
            var content = new StackPanel();
            content.Children.Add(new Border { Height = 500 });
            content.Children.Add(surface);
            var scroll = new ScrollViewer
            {
                Width = 640,
                Height = 260,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = content
            };
            var window = new Window
            {
                Content = scroll,
                Width = 700,
                Height = 380,
                ShowInTaskbar = false
            };
            window.Show();
            Drain();
            try
            {
                scroll.ScrollToVerticalOffset(0);
                Drain();
                Assert.True(surface.IsVisible);

                var snapshot = Snapshot(Incident(IncidentA, Now.AddSeconds(-10)));
                var preferences = EnabledPreferences();
                var sink = Sink(surface, history, snapshot, preferences);
                var coordinator = new LocalIncidentPresentationCoordinator(sink, new FakeClock(Now));

                var offscreen = coordinator.Present(snapshot, true, preferences, Now);

                Assert.Empty(offscreen.Receipts);
                Assert.Contains(LocalIncidentPresentationCoordinator.SinkNotVisible, offscreen.RejectionReasons);
                Assert.Empty(coordinator.SessionReceipts);
                Assert.Empty(history.Children);
                Assert.Equal(0, sink.SessionEntryCount);

                scroll.ScrollToVerticalOffset(scroll.ScrollableHeight);
                Drain();

                var visible = coordinator.Present(snapshot, true, preferences, Now);

                var receipt = Assert.Single(visible.Receipts);
                Assert.Equal(LocalIncidentPresentationReceiptStatus.Presented, receipt.Status);
                Assert.Single(coordinator.SessionReceipts);
                Assert.Single(history.Children);
                Assert.Equal(1, sink.SessionEntryCount);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Partially_visible_row_keeps_candidate_one_shot_as_uncertain() => StaTest.RunAsync(() =>
    {
        var history = new StackPanel();
        var surface = Surface(history);
        var content = new StackPanel();
        content.Children.Add(new Border { Height = 500 });
        content.Children.Add(surface);
        var scroll = new ScrollViewer
        {
            Width = 640,
            Height = 260,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = content
        };
        var window = new Window { Content = scroll, Width = 700, Height = 380, ShowInTaskbar = false };
        window.Show();
        Drain();
        try
        {
            scroll.ScrollToVerticalOffset(250);
            Drain();
            var snapshot = Snapshot(Incident(IncidentA, Now.AddSeconds(-10)));
            var preferences = EnabledPreferences();
            var sink = Sink(surface, history, snapshot, preferences);
            var coordinator = new LocalIncidentPresentationCoordinator(sink, new FakeClock(Now));

            var partiallyVisible = coordinator.Present(snapshot, true, preferences, Now);

            var uncertain = Assert.Single(partiallyVisible.Receipts);
            Assert.Equal(LocalIncidentPresentationReceiptStatus.Uncertain, uncertain.Status);
            Assert.Equal(LocalIncidentPresentationCoordinator.SinkUnavailable, uncertain.Reason);
            Assert.Empty(history.Children);
            Assert.Equal(0, sink.SessionEntryCount);

            scroll.ScrollToVerticalOffset(scroll.ScrollableHeight);
            Drain();

            var afterScroll = coordinator.Present(snapshot, true, preferences, Now);
            var suppressed = Assert.Single(afterScroll.Receipts);
            Assert.Equal(LocalIncidentPresentationReceiptStatus.Suppressed, suppressed.Status);
            Assert.Equal(LocalIncidentPresentationCoordinator.DuplicateCandidate, suppressed.Reason);
            Assert.Empty(history.Children);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Duplicate_candidate_is_suppressed_and_never_inserted_twice() => StaTest.RunAsync(() =>
    {
        var history = new StackPanel();
        var surface = Surface(history);
        var snapshot = Snapshot(Incident(IncidentA, Now.AddSeconds(-10)));
        var sink = Sink(surface, history, snapshot, EnabledPreferences());
        using var visible = Show(surface);
        var coordinator = new LocalIncidentPresentationCoordinator(sink, new FakeClock(Now));

        var first = coordinator.Present(snapshot, true, EnabledPreferences(), Now);
        var second = coordinator.Present(snapshot, true, EnabledPreferences(), Now);

        Assert.Equal(LocalIncidentPresentationReceiptStatus.Presented, Assert.Single(first.Receipts).Status);
        var suppressed = Assert.Single(second.Receipts);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Suppressed, suppressed.Status);
        Assert.Equal(LocalIncidentPresentationCoordinator.DuplicateCandidate, suppressed.Reason);
        Assert.Single(history.Children);
        Assert.Single(coordinator.SessionReceipts);
        GC.KeepAlive(visible);
    });

    [Fact]
    public Task Disabled_missing_stale_and_late_evidence_never_calls_the_sink() => StaTest.RunAsync(() =>
    {
        var history = new StackPanel();
        var surface = Surface(history);
        var snapshot = Snapshot(Incident(IncidentA, Now.AddSeconds(-10)));
        var sink = new CountingSink(Sink(surface, history, snapshot, EnabledPreferences()));
        using var visible = Show(surface);
        var coordinator = new LocalIncidentPresentationCoordinator(sink, new FakeClock(Now));

        var disabled = coordinator.Present(snapshot, true, DisabledPreferences(2), Now);
        var missing = coordinator.Present(snapshot, true, null, Now);
        var staleSnapshot = coordinator.Present(
            Snapshot(Incident(IncidentA, Now.AddMinutes(-5))),
            true,
            EnabledPreferences(3),
            Now);
        var stalePreference = coordinator.Present(snapshot, true, EnabledPreferences(4), Now.AddMinutes(-5));

        Assert.Empty(sink.Requests);
        Assert.Contains(LocalIncidentNotificationAdapter.LocalInAppDisabled, disabled.RejectionReasons);
        Assert.Contains(LocalIncidentNotificationAdapter.PreferencesMissing, missing.RejectionReasons);
        Assert.Contains(staleSnapshot.DeniedIncidents, denial => denial.Reason == LocalIncidentNotificationAdapter.IncidentStale);
        Assert.Contains(LocalIncidentNotificationAdapter.PreferenceStale, stalePreference.RejectionReasons);
        Assert.Empty(history.Children);
        GC.KeepAlive(visible);
    });

    [Fact]
    public Task Cross_thread_presentation_fails_closed_without_inserting_a_row() => StaTest.RunAsync(async () =>
    {
        var history = new StackPanel();
        var surface = Surface(history);
        var snapshot = Snapshot(Incident(IncidentA, Now.AddSeconds(-10)));
        var preferences = EnabledPreferences();
        var sink = Sink(surface, history, snapshot, preferences);
        var view = new LocalIncidentNotificationView(() => Now);
        using var visible = Show(surface);

        var result = await Task.Run(() => sink.Present(new LocalIncidentPresentationRequest(
            LocalIncidentNotificationAdapter.Evaluate(snapshot, true, preferences, Now, Now).Candidates[0], 1)));

        Assert.Equal(LocalIncidentPresentationAckOutcome.Unavailable, result!.Outcome);
        Assert.Empty(history.Children);
        GC.KeepAlive(visible);
        GC.KeepAlive(view);
    });

    [Fact]
    public Task Disconnect_hidden_and_minimized_surfaces_reject_without_acknowledgement_or_rows() => StaTest.RunAsync(() =>
    {
        var history = new StackPanel();
        var surface = Surface(history);
        var snapshot = Snapshot(Incident(IncidentA, Now.AddSeconds(-10)));
        var preferences = EnabledPreferences();
        var sink = Sink(surface, history, snapshot, preferences);
        using var visible = Show(surface);
        var candidate = LocalIncidentNotificationAdapter.Evaluate(snapshot, true, preferences, Now, Now).Candidates[0];

        visible.Window.Hide();
        var hidden = sink.Present(new LocalIncidentPresentationRequest(candidate, 1));
        Assert.Equal(LocalIncidentPresentationAckOutcome.Rejected, hidden!.Outcome);
        Assert.Empty(history.Children);

        visible.Window.Show();
        visible.Window.WindowState = WindowState.Minimized;
        var minimized = sink.Present(new LocalIncidentPresentationRequest(candidate, 2));
        Assert.Equal(LocalIncidentPresentationAckOutcome.Rejected, minimized!.Outcome);
        Assert.Empty(history.Children);

        visible.Window.WindowState = WindowState.Normal;
        var disconnected = new CountingSink(Sink(surface, history, snapshot, preferences));
        var coordinator = new LocalIncidentPresentationCoordinator(disconnected, new FakeClock(Now));
        var result = coordinator.Present(snapshot, false, preferences, Now);
        Assert.Empty(disconnected.Requests);
        Assert.Contains(LocalIncidentNotificationAdapter.SnapshotDisconnected, result.RejectionReasons);
        Assert.Empty(history.Children);
    });

    [Fact]
    public Task Uncertain_sink_is_recorded_as_uncertain_and_never_as_presented() => StaTest.RunAsync(() =>
    {
        var history = new StackPanel();
        var surface = Surface(history);
        var snapshot = Snapshot(Incident(IncidentA, Now.AddSeconds(-10)));
        var preferences = EnabledPreferences();
        var inner = Sink(surface, history, snapshot, preferences);
        var sink = new DelegateSink(inner,
            request => new(LocalIncidentPresentationAckOutcome.Unavailable, request.Candidate, null, request.Sequence));
        using var visible = Show(surface);
        var coordinator = new LocalIncidentPresentationCoordinator(sink, new FakeClock(Now));

        var result = coordinator.Present(snapshot, true, preferences, Now);

        var receipt = Assert.Single(result.Receipts);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Uncertain, receipt.Status);
        Assert.Equal(LocalIncidentPresentationCoordinator.SinkUnavailable, receipt.Reason);
        Assert.False(receipt.IsPresentationAcknowledged);
        Assert.IsType<TextBlock>(Assert.Single(history.Children));
        inner.ApplyReceipt(receipt);
        var row = Assert.IsType<TextBlock>(Assert.Single(history.Children));
        Assert.Contains("Presentation uncertain", row.Text);
        Assert.DoesNotContain("Acknowledged in this panel", row.Text);
        GC.KeepAlive(visible);
    });

    [Fact]
    public Task Lost_surface_after_insertion_removes_the_row_and_is_never_acknowledged() => StaTest.RunAsync(() =>
    {
        var history = new StackPanel();
        var surface = new Grid { Width = 600, Height = 400 };
        surface.Children.Add(history);
        var snapshot = Snapshot(Incident(IncidentA, Now.AddSeconds(-10)));
        var preferences = EnabledPreferences();
        var sink = new LocalIncidentInAppPresentationSink(
            surface,
            history,
            () => Now,
            () => new LocalIncidentInAppPresentationEvidence(snapshot, preferences, Now),
            FormatFixtureEntry,
            () => true,
            () => Guid.NewGuid().ToString("N"),
            () => history.Children.Clear());
        using var visible = Show(surface);
        var candidate = LocalIncidentNotificationAdapter.Evaluate(snapshot, true, preferences, Now, Now).Candidates[0];

        var acknowledgement = sink.Present(new LocalIncidentPresentationRequest(candidate, 1));

        Assert.Equal(LocalIncidentPresentationAckOutcome.Unavailable, acknowledgement!.Outcome);
        Assert.Empty(history.Children);
        Assert.Equal(0, sink.SessionEntryCount);
        Assert.Equal(LocalIncidentPresentationAckOutcome.Rejected,
            sink.Present(new LocalIncidentPresentationRequest(candidate, 1))!.Outcome);
        GC.KeepAlive(visible);
    });

    [Fact]
    public Task Exact_receipt_links_the_acknowledged_attempt_to_the_rendered_row() => StaTest.RunAsync(async () =>
    {
        var history = new StackPanel();
        var surface = Surface(history);
        var snapshot = Snapshot(Incident(IncidentA, Now.AddSeconds(-10)));
        var preferences = EnabledPreferences();
        var sink = Sink(surface, history, snapshot, preferences);
        using var visible = Show(surface);
        var coordinator = new LocalIncidentPresentationCoordinator(sink, new FakeClock(Now));

        var result = coordinator.Present(snapshot, true, preferences, Now);

        var receipt = Assert.Single(result.Receipts);
        Assert.Equal(LocalIncidentPresentationReceiptStatus.Presented, receipt.Status);
        Assert.True(receipt.IsPresentationAcknowledged);
        Assert.False(receipt.UserSeenClaimed);
        Assert.False(receipt.DeliveryClaimed);
        Assert.Matches("^[0-9a-f]{32}$", receipt.DedupIdentity);
        Assert.Equal(receipt.Sequence, coordinator.SessionReceipts[0].Sequence);
        await PumpUntil(() => history.Children.Count == 1);
        Assert.Single(history.Children);
        GC.KeepAlive(visible);
    });

    [Fact]
    public Task Session_history_is_bounded_and_overflow_does_not_evict_claims() => StaTest.RunAsync(() =>
    {
        var history = new StackPanel();
        var surface = new Grid { Width = 600 };
        surface.Children.Add(history);
        var scroll = new ScrollViewer
        {
            Width = 640,
            Height = 260,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = surface
        };
        var snapshot = Snapshot();
        var preferences = EnabledPreferences();
        var sink = new LocalIncidentInAppPresentationSink(
            surface,
            history,
            () => Now,
            () => new LocalIncidentInAppPresentationEvidence(snapshot, preferences, Now),
            FormatFixtureEntry,
            () => true,
            afterRowInserted: () =>
            {
                scroll.ScrollToVerticalOffset(scroll.ScrollableHeight);
                scroll.UpdateLayout();
            });
        var window = new Window { Content = scroll, Width = 700, Height = 380, ShowInTaskbar = false };
        window.Show();
        Drain();
        var coordinator = new LocalIncidentPresentationCoordinator(sink, new FakeClock(Now));

        try
        {
            for (var batch = 0; batch < LocalIncidentPresentationCoordinator.MaximumSessionReceipts / 8; batch++)
            {
                snapshot = Snapshot(Enumerable.Range(0, 8)
                    .Select(offset => Incident(Id(batch * 8 + offset + 1), Now.AddSeconds(-(batch * 8 + offset + 1))))
                    .ToArray());
                Assert.All(coordinator.Present(snapshot, true, preferences, Now).Receipts,
                    receipt => Assert.Contains(receipt.Status, new[] { LocalIncidentPresentationReceiptStatus.Presented, LocalIncidentPresentationReceiptStatus.Uncertain }));
                foreach (var receipt in coordinator.SessionReceipts) sink.ApplyReceipt(receipt);
            }

            snapshot = Snapshot(Incident(Id(10_000), Now.AddSeconds(-1)));
            var overflow = coordinator.Present(snapshot, true, preferences, Now);
            var overflowReceipt = Assert.Single(overflow.Receipts);
            Assert.Equal(LocalIncidentPresentationReceiptStatus.Suppressed, overflowReceipt.Status);
            Assert.Equal(LocalIncidentPresentationCoordinator.CapacityExhausted, overflowReceipt.Reason);
            Assert.Equal(LocalIncidentPresentationCoordinator.MaximumSessionReceipts, history.Children.Count);
            Assert.Equal(LocalIncidentPresentationCoordinator.MaximumSessionReceipts, coordinator.SessionReceipts.Count);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task View_shows_true_disconnect_reconnect_and_clears_history_on_new_session() => StaTest.RunAsync(async () =>
    {
        var source = new FakeDashboard();
        var preferences = EnabledPreferences();
        var view = new LocalIncidentNotificationView(() => source.Clock);
        var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
        window.Show();
        Drain();
        try
        {
            view.Present(source.Snapshot, true, preferences, source.Clock, Localization("en"));
            Assert.Equal(1, view.RowCount);
            await PumpUntil(() => view.SessionHistoryRowCount == 1);
            Assert.Contains("Acknowledged in this panel", view.SessionHistoryRowTexts[0]);

            view.Present(source.Snapshot, false, preferences, source.Clock, Localization("en"));
            Assert.Empty(view.RowTexts);
            Assert.Equal(1, view.SessionHistoryRowCount);

            source.Advance(31);
            view.Present(source.Snapshot, true, preferences, source.Clock, Localization("en"));
            Assert.Single(view.RowTexts);
            await PumpUntil(() => view.SessionHistoryRowCount == 1);
            Assert.Single(view.SessionPresentationReceipts);

            view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            Assert.Empty(view.RowTexts);
            Assert.Empty(view.SessionHistoryRowTexts);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Session_history_text_is_localized_without_raw_ids_paths_or_codes() => StaTest.RunAsync(async () =>
    {
        foreach (var (language, expectedHeading) in new[]
                 {
                     ("en", "Local presentation this session"),
                     ("cs-CZ", "Místní zobrazení v tomto sezení"),
                     ("de", "Lokale Anzeige in dieser Sitzung")
                 })
        {
            var source = new FakeDashboard();
            var view = new LocalIncidentNotificationView(() => source.Clock);
            var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
            window.Show();
            Drain();
            try
            {
                view.Present(source.Snapshot, true, EnabledPreferences(), source.Clock, Localization(language));
                Assert.Equal(expectedHeading, view.SessionHistoryHeadingText);
                Assert.NotEmpty(view.SessionHistoryScopeText);
                await PumpUntil(() => view.SessionHistoryRowTexts.Count == 1);
                Assert.Single(view.SessionHistoryRowTexts);
                var allText = string.Join("\n", view.SessionHistoryRowTexts);
                Assert.DoesNotContain(IncidentA, allText);
                Assert.DoesNotContain("disk_capacity", allText);
                Assert.DoesNotContain("connected", allText, StringComparison.OrdinalIgnoreCase);
            }
            finally { window.Close(); }
        }
    });

    private static LocalIncidentInAppPresentationSink Sink(
        FrameworkElement surface,
        Panel history,
        DashboardSnapshot? snapshot,
        NotificationPreferenceLoadResult? preferences) =>
        new(
            surface,
            history,
            () => Now,
            () => snapshot is null || preferences is null
                ? null
                : new LocalIncidentInAppPresentationEvidence(snapshot, preferences, Now),
            FormatFixtureEntry,
            () => true,
            () => Guid.NewGuid().ToString("N"));

    private static string FormatFixtureEntry(LocalIncidentSessionPresentationEntry entry) =>
        $"{entry.Severity} | Low disk space | {entry.State switch
        {
            LocalIncidentSessionPresentationState.Acknowledged => "Acknowledged in this panel",
            LocalIncidentSessionPresentationState.Rejected => "Rejected",
            _ => "Presentation uncertain"
        }} | not a claim that you read it";

    [Fact]
    public Task Changed_evidence_during_layout_never_acknowledges_and_sequence_cannot_retry() => StaTest.RunAsync(() =>
    {
        var history = new StackPanel();
        var surface = Surface(history);
        var snapshot = Snapshot(Incident(IncidentA, Now.AddSeconds(-10)));
        var preferences = EnabledPreferences();
        var generation = 1L;
        var sink = new LocalIncidentInAppPresentationSink(surface, history, () => Now,
            () => new(snapshot, preferences, Now, generation), FormatFixtureEntry, () => true,
            afterRowInserted: () => generation++);
        using var visible = Show(surface);
        var candidate = LocalIncidentNotificationAdapter.Evaluate(snapshot, true, preferences, Now, Now).Candidates[0];
        var request = new LocalIncidentPresentationRequest(candidate, 1);
        Assert.Equal(LocalIncidentPresentationAckOutcome.Unavailable, sink.Present(request)!.Outcome);
        Assert.Empty(history.Children);
        Assert.Equal(LocalIncidentPresentationAckOutcome.Rejected, sink.Present(request)!.Outcome);
        Assert.Empty(history.Children);
    });

    [Fact]
    public Task Clock_rollback_during_layout_never_acknowledges() => StaTest.RunAsync(() =>
    {
        var history = new StackPanel();
        var surface = Surface(history);
        var snapshot = Snapshot(Incident(IncidentA, Now.AddSeconds(-10)));
        var preferences = EnabledPreferences();
        var clock = Now;
        var sink = new LocalIncidentInAppPresentationSink(surface, history, () => clock,
            () => new(snapshot, preferences, Now), FormatFixtureEntry, () => true,
            afterRowInserted: () => clock = Now.AddSeconds(-1));
        using var visible = Show(surface);
        var candidate = LocalIncidentNotificationAdapter.Evaluate(snapshot, true, preferences, Now, Now).Candidates[0];
        Assert.Equal(LocalIncidentPresentationAckOutcome.Unavailable,
            sink.Present(new(candidate, 1))!.Outcome);
        Assert.Empty(history.Children);
    });

    private static Grid Surface(Panel history)
    {
        var surface = new Grid { Width = 600, Height = 400 };
        surface.Children.Add(history);
        return surface;
    }

    private static async Task PumpUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Yield();
            await Task.Delay(10);
        }
        Drain();
        Assert.True(condition());
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ApplicationIdle,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static TestHost Show(FrameworkElement content)
    {
        var window = new Window { Content = content, Width = 900, Height = 700, ShowInTaskbar = false };
        window.Show();
        Drain();
        return new TestHost(window);
    }

    private static DashboardSnapshot Snapshot(params ViewIncident[] incidents) =>
        new(Now, "Shadow", true, false,
            new ViewMetric(Now, 10), new ViewMetric(Now, 20), null,
            [], [], [], 0, incidents, [], [], [])
        {
            DataState = new(Available, Available, Available, Available, Available, Available, Available)
        };

    private static ViewIncident Incident(string id, DateTimeOffset atUtc) =>
        new(id, "Active", "disk_capacity", 90, "High", atUtc, 1);

    private static string Id(int value) =>
        Guid.Parse($"{value:x8}-0000-0000-0000-000000000000").ToString("N");

    private static NotificationPreferences Enabled() =>
        NotificationPreferences.DefaultOff.WithEnabled(NotificationChannel.LocalInApp, true);

    private static NotificationPreferenceLoadResult EnabledPreferences(long revision = 1) =>
        PreferencesWithTarget(LocalNotificationPreferenceStoreInitializer.CurrentUserTarget.TargetId, revision, Enabled());

    private static NotificationPreferenceLoadResult DisabledPreferences(long revision = 1) =>
        PreferencesWithTarget(LocalNotificationPreferenceStoreInitializer.CurrentUserTarget.TargetId, revision,
            NotificationPreferences.DefaultOff);

    private static NotificationPreferenceLoadResult PreferencesWithTarget(
        string targetId,
        long revision,
        NotificationPreferences preferences) =>
        new(
            true,
            PersistenceCodes.Success,
            new NotificationPreferenceTarget(targetId),
            revision,
            preferences,
            preferences);

    private static DesktopLocalization Localization(string language) =>
        new(new TranslationPreferences(language), CultureInfo.GetCultureInfo(language));

    private sealed class FakeClock(DateTimeOffset now) : ILocalIncidentPresentationClock
    {
        public DateTimeOffset UtcNow { get; } = now;
    }

    private sealed class CountingSink(ILocalIncidentPresentationSink inner) : ILocalIncidentPresentationSink
    {
        public List<LocalIncidentPresentationRequest> Requests { get; } = [];

        public LocalIncidentPresentationAcknowledgement? Present(LocalIncidentPresentationRequest request)
        {
            Requests.Add(request);
            return inner.Present(request);
        }
    }

    private sealed class DelegateSink(
        ILocalIncidentPresentationSink inner,
        Func<LocalIncidentPresentationRequest, LocalIncidentPresentationAcknowledgement> respond) :
        ILocalIncidentPresentationSink
    {
        public LocalIncidentPresentationAcknowledgement? Present(LocalIncidentPresentationRequest request)
        {
            inner.Present(request);
            return respond(request);
        }
    }

    private sealed class TestHost(Window window) : IDisposable
    {
        public Window Window { get; } = window;
        public void Dispose() => Window.Close();
    }

    private sealed class FakeDashboard
    {
        public DashboardSnapshot? Snapshot { get; set; } = LocalIncidentInAppPresentationSinkTests.Snapshot(
            LocalIncidentInAppPresentationSinkTests.Incident(IncidentA, Now.AddSeconds(-10)));
        public DateTimeOffset Clock { get; set; } = Now;
        public void Advance(int seconds)
        {
            Clock = Now.AddSeconds(seconds);
            Snapshot = LocalIncidentInAppPresentationSinkTests.Snapshot(
                LocalIncidentInAppPresentationSinkTests.Incident(IncidentA, Now.AddSeconds(-10))) with
                { GeneratedAtUtc = Clock };
        }
    }

    private sealed class TranslationPreferences(string language) : IDesktopPreferences
    {
        public string? ReadLanguage() => language;
        public void SaveLanguage(string value) { }
        public DesktopMode ReadDesktopMode() => DesktopMode.Standard;
        public void SaveDesktopMode(DesktopMode mode) { }
    }
}
