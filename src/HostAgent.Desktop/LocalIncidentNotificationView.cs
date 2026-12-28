using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using HostAgent.Core.Dashboard;
using HostAgent.NotificationCenter.Models;
using HostAgent.NotificationCenter.Persistence;
using HostAgent.NotificationCenter.Simulation;

namespace HostAgent.Desktop;

internal sealed class LocalIncidentNotificationView : UserControl
{
    private static readonly TimeSpan MinimumRefreshDelay = TimeSpan.FromSeconds(1);

    private static readonly IReadOnlyDictionary<string, (string Heading, string Empty, string Unavailable, string Disabled)> ScopedText =
        new Dictionary<string, (string Heading, string Empty, string Unavailable, string Disabled)>(StringComparer.Ordinal)
        {
            ["en"] = ("Current local incidents", "No current eligible local incidents.", "Current local incident data is unavailable.", "Local notifications are disabled."),
            ["cs-CZ"] = ("Aktuální místní incidenty", "Žádné aktuální způsobilé místní incidenty.", "Aktuální údaje o místních incidentech nejsou dostupné.", "Místní upozornění jsou vypnutá."),
            ["de"] = ("Aktuelle lokale Vorfälle", "Keine aktuellen geeigneten lokalen Vorfälle.", "Aktuelle lokale Vorfalldaten sind nicht verfügbar.", "Lokale Benachrichtigungen sind deaktiviert.")
        };

    private static readonly IReadOnlyDictionary<string, string> CodeKeys =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["disk_capacity"] = "DesignDiskCapacity",
            ["service_stopped"] = "DesignServiceStopped",
            ["service_crash"] = "DesignServiceCrash",
            ["unexpected_shutdown_event"] = "DesignUnexpectedShutdownIndicator",
            ["firewall_profile_disabled"] = "DesignFirewallProfileDisabled"
        };

    private static readonly IReadOnlyDictionary<NotificationSeverity, string> SeverityKeys =
        new Dictionary<NotificationSeverity, string>
        {
            [NotificationSeverity.Information] = "DesignInfo",
            [NotificationSeverity.Warning] = "DesignWarning",
            [NotificationSeverity.High] = "DesignHigh",
            [NotificationSeverity.Critical] = "DesignCritical"
        };

    private readonly Func<DateTimeOffset> _clock;
    private readonly DispatcherTimer _timer;
    private readonly TextBlock _heading;
    private readonly TextBlock _status;
    private readonly StackPanel _rows;
    private readonly TextBlock _sessionHistoryHeading;
    private readonly TextBlock _sessionHistoryScope;
    private readonly TextBlock _sessionHistoryStatus;
    private readonly StackPanel _sessionHistoryRows;
    private readonly LocalIncidentInAppPresentationSink _presentationSink;
    private readonly LocalIncidentPresentationCoordinator _presentationCoordinator;
    private readonly PresentationClock _presentationClock;
    private DashboardSnapshot? _snapshot;
    private bool _connected;
    private NotificationPreferenceLoadResult? _preferences;
    private DateTimeOffset _preferenceAcquiredAtUtc;
    private DesktopLocalization? _localization;
    private DateTimeOffset? _nextRefreshAtUtc;
    private bool _timerSubscribed;
    private bool _unloaded;
    private DateTimeOffset? _lastClock;
    private DateTimeOffset? _latestSnapshotAt;
    private DashboardSnapshot? _latestSnapshotReference;
    private bool _snapshotInvalidated;
    private DateTimeOffset? _latestPreferenceAt;
    private long? _latestPreferenceRevision;
    private NotificationPreferences? _latestPreferenceValue;
    private bool _revisionAmbiguous;
    private Func<bool>? _presentationHostEligible;
    internal Func<LocalIncidentInAppPresentationEvidence?>? PresentationEvidenceSource { get; set; }

    public LocalIncidentNotificationView() : this(() => DateTimeOffset.UtcNow)
    {
    }

    internal LocalIncidentNotificationView(Func<DateTimeOffset> clock)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _heading = new TextBlock
        {
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        _status = new TextBlock
        {
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        _rows = new StackPanel();
        _sessionHistoryHeading = new TextBlock
        {
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 12, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        _sessionHistoryScope = new TextBlock
        {
            Margin = new Thickness(0, 2, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.8
        };
        _sessionHistoryStatus = new TextBlock
        {
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        _sessionHistoryRows = new StackPanel { Margin = new Thickness(0, 2, 0, 0) };
        var root = new StackPanel();
        root.Children.Add(_heading);
        root.Children.Add(_status);
        root.Children.Add(_rows);
        root.Children.Add(_sessionHistoryHeading);
        root.Children.Add(_sessionHistoryScope);
        root.Children.Add(_sessionHistoryStatus);
        root.Children.Add(_sessionHistoryRows);
        Content = root;
        _presentationClock = new PresentationClock(ReadValidatedPresentationClock);
        _presentationSink = new LocalIncidentInAppPresentationSink(
            this,
            _sessionHistoryRows,
            _presentationClock.Read,
            CapturePresentationEvidence,
            FormatSessionHistoryEntry,
            IsPresentationHostEligible);
        _presentationCoordinator = new LocalIncidentPresentationCoordinator(
            _presentationSink,
            _presentationClock);
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = MinimumRefreshDelay
        };
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ApplyScopedText(null);
    }

    internal int RowCount => _rows.Children.Count;
    internal IReadOnlyList<string> RowTexts =>
        _rows.Children.OfType<TextBlock>().Select(block => block.Text).ToArray();
    internal string HeadingText => _heading.Text;
    internal string StatusText => _status.Text;
    internal Visibility StatusVisibility => _status.Visibility;
    internal bool RefreshTimerEnabled => _timer.IsEnabled;
    internal DateTimeOffset? NextRefreshAtUtc => _nextRefreshAtUtc;
    internal int SessionHistoryRowCount => _sessionHistoryRows.Children.Count;
    internal IReadOnlyList<string> SessionHistoryRowTexts =>
        _sessionHistoryRows.Children.OfType<TextBlock>().Select(block => block.Text).ToArray();
    internal string SessionHistoryHeadingText => _sessionHistoryHeading.Text;
    internal string SessionHistoryScopeText => _sessionHistoryScope.Text;
    internal string SessionHistoryStatusText => _sessionHistoryStatus.Text;
    internal Visibility SessionHistoryStatusVisibility => _sessionHistoryStatus.Visibility;
    internal IReadOnlyList<LocalIncidentPresentationReceipt> SessionPresentationReceipts =>
        _presentationCoordinator.SessionReceipts;

    internal Func<bool>? PresentationHostEligible
    {
        get => _presentationHostEligible;
        set => _presentationHostEligible = value;
    }

    internal void Present(
        DashboardSnapshot? snapshot,
        bool connected,
        NotificationPreferenceLoadResult? preferences,
        DateTimeOffset preferenceAcquiredAtUtc,
        DesktopLocalization localization)
    {
        ArgumentNullException.ThrowIfNull(localization);
        if (_unloaded) return;
        _localization = localization;
        _presentationSink.RenderHistory();
        UpdateSessionHistoryStatus();
        ApplyScopedText(localization);
        var now = ReadClock();
        if (!AcceptClock(now))
        {
            ClearInputs();
            ShowUnavailable(localization);
            return;
        }
        // Track the current preference evidence even when the dashboard is disconnected,
        // so an older enabled revision cannot reappear after a newer disabled one.
        var snapshotAccepted = AcceptSnapshot(snapshot, connected, now);
        var preferencesAccepted = AcceptPreferences(preferences, preferenceAcquiredAtUtc, now);
        if (!snapshotAccepted || !preferencesAccepted)
        {
            ClearInputs();
            ShowUnavailable(localization);
            return;
        }

        _snapshot = snapshot;
        _connected = connected;
        _preferences = preferences;
        _preferenceAcquiredAtUtc = preferenceAcquiredAtUtc;
        RefreshAt(now);
    }

    private DateTimeOffset ReadClock()
    {
        try { return _clock().ToUniversalTime(); }
        catch (Exception error) when (error is not OutOfMemoryException) { return DateTimeOffset.UnixEpoch; }
    }

    private DateTimeOffset ReadValidatedPresentationClock()
    {
        var now = ReadClock();
        return AcceptClock(now) ? now : DateTimeOffset.UnixEpoch;
    }

    private bool AcceptClock(DateTimeOffset now)
    {
        if (now <= DateTimeOffset.UnixEpoch || (_lastClock is { } previous && now < previous))
            return false;
        _lastClock = now;
        return true;
    }

    private bool AcceptSnapshot(DashboardSnapshot? snapshot, bool connected, DateTimeOffset now)
    {
        if (!connected || snapshot is null || snapshot.GeneratedAtUtc <= DateTimeOffset.UnixEpoch ||
            snapshot.GeneratedAtUtc > now || now - snapshot.GeneratedAtUtc > LocalIncidentNotificationAdapter.MaximumSnapshotAge)
        {
            _snapshotInvalidated = true;
            return false;
        }
        if (_latestSnapshotAt is { } previous)
        {
            if (snapshot.GeneratedAtUtc < previous) return false;
            if (snapshot.GeneratedAtUtc == previous)
            {
                if (_snapshotInvalidated || !ReferenceEquals(snapshot, _latestSnapshotReference))
                {
                    _snapshotInvalidated = true;
                    return false;
                }
                return true;
            }
        }
        _latestSnapshotAt = snapshot.GeneratedAtUtc;
        _latestSnapshotReference = snapshot;
        _snapshotInvalidated = false;
        return true;
    }

    private bool AcceptPreferences(NotificationPreferenceLoadResult? load, DateTimeOffset acquiredAt, DateTimeOffset now)
    {
        if (load is not { Succeeded: true, Code: PersistenceCodes.Success, Revision: > 0, Target: not null,
                Preferences: not null, EffectivePreferences: not null }
            || !string.Equals(load.Target.TargetId, LocalNotificationPreferenceStoreInitializer.CurrentUserTarget.TargetId, StringComparison.Ordinal)
            || !NotificationPreferencesValidator.Validate(load.Preferences).IsValid
            || !NotificationPreferencesValidator.Validate(load.EffectivePreferences).IsValid
            || !Equals(load.Preferences, load.EffectivePreferences)
            || acquiredAt <= DateTimeOffset.UnixEpoch || acquiredAt > now ||
            now - acquiredAt > LocalIncidentNotificationAdapter.MaximumPreferenceAge)
            return false;

        if (_latestPreferenceRevision is { } previous)
        {
            if (load.Revision < previous) return false;
            if (load.Revision == previous)
            {
                if (!Equals(load.EffectivePreferences, _latestPreferenceValue))
                    _revisionAmbiguous = true;
                if (_revisionAmbiguous || acquiredAt < _latestPreferenceAt.GetValueOrDefault())
                    return false;
            }
            else
                _revisionAmbiguous = false;
        }

        _latestPreferenceRevision = load.Revision;
        _latestPreferenceAt = acquiredAt;
        _latestPreferenceValue = load.EffectivePreferences;
        return true;
    }

    private void ClearInputs()
    {
        _snapshot = null;
        _connected = false;
        _preferences = null;
        _preferenceAcquiredAtUtc = default;
        ClearRows();
        StopRefresh();
    }

    private void ShowUnavailable(DesktopLocalization localization)
    {
        ApplyScopedText(localization);
        _status.Text = GetScopedText(localization).Unavailable;
        _status.Visibility = Visibility.Visible;
    }

    internal void Refresh()
    {
        if (_unloaded || _localization is null)
        {
            ClearRows();
            StopRefresh();
            return;
        }

        var now = ReadClock();
        if (!AcceptClock(now))
        {
            ClearInputs();
            ShowUnavailable(_localization);
            return;
        }
        RefreshAt(now);
    }

    private void RefreshAt(DateTimeOffset nowUtc)
    {
        if (_localization is null) return;
        var result = LocalIncidentNotificationAdapter.Evaluate(
            _snapshot, _connected, _preferences, _preferenceAcquiredAtUtc, nowUtc);
        Render(result, _localization, nowUtc);
        if (result.Candidates.Count > 0 && IsPresentationSurfaceEligible())
        {
            var presentation = _presentationCoordinator.Present(
                _snapshot, _connected, _preferences, _preferenceAcquiredAtUtc);
            if (_unloaded) return;
            foreach (var receipt in presentation.Receipts)
                _presentationSink.ApplyReceipt(receipt);
            UpdateSessionHistoryStatus();
        }
    }

    private void Render(
        LocalIncidentNotificationResult result,
        DesktopLocalization localization,
        DateTimeOffset nowUtc)
    {
        ClearRows();
        ApplyScopedText(localization);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var candidate in result.Candidates)
        {
            if (!seenIds.Add(candidate.IncidentId) ||
                !CodeKeys.TryGetValue(candidate.Code, out var codeKey) ||
                !SeverityKeys.TryGetValue(candidate.Severity, out var severityKey))
            {
                continue;
            }

            var severity = localization.Text(severityKey);
            var code = localization.Text(codeKey);
            var time = candidate.AtUtc.ToLocalTime().ToString("G", localization.Culture);
            _rows.Children.Add(new TextBlock
            {
                Margin = new Thickness(0, 2, 0, 0),
                Text = string.Format(localization.Culture, "{0} · {1} · {2}", severity, code, time),
                TextWrapping = TextWrapping.Wrap
            });

        }

        if (_rows.Children.Count == 0)
        {
            var text = GetScopedText(localization);
            _status.Text = result.DenialReasons.Contains(LocalIncidentNotificationAdapter.LocalInAppDisabled)
                && result.DenialReasons.Count == 1 ? text.Disabled
                : result.DenialReasons.Count > 0 ? text.Unavailable : text.Empty;
            _status.Visibility = Visibility.Visible;
            StopRefresh();
            return;
        }

        _status.Visibility = Visibility.Collapsed;
        ScheduleRefresh(nowUtc);
    }

    private void ScheduleRefresh(DateTimeOffset nowUtc)
    {
        if (_unloaded || nowUtc > DateTimeOffset.MaxValue - MinimumRefreshDelay)
        {
            StopRefresh();
            return;
        }

        _nextRefreshAtUtc = nowUtc + MinimumRefreshDelay;
        _timer.Interval = MinimumRefreshDelay;
        SubscribeTimer();
        _timer.Start();
    }

    private void StopRefresh()
    {
        _timer.Stop();
        _nextRefreshAtUtc = null;
        UnsubscribeTimer();
    }

    private void ClearRows()
    {
        _rows.Children.Clear();
        _status.Text = string.Empty;
        _status.Visibility = Visibility.Collapsed;
    }

    private void ApplyScopedText(DesktopLocalization? localization)
    {
        var text = GetScopedText(localization);
        _heading.Text = text.Heading;
        _status.Text = text.Empty;
        AutomationProperties.SetName(_rows, text.Heading);
        _sessionHistoryHeading.Text = LocalizedText(localization, "LocalIncidentSessionHistoryHeading");
        _sessionHistoryScope.Text = LocalizedText(localization, "LocalIncidentSessionHistoryScope");
        AutomationProperties.SetName(_sessionHistoryRows, _sessionHistoryHeading.Text);
        UpdateSessionHistoryStatus();
    }

    private LocalIncidentInAppPresentationEvidence? CapturePresentationEvidence()
    {
        if (_unloaded || !_connected || _snapshot is null || _preferences is null ||
            !IsPresentationHostEligible())
            return null;
        if (PresentationEvidenceSource is { } source)
        {
            var current = source();
            if (current is null || !ReferenceEquals(current.Snapshot, _snapshot) ||
                !ReferenceEquals(current.Preferences, _preferences) || current.PreferenceAcquiredAtUtc != _preferenceAcquiredAtUtc)
                return null;
            return current;
        }
        // Standalone test fixtures may supply the direct inputs; the production host always installs
        // a controller-backed source and never falls back to the view cache.
        return new(_snapshot, _preferences, _preferenceAcquiredAtUtc);
    }

    private bool IsPresentationSurfaceEligible()
    {
        if (_unloaded || !IsLoaded || !IsVisible || !_sessionHistoryRows.IsVisible ||
            PresentationSource.FromVisual(this) is null ||
            Window.GetWindow(this) is not { IsVisible: true } window ||
            window.WindowState == WindowState.Minimized)
            return false;
        return IsPresentationHostEligible();
    }

    private bool IsPresentationHostEligible()
    {
        try { return _presentationHostEligible?.Invoke() != false; }
        catch (Exception error) when (error is not OutOfMemoryException) { return false; }
    }

    private string FormatSessionHistoryEntry(LocalIncidentSessionPresentationEntry entry)
    {
        if (!CodeKeys.TryGetValue(entry.Code, out var codeKey) ||
            !SeverityKeys.TryGetValue(entry.Severity, out var severityKey))
            throw new ArgumentException("unsupported_session_history_entry", nameof(entry));

        var localization = _localization;
        var stateKey = entry.State switch
        {
            LocalIncidentSessionPresentationState.Acknowledged => "LocalIncidentSessionHistoryAcknowledged",
            LocalIncidentSessionPresentationState.Rejected => "LocalIncidentSessionHistoryRejected",
            _ => "LocalIncidentSessionHistoryUncertain"
        };
        var culture = localization?.Culture ?? CultureInfo.GetCultureInfo("en");
        var state = LocalizedText(
            localization,
            stateKey,
            entry.RecordedAtUtc.ToLocalTime().ToString("G", culture));
        return LocalizedText(
            localization,
            "LocalIncidentSessionHistoryEntry",
            LocalizedText(localization, severityKey),
            LocalizedText(localization, codeKey),
            state,
            entry.ObservedAtUtc.ToLocalTime().ToString("G", culture));
    }

    private void UpdateSessionHistoryStatus()
    {
        var count = _presentationSink.SessionEntryCount;
        _sessionHistoryStatus.Text = count == 0
            ? LocalizedText(_localization, "LocalIncidentSessionHistoryEmpty") : string.Empty;
        _sessionHistoryStatus.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string LocalizedText(DesktopLocalization? localization, string key, params object?[] arguments) =>
        localization is not null
            ? localization.Text(key, arguments)
            : DesktopLocalization.Text(CultureInfo.GetCultureInfo("en"), key, arguments);

    private static (string Heading, string Empty, string Unavailable, string Disabled) GetScopedText(DesktopLocalization? localization) =>
        localization is not null && ScopedText.TryGetValue(localization.LanguageCode, out var text) ? text : ScopedText["en"];

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _unloaded = false;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _unloaded = true;
        StopRefresh();
        UnsubscribeTimer();
        ClearInputs();
        _localization = null;
        _snapshotInvalidated = true;
        _heading.Text = string.Empty;
        _sessionHistoryHeading.Text = string.Empty;
        _sessionHistoryScope.Text = string.Empty;
        _sessionHistoryStatus.Text = string.Empty;
        _sessionHistoryRows.Children.Clear();
        AutomationProperties.SetName(_rows, string.Empty);
        AutomationProperties.SetName(_sessionHistoryRows, string.Empty);
    }

    private void OnTimerTick(object? sender, EventArgs e) => Refresh();

    private void SubscribeTimer()
    {
        if (_timerSubscribed)
        {
            return;
        }

        _timer.Tick += OnTimerTick;
        _timerSubscribed = true;
    }

    private void UnsubscribeTimer()
    {
        if (!_timerSubscribed)
        {
            return;
        }

        _timer.Tick -= OnTimerTick;
        _timerSubscribed = false;
    }

    private sealed class PresentationClock(Func<DateTimeOffset> read) : ILocalIncidentPresentationClock
    {
        public DateTimeOffset UtcNow => read();
        internal DateTimeOffset Read() => UtcNow;
    }
}
