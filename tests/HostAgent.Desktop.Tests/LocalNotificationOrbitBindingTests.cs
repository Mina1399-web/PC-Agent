using System;
using System.Globalization;
using System.Linq;
using System.Threading;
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

public sealed class LocalNotificationOrbitBindingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private const string IncidentId = "11111111111111111111111111111111";

    [Theory]
    [InlineData("en", "Current local incidents")]
    [InlineData("cs-CZ", "Aktuální místní incidenty")]
    [InlineData("de", "Aktuelle lokale Vorfälle")]
    public Task Actual_source_only_and_localized_heading(string language, string heading) => StaTest.RunTaskAsync(async () =>
    {
        var source = new FakeDashboard();
        var store = new FakeStore(Record(Enabled(), 1));
        var view = CreateBoundView(store, source, language);
        using var host = Show(view);
        await PumpUntil(() => Child(view).RowCount == 1);
        Assert.Equal(heading, Child(view).HeadingText);
        var actualRows = Child(view).RowTexts;
        view.Render(Snapshot(Now, "22222222222222222222222222222222", "Critical"), Localization(language), Now);
        Assert.Equal(actualRows, Child(view).RowTexts);
        Assert.Equal(1, store.Reads);
    });

    [Fact]
    public Task Read_only_refresh_does_not_change_unsaved_draft_or_preview_and_reuses_same_snapshot() => StaTest.RunTaskAsync(async () =>
    {
        var source = new FakeDashboard();
        var store = new FakeStore(Record(Enabled(), 3));
        var view = CreateBoundView(store, source);
        using var host = Show(view);
        await PumpUntil(() => Child(view).RowCount == 1);
        Assert.False(Find<CheckBox>(view, "OrbitNotificationLocalPreference").IsChecked);
        var draft = NotificationPreferences.DefaultOff.WithEnabled(NotificationChannel.PushoverPush, true);
        Find<CheckBox>(view, "OrbitNotificationPushPreference").IsChecked = true;
        var settingsStatus = Find<TextBlock>(view, "OrbitNotificationSettingsStatusText").Text;
        // Refresh the preference independently without fabricating a newer dashboard snapshot.
        source.Clock = Now.AddSeconds(31);
        view.RequestLocalNotificationControllerRefresh();
        await PumpUntil(() => store.Reads == 2 && Child(view).RowCount == 1);
        Assert.Equal(settingsStatus, Find<TextBlock>(view, "OrbitNotificationSettingsStatusText").Text);
        Assert.True(Find<CheckBox>(view, "OrbitNotificationPushPreference").IsChecked);
        Assert.False(Find<CheckBox>(view, "OrbitNotificationLocalPreference").IsChecked);
        Assert.Equal(draft, Draft(view));
        Assert.Equal(Enabled(), store.CurrentPreferences);
        Assert.Empty(view.NotificationPreviewsForTesting);
        Assert.Equal(0, store.Writes);
        Assert.Equal(1, store.MaxConcurrentReads);
    });

    [Fact]
    public Task Disconnected_stale_invalid_revision_foreign_target_and_read_failure_fail_closed() => StaTest.RunTaskAsync(async () =>
    {
        var source = new FakeDashboard();
        var store = new FakeStore(Record(Enabled(), 2));
        var view = CreateBoundView(store, source);
        using var host = Show(view);
        await PumpUntil(() => Child(view).RowCount == 1);
        source.State = "disconnected";
        view.RequestLocalNotificationControllerRefresh();
        AssertUnavailable(view);
        Assert.Equal(1, store.Reads);
        source.State = "connected";
        // Reconnecting requires a new preference read even before the previous refresh deadline,
        // but the invalidated snapshot cannot reappear until genuine newer evidence arrives.
        view.RequestLocalNotificationControllerRefresh();
        await PumpUntil(() => store.Reads == 2 && Child(view).RowCount == 0);
        AssertUnavailable(view);
        source.Advance(31);
        store.FailRead = true;
        view.RequestLocalNotificationControllerRefresh();
        await PumpUntil(() => store.Reads == 3 && Child(view).RowCount == 0);
        for (var i = 0; i < 10; i++) view.RequestLocalNotificationControllerRefresh();
        Assert.Equal(3, store.Reads); // Failed reads cannot form a busy retry loop.
        store.FailRead = false;
        store.CurrentRecord = Record(Enabled(), 0);
        source.Advance(62);
        view.RequestLocalNotificationControllerRefresh();
        await PumpUntil(() => store.Reads == 4 && Child(view).RowCount == 0);
        AssertUnavailable(view);
        view.NotificationPreferenceTarget = new NotificationPreferenceTarget("foreign/current-user");
        Assert.Equal(4, store.Reads);
        AssertUnavailable(view);
        store.CurrentRecord = Record(Enabled(), 4);
        source.Advance(63);
        view.NotificationPreferenceTarget = LocalNotificationPreferenceStoreInitializer.CurrentUserTarget;
        await PumpUntil(() => store.Reads == 5 && Child(view).RowCount == 1);
        // A stale actual snapshot is never replaced with the Render input.
        source.Clock = source.Snapshot!.GeneratedAtUtc.AddMinutes(4);
        view.Render(Snapshot(source.Clock), Localization("en"), source.Clock);
        AssertUnavailable(view);
    });

    [Fact]
    public Task Completed_disconnect_then_quick_reconnect_requires_fresh_disabled_readback_before_any_rows() => StaTest.RunTaskAsync(async () =>
    {
        var source = new FakeDashboard();
        var store = new FakeStore(Record(Enabled(), 2));
        var view = CreateBoundView(store, source);
        using var host = Show(view);
        await PumpUntil(() => Child(view).RowCount == 1);
        // The controller briefly clears its cache during transport. This refresh actually fails.
        view.BeginLocalNotificationDashboardRefresh();
        source.State = "disconnected";
        source.Snapshot = null;
        view.RequestLocalNotificationControllerRefresh();
        AssertUnavailable(view);
        view.EndLocalNotificationDashboardRefresh();
        AssertUnavailable(view);
        Assert.Equal(1, store.Reads);
        store.CurrentRecord = Record(NotificationPreferences.DefaultOff, 3);
        using var pending = store.BlockNextRead();
        view.BeginLocalNotificationDashboardRefresh();
        source.Advance(1); // well within the original 30-second preference refresh deadline
        source.State = "connected";
        view.EndLocalNotificationDashboardRefresh();
        await pending.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, store.Reads);
        AssertUnavailable(view);
        view.RequestLocalNotificationControllerRefresh();
        AssertUnavailable(view);
        pending.Release.TrySetResult();
        await PumpUntil(() => Child(view).StatusText == "Local notifications are disabled.");
        Assert.Empty(Child(view).RowTexts);
        Assert.Equal(1, store.MaxConcurrentReads);
    });

    [Fact]
    public Task Actual_disconnect_cancels_pending_enabled_read_and_late_completion_cannot_resurrect() => StaTest.RunTaskAsync(async () =>
    {
        var source = new FakeDashboard();
        var store = new FakeStore(Record(Enabled(), 2));
        var view = CreateBoundView(store, source);
        using var host = Show(view);
        await PumpUntil(() => Child(view).RowCount == 1);
        using var oldRead = store.BlockNextRead();
        source.Advance(31);
        view.RequestLocalNotificationControllerRefresh();
        await oldRead.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        view.BeginLocalNotificationDashboardRefresh();
        source.State = "disconnected";
        source.Snapshot = null;
        view.EndLocalNotificationDashboardRefresh();
        // Cancellation is immediate, but the in-flight slot stays occupied until the actual
        // old store operation returns, even if it ignores cancellation.
        await oldRead.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(1));
        AssertUnavailable(view);
        store.CurrentRecord = Record(NotificationPreferences.DefaultOff, 3);
        using var newRead = store.BlockNextRead();
        view.BeginLocalNotificationDashboardRefresh();
        source.Advance(32);
        source.State = "connected";
        view.EndLocalNotificationDashboardRefresh();
        Assert.Equal(2, store.Reads);
        AssertUnavailable(view);
        oldRead.Release.TrySetResult(); // captured enabled revision 2 returned after reconnect
        await newRead.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(3, store.Reads);
        AssertUnavailable(view);
        newRead.Release.TrySetResult();
        await PumpUntil(() => Child(view).StatusText == "Local notifications are disabled.");
        Assert.Empty(Child(view).RowTexts);
        Assert.Equal(1, store.MaxConcurrentReads);
    });

    [Fact]
    public Task Ordinary_successful_controller_refresh_is_only_a_temporary_gap_and_does_not_reread_preferences() => StaTest.RunTaskAsync(async () =>
    {
        var source = new FakeDashboard();
        var store = new FakeStore(Record(Enabled(), 2));
        var view = CreateBoundView(store, source);
        using var host = Show(view);
        await PumpUntil(() => Child(view).RowCount == 1);
        view.BeginLocalNotificationDashboardRefresh();
        source.State = "disconnected";
        source.Snapshot = null;
        view.RequestLocalNotificationControllerRefresh();
        AssertUnavailable(view);
        Assert.Equal(1, store.Reads);
        source.Advance(1);
        source.State = "connected";
        view.EndLocalNotificationDashboardRefresh();
        await PumpUntil(() => Child(view).RowCount == 1);
        Assert.Equal(1, store.Reads);
        // A preference read already in flight may also complete through a normal transport gap;
        // unlike a real disconnect the completion is not cancelled or needlessly repeated.
        using var pending = store.BlockNextRead();
        source.Advance(31);
        view.RequestLocalNotificationControllerRefresh();
        await pending.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        view.BeginLocalNotificationDashboardRefresh();
        source.State = "disconnected";
        source.Snapshot = null;
        view.RequestLocalNotificationControllerRefresh();
        Assert.False(pending.Canceled.Task.IsCompleted);
        pending.Release.TrySetResult();
        await PumpUntil(() => store.ActiveReads == 0);
        AssertUnavailable(view);
        source.Advance(32);
        source.State = "connected";
        view.EndLocalNotificationDashboardRefresh();
        await PumpUntil(() => Child(view).RowCount == 1);
        Assert.Equal(2, store.Reads);
        Assert.Equal(1, store.MaxConcurrentReads);
    });

    [Fact]
    public Task Commit_suspends_reads_and_success_requires_independent_fresh_load_failure_stays_closed() => StaTest.RunTaskAsync(async () =>
    {
        var source = new FakeDashboard();
        var store = new FakeStore(Record(Enabled(), 2));
        var view = CreateBoundView(store, source);
        using var host = Show(view);
        await PumpUntil(() => Child(view).RowCount == 1);
        store.CurrentRecord = Record(NotificationPreferences.DefaultOff, 3);
        using var pending = store.BlockNextRead();
        view.InvalidateLocalNotificationOnCommitStart();
        AssertUnavailable(view);
        source.Advance(31);
        view.RequestLocalNotificationControllerRefresh();
        Assert.Equal(1, store.Reads); // no speculative read during commit
        view.OnLocalNotificationSaveSucceeded();
        await pending.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        AssertUnavailable(view);
        pending.Release.TrySetResult();
        await PumpUntil(() => Child(view).StatusText == "Local notifications are disabled.");
        Assert.Equal(2, store.Reads);
        view.OnLocalNotificationSaveFailedOrUncertain();
        source.Advance(62);
        store.CurrentRecord = Record(Enabled(), 4);
        view.RequestLocalNotificationControllerRefresh();
        AssertUnavailable(view);
        Assert.Equal(2, store.Reads);
        view.OnLocalNotificationSaveSucceeded();
        await PumpUntil(() => Child(view).RowCount == 1 && store.Reads == 3);
        Assert.Equal(0, store.Writes);
    });

    [Fact]
    public Task Lower_or_conflicting_revision_and_clock_rollback_remain_closed_until_new_evidence() => StaTest.RunTaskAsync(async () =>
    {
        var source = new FakeDashboard();
        var store = new FakeStore(Record(Enabled(), 5));
        var view = CreateBoundView(store, source);
        using var host = Show(view);
        await PumpUntil(() => Child(view).RowCount == 1);
        source.Advance(31);
        store.CurrentRecord = Record(Enabled(), 4);
        view.RequestLocalNotificationControllerRefresh();
        await PumpUntil(() => store.Reads == 2 && Child(view).RowCount == 0);
        AssertUnavailable(view);
        source.Advance(62);
        store.CurrentRecord = Record(NotificationPreferences.DefaultOff, 5);
        view.RequestLocalNotificationControllerRefresh();
        await PumpUntil(() => store.Reads == 3 && Child(view).RowCount == 0);
        AssertUnavailable(view);
        source.Advance(93);
        store.CurrentRecord = Record(Enabled(), 5);
        view.RequestLocalNotificationControllerRefresh();
        await PumpUntil(() => store.Reads == 4 && Child(view).RowCount == 0);
        AssertUnavailable(view); // conflicting same revision cannot recover
        source.Advance(124);
        store.CurrentRecord = Record(Enabled(), 6);
        view.RequestLocalNotificationControllerRefresh();
        await PumpUntil(() => store.Reads == 5 && Child(view).RowCount == 1);
        source.Clock = Now.AddSeconds(120);
        view.RequestLocalNotificationControllerRefresh();
        AssertUnavailable(view);
        Assert.Equal(5, store.Reads);
        source.Advance(125);
        view.RequestLocalNotificationControllerRefresh();
        await PumpUntil(() => Child(view).RowCount == 1 && store.Reads == 6);
    });

    [Fact]
    public Task Hidden_minimized_and_unloaded_clear_and_late_completion_cannot_repopulate() => StaTest.RunTaskAsync(async () =>
    {
        var source = new FakeDashboard();
        var store = new FakeStore(Record(Enabled(), 2));
        var view = CreateBoundView(store, source);
        using var host = Show(view);
        await PumpUntil(() => Child(view).RowCount == 1);
        using var pending = store.BlockNextRead();
        source.Advance(31);
        view.RequestLocalNotificationControllerRefresh();
        await pending.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        host.Window.Hide();
        pending.Release.TrySetResult();
        await PumpUntil(() => store.ActiveReads == 0);
        Assert.Empty(Child(view).RowTexts);
        Assert.False(Child(view).RefreshTimerEnabled);
        Assert.Equal(2, store.Reads);
        source.Advance(32);
        host.Window.Show();
        await PumpUntil(() => Child(view).RowCount == 1 && store.Reads == 3,
            () => $"Visible={view.IsVisible} loaded={view.IsLoaded} child={Child(view).IsVisible}, reads={store.Reads}, status={Child(view).StatusText}");
        host.Window.WindowState = WindowState.Minimized;
        await PumpUntil(() => Child(view).RowCount == 0 && !Child(view).RefreshTimerEnabled);
        Assert.Equal(3, store.Reads);
        source.Advance(33);
        host.Window.WindowState = WindowState.Normal;
        await PumpUntil(() => Child(view).RowCount == 1 && store.Reads == 4);
        var child = Child(view);
        host.Window.Content = null;
        await PumpUntil(() => !view.IsLoaded);
        Assert.Empty(child.RowTexts);
        Assert.False(child.RefreshTimerEnabled);
        view.RequestLocalNotificationControllerRefresh();
        Assert.Equal(4, store.Reads);
    });

    [Fact]
    public Task Inflight_is_single_even_after_target_or_coordinator_change_and_ignores_old_result() => StaTest.RunTaskAsync(async () =>
    {
        var source = new FakeDashboard();
        var original = new FakeStore(Record(Enabled(), 2));
        var replacement = new FakeStore(Record(NotificationPreferences.DefaultOff, 3));
        var view = CreateBoundView(original, source);
        using var host = Show(view);
        await PumpUntil(() => Child(view).RowCount == 1);
        using var pending = original.BlockNextRead();
        source.Advance(31);
        view.RequestLocalNotificationControllerRefresh();
        await pending.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        view.RequestLocalNotificationControllerRefresh();
        view.NotificationPreferenceTarget = new NotificationPreferenceTarget("foreign/current-user");
        view.NotificationPreferencePersistence = new NotificationPreferenceCoordinator(replacement);
        view.NotificationPreferenceTarget = LocalNotificationPreferenceStoreInitializer.CurrentUserTarget;
        AssertUnavailable(view);
        Assert.Equal(2, original.Reads);
        Assert.Equal(0, replacement.Reads); // cancellation does not release the actual in-flight slot
        pending.Release.TrySetResult();
        await PumpUntil(() => replacement.Reads == 1 && Child(view).StatusText == "Local notifications are disabled.");
        Assert.Equal(1, original.MaxConcurrentReads);
        Assert.Equal(0, original.ActiveReads);
        Assert.Empty(Child(view).RowTexts);
    });

    [Fact]
    public Task Overlong_read_cancels_without_overlapping_or_accepting_late_response() => StaTest.RunTaskAsync(async () =>
    {
        var source = new FakeDashboard();
        var store = new FakeStore(Record(Enabled(), 2));
        var view = CreateBoundView(store, source);
        using var host = Show(view);
        await PumpUntil(() => Child(view).RowCount == 1);
        using var pending = store.BlockNextRead();
        source.Advance(31);
        view.RequestLocalNotificationControllerRefresh();
        await pending.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await pending.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(8));
        source.Advance(62);
        view.RequestLocalNotificationControllerRefresh();
        Assert.Equal(2, store.Reads);
        AssertUnavailable(view);
        store.CurrentRecord = Record(NotificationPreferences.DefaultOff, 3);
        pending.Release.TrySetResult();
        await PumpUntil(() => store.Reads == 3 && Child(view).StatusText == "Local notifications are disabled.");
        Assert.Equal(1, store.MaxConcurrentReads);
    });

    private static SituationSubsystemView CreateBoundView(FakeStore store, FakeDashboard source, string language = "en")
    {
        var view = new SituationSubsystemView
        {
            NotificationPreferenceTarget = LocalNotificationPreferenceStoreInitializer.CurrentUserTarget,
            NotificationPreferencePersistence = new NotificationPreferenceCoordinator(store),
            LocalNotificationSnapshotSource = () => source.Snapshot,
            LocalNotificationStateSource = () => source.State,
            LocalNotificationClock = () => source.Clock,
            LocalNotificationClosing = () => false
        };
        view.Render(source.Snapshot, Localization(language), source.Clock);
        return view;
    }

    private static TestHost Show(SituationSubsystemView view)
    {
        var window = new Window { Content = view, Width = 900, Height = 700, ShowInTaskbar = false };
        window.Show();
        Drain();
        return new TestHost(window);
    }

    private static LocalIncidentNotificationView Child(SituationSubsystemView view) =>
        Assert.IsType<LocalIncidentNotificationView>(
            Assert.Single(Find<StackPanel>(view, "OrbitLocalIncidentNotificationHost").Children));

    private static void AssertUnavailable(SituationSubsystemView view)
    {
        Assert.Empty(Child(view).RowTexts);
        Assert.Equal("Current local incident data is unavailable.", Child(view).StatusText);
        Assert.False(Child(view).RefreshTimerEnabled);
    }

    private static T Find<T>(SituationSubsystemView view, string name) where T : class =>
        Assert.IsAssignableFrom<T>(view.FindName(name));

    private static NotificationPreferences Draft(SituationSubsystemView view) => NotificationPreferences.DefaultOff
        .WithEnabled(NotificationChannel.LocalInApp, Find<CheckBox>(view, "OrbitNotificationLocalPreference").IsChecked == true)
        .WithEnabled(NotificationChannel.PushoverPush, Find<CheckBox>(view, "OrbitNotificationPushPreference").IsChecked == true)
        .WithEnabled(NotificationChannel.Heartbeat, Find<CheckBox>(view, "OrbitNotificationHeartbeatPreference").IsChecked == true);

    private static DesktopLocalization Localization(string language) => new(new TranslationPreferences(language), CultureInfo.GetCultureInfo(language));

    private static DashboardSnapshot Snapshot(DateTimeOffset at, string incidentId = IncidentId, string severity = "High")
    {
        var available = new ViewDataState("collector", at, "available", null);
        return new DashboardSnapshot(at, "Shadow", true, false,
            new ViewMetric(at, 10), new ViewMetric(at, 20), null,
            [], [], [], 0,
            [new(incidentId, "Active", "disk_capacity", 90, severity, at.AddSeconds(-10), 1)],
            [], [], [])
        {
            DataState = new(available, available, available, available, available, available, available)
        };
    }

    private static NotificationPreferences Enabled() => NotificationPreferences.DefaultOff.WithEnabled(NotificationChannel.LocalInApp, true);
    private static NotificationPreferenceRecord Record(NotificationPreferences preferences, long revision) =>
        new(LocalNotificationPreferenceStoreInitializer.CurrentUserTarget, revision, NotificationPreferencesCodec.Serialize(preferences).Bytes);

    private static async Task PumpUntil(Func<bool> condition, Func<string>? diagnostic = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline) { Drain(); await Task.Delay(10); }
        // Drain queued completion presentation before returning even when a read completed synchronously.
        Drain();
        Assert.True(condition(), diagnostic?.Invoke());
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private sealed class FakeDashboard
    {
        public DashboardSnapshot? Snapshot { get; set; } = LocalNotificationOrbitBindingTests.Snapshot(Now);
        public DateTimeOffset Clock { get; set; } = Now;
        public string State { get; set; } = "connected";
        public void Advance(int seconds)
        {
            Clock = Now.AddSeconds(seconds);
            Snapshot = LocalNotificationOrbitBindingTests.Snapshot(Clock);
        }
    }

    private sealed class TestHost(Window window) : IDisposable
    {
        public Window Window { get; } = window;
        public void Dispose() => Window.Close();
    }

    private sealed class PendingRead : IDisposable
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose() => Release.TrySetResult();
    }

    private sealed class FakeStore(NotificationPreferenceRecord? initialRecord) : INotificationPreferenceStore
    {
        private PendingRead? _nextRead;
        public int Reads { get; private set; }
        public int Writes { get; private set; }
        public int ActiveReads { get; private set; }
        public int MaxConcurrentReads { get; private set; }
        public NotificationPreferenceRecord? CurrentRecord { get; set; } = initialRecord;
        public NotificationPreferences? CurrentPreferences => CurrentRecord is null ? null : NotificationPreferencesCodec.Decode(CurrentRecord.Bytes).Preferences;
        public bool FailRead { get; set; }
        public PendingRead BlockNextRead() => _nextRead = new PendingRead();

        public async Task<NotificationPreferenceStoreReadResult> ReadAsync(NotificationPreferenceTarget target,
            CancellationToken cancellationToken = default)
        {
            Reads++;
            ActiveReads++;
            MaxConcurrentReads = Math.Max(MaxConcurrentReads, ActiveReads);
            var captured = CurrentRecord;
            var failed = FailRead;
            try
            {
                if (_nextRead is { } pending)
                {
                    _nextRead = null;
                    using var registration = cancellationToken.Register(() => pending.Canceled.TrySetResult());
                    pending.Entered.TrySetResult();
                    // Deliberately ignore cancellation until released to prove no replacement read overlaps.
                    await pending.Release.Task;
                }
                if (failed) return new(NotificationPreferenceStoreReadStatus.Unavailable, null, PersistenceCodes.Unavailable);
                if (captured is null || !Equals(captured.Target, target))
                    return new(NotificationPreferenceStoreReadStatus.Corrupt, captured, PersistenceCodes.Corrupt);
                return new(NotificationPreferenceStoreReadStatus.Available, captured, PersistenceCodes.Success);
            }
            finally { ActiveReads--; }
        }

        public Task<NotificationPreferenceStoreCasResult> CompareExchangeAsync(NotificationPreferenceTarget target,
            long expectedRevision, ReadOnlyMemory<byte> proposedBytes, CancellationToken cancellationToken = default)
        {
            Writes++;
            throw new InvalidOperationException("Binding must be read-only.");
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
