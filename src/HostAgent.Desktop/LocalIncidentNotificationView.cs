using System;
using System.Collections.Generic;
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
        var root = new StackPanel();
        root.Children.Add(_heading);
        root.Children.Add(_status);
        root.Children.Add(_rows);
        Content = root;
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
        var now = _clock().ToUniversalTime();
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

        var now = _clock().ToUniversalTime();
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
    }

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
        _lastClock = null;
        _latestSnapshotAt = null;
        _latestSnapshotReference = null;
        _snapshotInvalidated = false;
        _latestPreferenceAt = null;
        _latestPreferenceRevision = null;
        _latestPreferenceValue = null;
        _revisionAmbiguous = false;
        _heading.Text = string.Empty;
        AutomationProperties.SetName(_rows, string.Empty);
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

}
