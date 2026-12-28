using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using HostAgent.Core.Dashboard;
using HostAgent.NotificationCenter.Models;
using HostAgent.NotificationCenter.Persistence;
using HostAgent.NotificationCenter.Simulation;

namespace HostAgent.Desktop;

public partial class SituationSubsystemView
{
    private static readonly TimeSpan LocalNotificationRefreshInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LocalNotificationReadTimeout = TimeSpan.FromSeconds(5);
    private LocalIncidentNotificationView? _localIncidentNotificationView;
    private DispatcherTimer? _localNotificationTimer;
    private Window? _localNotificationWindow;
    private Func<DashboardSnapshot?>? _localNotificationSnapshotSource;
    private Func<string?>? _localNotificationStateSource;
    private Func<DateTimeOffset>? _localNotificationClock;
    private Func<bool>? _localNotificationClosing;
    private NotificationPreferenceLoadResult? _localNotificationPreference;
    private DateTimeOffset _localNotificationPreferenceAcquiredAtUtc;
    private CancellationTokenSource? _localNotificationReadCancellation;
    private bool _localNotificationLoaded;
    private bool _localNotificationClosed;
    private bool _localNotificationSuspended;
    private bool _localNotificationReadInFlight;
    private bool _localNotificationUpdating;
    private bool _localNotificationVisibilityRecheckPending;
    private bool _localNotificationDashboardRefreshInProgress;
    private bool _localNotificationConnectionInvalidated;
    private long _localNotificationGeneration;
    private DateTimeOffset? _localNotificationNextReadAtUtc;
    private DateTimeOffset? _localNotificationLastClockUtc;
    // These are rejection floors only. No commit result or draft can become display evidence.
    private long _localNotificationRevisionFloor;
    private NotificationPreferences? _localNotificationRevisionValue;
    private bool _localNotificationRevisionConflict;

    private void InitializeLocalNotificationBinding()
    {
        _localIncidentNotificationView = new LocalIncidentNotificationView(ReadLocalNotificationClock);
        _localIncidentNotificationView.PresentationHostEligible = IsLocalNotificationHostEligible;
        _localIncidentNotificationView.PresentationEvidenceSource = CaptureCurrentLocalNotificationEvidence;
        OrbitLocalIncidentNotificationHost.Children.Add(_localIncidentNotificationView);
        _localNotificationTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _localNotificationTimer.Tick += (_, _) => RequestLocalNotificationControllerRefresh();
        Loaded += LocalNotificationLoaded;
        Unloaded += LocalNotificationUnloaded;
        IsVisibleChanged += (_, _) => LocalNotificationVisibilityChanged();
        OrbitLocalIncidentNotificationHost.IsVisibleChanged += (_, _) => LocalNotificationVisibilityChanged();
        _localIncidentNotificationView.IsVisibleChanged += (_, _) => LocalNotificationVisibilityChanged();
    }

    internal Func<DashboardSnapshot?>? LocalNotificationSnapshotSource
    {
        get => _localNotificationSnapshotSource;
        set { _localNotificationSnapshotSource = value; RequestLocalNotificationControllerRefresh(); }
    }

    internal Func<string?>? LocalNotificationStateSource
    {
        get => _localNotificationStateSource;
        set { _localNotificationStateSource = value; RequestLocalNotificationControllerRefresh(); }
    }

    internal Func<DateTimeOffset>? LocalNotificationClock
    {
        get => _localNotificationClock;
        set { _localNotificationClock = value; RequestLocalNotificationControllerRefresh(); }
    }

    internal Func<bool>? LocalNotificationClosing
    {
        get => _localNotificationClosing;
        set { _localNotificationClosing = value; RequestLocalNotificationControllerRefresh(); }
    }

    private DateTimeOffset ReadLocalNotificationClock()
    {
        try { return _localNotificationClock?.Invoke().ToUniversalTime() ?? DateTimeOffset.UnixEpoch; }
        catch { return DateTimeOffset.UnixEpoch; }
    }

    private bool AcceptLocalNotificationClock(DateTimeOffset now)
    {
        if (now <= DateTimeOffset.UnixEpoch || now > DateTimeOffset.MaxValue - LocalNotificationRefreshInterval ||
            _localNotificationLastClockUtc is { } previous && now < previous)
            return false;
        _localNotificationLastClockUtc = now;
        return true;
    }

    private void LocalNotificationLoaded(object sender, RoutedEventArgs e)
    {
        _localNotificationLoaded = true;
        AttachLocalNotificationWindow(Window.GetWindow(this));
        // Child Loaded follows parent Loaded; defer startup so the first Present cannot be lost.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(RequestLocalNotificationControllerRefresh));
    }

    private void LocalNotificationUnloaded(object sender, RoutedEventArgs e)
    {
        _localNotificationLoaded = false;
        LocalNotificationVisibilityChanged();
        AttachLocalNotificationWindow(null);
    }

    private void AttachLocalNotificationWindow(Window? window)
    {
        if (ReferenceEquals(window, _localNotificationWindow)) return;
        if (_localNotificationWindow is { } previous)
        {
            previous.StateChanged -= LocalNotificationWindowStateChanged;
            previous.IsVisibleChanged -= LocalNotificationWindowIsVisibleChanged;
            previous.Closed -= LocalNotificationWindowClosed;
        }
        _localNotificationWindow = window;
        if (window is null) return;
        window.StateChanged += LocalNotificationWindowStateChanged;
        window.IsVisibleChanged += LocalNotificationWindowIsVisibleChanged;
        window.Closed += LocalNotificationWindowClosed;
    }

    private void LocalNotificationWindowStateChanged(object? sender, EventArgs e) => LocalNotificationVisibilityChanged();
    private void LocalNotificationWindowIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => LocalNotificationVisibilityChanged();
    private void LocalNotificationWindowClosed(object? sender, EventArgs e)
    {
        _localNotificationClosed = true;
        LocalNotificationVisibilityChanged();
        AttachLocalNotificationWindow(null);
    }

    private bool IsLocalNotificationHostEligible()
    {
        if (!_localNotificationLoaded || _localNotificationClosed || !IsLoaded || !IsVisible ||
            _localIncidentNotificationView is not { IsLoaded: true, IsVisible: true } ||
            !OrbitLocalIncidentNotificationHost.IsVisible ||
            _localNotificationWindow is not { IsVisible: true } window || window.WindowState == WindowState.Minimized)
            return false;
        try { return _localNotificationClosing?.Invoke() == false; }
        catch { return false; }
    }

    private void LocalNotificationVisibilityChanged()
    {
        if (!IsLocalNotificationHostEligible())
        {
            _localNotificationTimer?.Stop();
            InvalidateLocalNotificationPreference(disconnect: true);
        }
        else
        {
            RequestLocalNotificationControllerRefresh();
        }
        // Visibility propagation is parent-first; a window/host show event can run while child
        // visibility is stale. Recheck once after propagation.
        if (_localNotificationLoaded && !_localNotificationClosed && !_localNotificationVisibilityRecheckPending &&
            !Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
        {
            _localNotificationVisibilityRecheckPending = true;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                _localNotificationVisibilityRecheckPending = false;
                RequestLocalNotificationControllerRefresh();
            }));
        }
    }

    private void InvalidateLocalNotificationPreference(bool disconnect = false)
    {
        _localNotificationGeneration++;
        _localNotificationPreference = null;
        _localNotificationPreferenceAcquiredAtUtc = default;
        _localNotificationNextReadAtUtc = null;
        _localNotificationReadCancellation?.Cancel();
        // Do not release the in-flight slot until the actual operation completes, even after cancellation.
        PresentLocalNotification(null, disconnect);
    }

    private void InvalidateLocalNotificationForCoordinatorChange() => InvalidateLocalNotificationPreference();
    private void InvalidateLocalNotificationForTargetChange() => InvalidateLocalNotificationPreference();

    private void OnLocalNotificationPreferencesLoading()
    {
        _localNotificationSuspended = true;
        InvalidateLocalNotificationPreference();
    }

    internal void InvalidateLocalNotificationOnCommitStart() => OnLocalNotificationPreferencesLoading();

    internal void OnLocalNotificationSaveSucceeded()
    {
        _localNotificationSuspended = false;
        InvalidateLocalNotificationPreference();
        RequestLocalNotificationControllerRefresh();
    }

    internal void OnLocalNotificationSaveFailedOrUncertain() => OnLocalNotificationPreferencesLoading();

    private void OnLocalNotificationPreferencesLoaded(bool succeeded)
    {
        if (succeeded) OnLocalNotificationSaveSucceeded();
        else OnLocalNotificationSaveFailedOrUncertain();
    }

    private void SetLocalNotificationRevisionFloor(long revision, NotificationPreferences preferences)
    {
        if (revision > _localNotificationRevisionFloor)
        {
            _localNotificationRevisionFloor = revision;
            _localNotificationRevisionValue = preferences;
            _localNotificationRevisionConflict = false;
        }
        else if (revision == _localNotificationRevisionFloor && !Equals(preferences, _localNotificationRevisionValue))
        {
            _localNotificationRevisionConflict = true;
        }
    }

    private bool TryGetLocalNotificationSnapshot(out DashboardSnapshot? snapshot)
    {
        snapshot = null;
        try
        {
            if (!string.Equals(_localNotificationStateSource?.Invoke(), "connected", StringComparison.Ordinal)) return false;
            snapshot = _localNotificationSnapshotSource?.Invoke();
            var now = ReadLocalNotificationClock();
            return snapshot is not null && snapshot.GeneratedAtUtc > DateTimeOffset.UnixEpoch &&
                snapshot.GeneratedAtUtc <= now && now - snapshot.GeneratedAtUtc <= LocalIncidentNotificationAdapter.MaximumSnapshotAge;
        }
        catch { return false; }
    }

    private bool LocalNotificationPreferenceAvailable(NotificationPreferenceTarget? target, NotificationPreferenceCoordinator? coordinator) =>
        !_localNotificationSuspended && !_notificationSaving && !_notificationLoading &&
        target is not null && coordinator is not null &&
        ReferenceEquals(coordinator, _notificationPersistence) && Equals(target, _notificationTarget) &&
        Equals(target, LocalNotificationPreferenceStoreInitializer.CurrentUserTarget);

    // DashboardController.RefreshAsync deliberately clears its cache and reports disconnected while
    // awaiting transport. Only the MainWindow-owned refresh boundary may mark that gap as temporary.
    // The completed controller state is authoritative: a real failed/disconnected/stale refresh
    // invalidates both stored readback and the generation of any outstanding preference read.
    internal void BeginLocalNotificationDashboardRefresh()
    {
        if (_localNotificationDashboardRefreshInProgress) return;
        if (!TryGetLocalNotificationSnapshot(out _)) InvalidateLocalNotificationForConnectionLoss();
        _localNotificationDashboardRefreshInProgress = true;
        RequestLocalNotificationControllerRefresh();
    }

    internal void EndLocalNotificationDashboardRefresh()
    {
        _localNotificationDashboardRefreshInProgress = false;
        RequestLocalNotificationControllerRefresh();
    }

    private void InvalidateLocalNotificationForConnectionLoss()
    {
        if (!_localNotificationConnectionInvalidated)
        {
            _localNotificationConnectionInvalidated = true;
            InvalidateLocalNotificationPreference(disconnect: true);
        }
        else PresentLocalNotification(null, disconnect: true);
    }

    internal void RequestLocalNotificationControllerRefresh()
    {
        if (_localIncidentNotificationView is null || _localNotificationUpdating) return;
        _localNotificationUpdating = true;
        try
        {
            if (!IsLocalNotificationHostEligible())
            {
                _localNotificationTimer?.Stop();
                InvalidateLocalNotificationPreference(disconnect: true);
                return;
            }
            _localNotificationTimer?.Start();
            var now = ReadLocalNotificationClock();
            if (!AcceptLocalNotificationClock(now))
            {
                InvalidateLocalNotificationPreference(disconnect: true);
                return;
            }
            if (_localNotificationDashboardRefreshInProgress)
            {
                // A known temporary cache gap hides rows, but must not trigger a new preference
                // read or discard an otherwise valid preference on every successful snapshot tick.
                PresentLocalNotification(null, disconnect: true);
                return;
            }
            if (!TryGetLocalNotificationSnapshot(out _))
            {
                InvalidateLocalNotificationForConnectionLoss();
                return;
            }
            _localNotificationConnectionInvalidated = false;
            var target = _notificationTarget;
            var coordinator = _notificationPersistence;
            if (!LocalNotificationPreferenceAvailable(target, coordinator))
            {
                InvalidateLocalNotificationPreference();
                return;
            }
            if (!_localNotificationReadInFlight &&
                (_localNotificationNextReadAtUtc is not { } next || now >= next))
            {
                _localNotificationNextReadAtUtc = now + LocalNotificationRefreshInterval;
                _localNotificationPreference = null;
                _localNotificationPreferenceAcquiredAtUtc = default;
                _localNotificationReadInFlight = true;
                var cancellation = new CancellationTokenSource(LocalNotificationReadTimeout);
                _localNotificationReadCancellation = cancellation;
                var generation = ++_localNotificationGeneration;
                PresentLocalNotification(null);
                _ = ReadLocalNotificationPreferenceAsync(target!, coordinator!, generation, now, cancellation);
                return;
            }
            PresentLocalNotification(IsLocalNotificationLoadValid(_localNotificationPreference, _localNotificationPreferenceAcquiredAtUtc, now)
                ? _localNotificationPreference : null);
        }
        finally { _localNotificationUpdating = false; }
    }

    private async Task ReadLocalNotificationPreferenceAsync(NotificationPreferenceTarget target,
        NotificationPreferenceCoordinator coordinator, long generation, DateTimeOffset acquiredAt, CancellationTokenSource cancellation)
    {
        try
        {
            var result = await coordinator.LoadAsync(target, cancellation.Token);
            var completedAt = ReadLocalNotificationClock();
            if (generation != _localNotificationGeneration || cancellation.IsCancellationRequested ||
                !IsLocalNotificationHostEligible() || !LocalNotificationPreferenceAvailable(target, coordinator) ||
                !AcceptLocalNotificationClock(completedAt) ||
                completedAt - acquiredAt > LocalNotificationReadTimeout ||
                !IsLocalNotificationLoadValid(result, acquiredAt, completedAt))
                return;
            if (!_localNotificationDashboardRefreshInProgress && !TryGetLocalNotificationSnapshot(out _))
            {
                InvalidateLocalNotificationForConnectionLoss();
                return;
            }
            var revision = result.Revision!.Value;
            if (revision < _localNotificationRevisionFloor) return;
            SetLocalNotificationRevisionFloor(revision, result.EffectivePreferences);
            if (_localNotificationRevisionConflict) return;
            _localNotificationPreference = result;
            _localNotificationPreferenceAcquiredAtUtc = acquiredAt;
        }
        catch { /* No read result is display evidence when it faults. */ }
        finally
        {
            if (ReferenceEquals(_localNotificationReadCancellation, cancellation))
                _localNotificationReadCancellation = null;
            cancellation.Dispose();
            _localNotificationReadInFlight = false;
            if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RequestLocalNotificationControllerRefresh));
        }
    }

    private static bool IsLocalNotificationLoadValid(NotificationPreferenceLoadResult? result,
        DateTimeOffset acquiredAt, DateTimeOffset now) =>
        result is { Succeeded: true, Code: PersistenceCodes.Success, Revision: > 0, Target: not null,
                Preferences: not null, EffectivePreferences: not null } &&
        Equals(result.Target, LocalNotificationPreferenceStoreInitializer.CurrentUserTarget) &&
        acquiredAt > DateTimeOffset.UnixEpoch && acquiredAt <= now &&
        now - acquiredAt <= LocalIncidentNotificationAdapter.MaximumPreferenceAge &&
        NotificationPreferencesValidator.Validate(result.Preferences).IsValid &&
        NotificationPreferencesValidator.Validate(result.EffectivePreferences).IsValid &&
        Equals(result.Preferences, result.EffectivePreferences);

    private LocalIncidentInAppPresentationEvidence? CaptureCurrentLocalNotificationEvidence()
    {
        if (!IsLocalNotificationHostEligible() || _localNotificationDashboardRefreshInProgress ||
            _localNotificationConnectionInvalidated || _localNotificationRevisionConflict ||
            !LocalNotificationPreferenceAvailable(_notificationTarget, _notificationPersistence) ||
            !TryGetLocalNotificationSnapshot(out var snapshot) || snapshot is null)
            return null;
        var now = ReadLocalNotificationClock();
        if (!AcceptLocalNotificationClock(now) ||
            !IsLocalNotificationLoadValid(_localNotificationPreference, _localNotificationPreferenceAcquiredAtUtc, now) ||
            _localNotificationPreference!.Revision != _localNotificationRevisionFloor)
            return null;
        return new(snapshot, _localNotificationPreference, _localNotificationPreferenceAcquiredAtUtc, _localNotificationGeneration);
    }

    private void PresentLocalNotification(NotificationPreferenceLoadResult? preference, bool disconnect = false)
    {
        if (_localIncidentNotificationView is null || _localization is not { } localization) return;
        DashboardSnapshot? snapshot = null;
        var connected = !disconnect && !_localNotificationDashboardRefreshInProgress &&
            IsLocalNotificationHostEligible() && TryGetLocalNotificationSnapshot(out snapshot);
        // Keep the genuine snapshot identity during a preference refresh; only actual disconnection or
        // lifecycle invalidation clears snapshot provenance. Passing null on every read would permanently
        // invalidate the still-current dashboard snapshot in the child view.
        _localIncidentNotificationView.Present(connected ? snapshot : null, connected,
            connected ? preference : null, preference is null ? default : _localNotificationPreferenceAcquiredAtUtc,
            localization);
    }
}
