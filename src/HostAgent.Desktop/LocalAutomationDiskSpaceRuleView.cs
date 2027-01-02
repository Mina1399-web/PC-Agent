using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using HostAgent.AutomationCenter;
using HostAgent.Core.Dashboard;

namespace HostAgent.Desktop;

/// <summary>Read-only source of the cached dashboard snapshot and connection state.</summary>
internal sealed record LocalDiskSpaceSource(DashboardSnapshot? Snapshot, string State);

/// <summary>
/// Read-only, session-scoped live panel for the REAL low-free-space rule. It only reads the cached
/// dashboard snapshot supplied by the owner and never probes, executes, previews or changes
/// anything. The separate review button only raises a callback; every gate is revalidated again by
/// the owner on that explicit click. Session-only and disabled until the user opts in.
/// </summary>
internal sealed class LocalAutomationDiskSpaceRuleView : GroupBox
{
    private const int MaximumThresholdTextLength = 6;
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);

    private readonly AutomationLocalization _localization;
    private readonly Labels _labels;
    private readonly Func<LocalDiskSpaceSource> _sourceProvider;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<string, bool> _isSupportedDefaultVolume;
    private readonly Func<bool> _developerModeGate;
    private readonly Action<string>? _reviewRoute;
    private readonly Action<AutomationMaintenanceReviewRequest>? _scopedReviewRoute;
    private readonly AutomationMaintenanceSession? _maintenanceSession;
    private readonly TextBlock _historyText;
    private readonly RuleConfiguration _baseline;
    private readonly string _selectedVolume;
    private readonly DispatcherTimer _timer;

    private readonly CheckBox _enableCheck;
    private readonly TextBlock _thresholdLabel;
    private readonly TextBox _thresholdBox;
    private readonly TextBlock _targetText;
    private readonly TextBlock _statusText;
    private readonly TextBlock _reasonText;
    private readonly TextBlock _measurementText;
    private readonly Button _reviewButton;
    private readonly TextBlock _noteText;

    private bool _ready;
    private bool _active;
    private bool _stopped;
    private DateTimeOffset? _highestNowUtc;
    private long _evaluationVersion;
    private Window? _hostWindow;
    private LocalDiskSpaceRuleResult _result =
        new(LocalDiskSpaceRuleStatus.Disabled, "opt_in", null, null, null, null, false);

    internal LocalAutomationDiskSpaceRuleView(
        AutomationLocalization localization,
        Func<LocalDiskSpaceSource> sourceProvider,
        Func<DateTimeOffset> utcNow,
        string selectedVolume,
        Func<string, bool> isSupportedDefaultVolume,
        Func<bool> developerModeGate,
        Action<string>? reviewRoute,
        Action<AutomationMaintenanceReviewRequest>? scopedReviewRoute = null,
        AutomationMaintenanceSession? maintenanceSession = null)
    {
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
        _sourceProvider = sourceProvider ?? throw new ArgumentNullException(nameof(sourceProvider));
        _utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
        _selectedVolume = selectedVolume ?? throw new ArgumentNullException(nameof(selectedVolume));
        _isSupportedDefaultVolume = isSupportedDefaultVolume ?? throw new ArgumentNullException(nameof(isSupportedDefaultVolume));
        _developerModeGate = developerModeGate ?? throw new ArgumentNullException(nameof(developerModeGate));
        _reviewRoute = reviewRoute;
        _scopedReviewRoute = scopedReviewRoute;
        _maintenanceSession = maintenanceSession;
        if ((_scopedReviewRoute is null) != (_maintenanceSession is null))
            throw new ArgumentException("automation_maintenance_session_required");
        _labels = Labels.For(_localization.LanguageCode);
        _baseline = RuleConfiguration.Default(RuleId.LowFreeSpaceMaintenancePreview);

        Margin = new Thickness(0, 0, 0, 12);
        Header = _labels.Title;
        AutomationProperties.SetName(this, _labels.Title);

        var intro = MakeWrapped(_labels.Intro);
        intro.Margin = new Thickness(0, 0, 0, 8);
        _enableCheck = new CheckBox { IsChecked = false, Content = _labels.Enable };
        _enableCheck.Checked += OnOptInChanged;
        _enableCheck.Unchecked += OnOptInChanged;
        AutomationProperties.SetName(_enableCheck, _labels.Enable);

        _thresholdLabel = new TextBlock
        {
            Text = _labels.Threshold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        _thresholdBox = new TextBox
        {
            MaxLength = MaximumThresholdTextLength,
            Width = 120,
            HorizontalAlignment = HorizontalAlignment.Left,
            Text = _baseline.PrimaryThreshold.ToString("0.##", CultureInfo.InvariantCulture)
        };
        _thresholdBox.TextChanged += OnConfigurationChanged;
        AutomationProperties.SetName(_thresholdBox, _labels.Threshold);

        var settings = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        settings.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        settings.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        Grid.SetColumn(_thresholdLabel, 0);
        Grid.SetColumn(_thresholdBox, 1);
        settings.Children.Add(_thresholdLabel);
        settings.Children.Add(_thresholdBox);

        _targetText = MakeWrapped(string.Format(_localization.Culture, _labels.TargetFormat, _selectedVolume));
        _targetText.Margin = new Thickness(0, 8, 0, 0);

        _statusText = new TextBlock { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        _reasonText = MakeWrapped(string.Empty);
        _measurementText = MakeWrapped(string.Empty);

        _reviewButton = new Button
        {
            Margin = new Thickness(0, 8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = false,
            Content = _scopedReviewRoute is null ? _labels.Review : _labels.ScopedReview
        };
        _reviewButton.Click += OnReviewClick;
        AutomationProperties.SetName(_reviewButton, (string)_reviewButton.Content);

        _noteText = MakeWrapped(_scopedReviewRoute is null ? _labels.Note : _labels.ScopedNote);
        _noteText.Margin = new Thickness(0, 8, 0, 0);
        _historyText = MakeWrapped(string.Empty);
        _historyText.Margin = new Thickness(0, 8, 0, 0);
        _historyText.Visibility = _maintenanceSession is null ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetLiveSetting(_historyText, AutomationLiveSetting.Polite);

        var content = new StackPanel();
        content.Children.Add(intro);
        content.Children.Add(_enableCheck);
        content.Children.Add(settings);
        content.Children.Add(_targetText);
        content.Children.Add(_statusText);
        content.Children.Add(_reasonText);
        content.Children.Add(_measurementText);
        content.Children.Add(_reviewButton);
        content.Children.Add(_noteText);
        content.Children.Add(_historyText);
        Content = content;

        _timer = new DispatcherTimer { Interval = RefreshInterval };
        _timer.Tick += OnTimerTick;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;

        ShowResult(_result);
        _ready = true;
    }

    internal bool IsOptedIn => _enableCheck.IsChecked == true;
    internal bool IsStopped => _stopped;
    internal bool IsTimerRunning => _timer.IsEnabled;
    internal string HeaderText => Header as string ?? string.Empty;
    internal string StatusText => _statusText.Text;
    internal string ReasonText => _reasonText.Text;
    internal string MeasurementText => _measurementText.Text;
    internal string TargetText => _targetText.Text;
    internal string ThresholdTextValue => _thresholdBox.Text;
    internal string ThresholdLabelText => _thresholdLabel.Text;
    internal string ThresholdAccessibleName => AutomationProperties.GetName(_thresholdBox);
    internal bool IsReviewEnabled => _reviewButton.IsEnabled;
    internal string ReviewButtonText => _reviewButton.Content as string ?? string.Empty;
    internal string ReviewNoteText => _noteText.Text;
    internal LocalDiskSpaceRuleStatus LastStatus => _result.Status;
    internal string LastReason => _result.Reason;
    internal bool LastRouteReviewAllowed => _result.RouteReviewAllowed;

    internal void SetOptInForTest(bool optedIn)
    {
        if (_stopped) return;
        _enableCheck.IsChecked = optedIn;
    }

    internal void SetThresholdForTest(string threshold)
    {
        if (_stopped) return;
        _thresholdBox.Text = threshold;
    }

    /// <summary>Invokes the review button's click path exactly as a user would.</summary>
    internal void ClickReviewForTest()
    {
        if (_reviewButton.IsEnabled) _reviewButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    /// <summary>Reevaluates immediately from cached evidence. Never issues live probes.</summary>
    internal void Reload()
    {
        Dispatcher.VerifyAccess();
        if (_stopped || !_active) return;
        Reevaluate();
    }

    /// <summary>Permanently stops the panel and clears any previously shown evidence.</summary>
    internal void Stop()
    {
        Dispatcher.VerifyAccess();
        if (_stopped) return;
        _stopped = true;
        ++_evaluationVersion;
        _active = false;
        _timer.Stop();
        _timer.Tick -= OnTimerTick;
        _enableCheck.Checked -= OnOptInChanged;
        _enableCheck.Unchecked -= OnOptInChanged;
        _thresholdBox.TextChanged -= OnConfigurationChanged;
        _reviewButton.Click -= OnReviewClick;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        IsVisibleChanged -= OnIsVisibleChanged;
        DetachHostWindow();
        ClearDisplay();
    }

    private static TextBlock MakeWrapped(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private void OnLoaded(object sender, RoutedEventArgs eventArgs)
    {
        if (_stopped) return;
        DetachHostWindow();
        _hostWindow = Window.GetWindow(this);
        if (_hostWindow is not null) _hostWindow.StateChanged += OnHostStateChanged;
        UpdateActivity();
    }

    private void OnUnloaded(object sender, RoutedEventArgs eventArgs)
    {
        if (_stopped) return;
        DetachHostWindow();
        Pause();
    }

    private void DetachHostWindow()
    {
        if (_hostWindow is null) return;
        _hostWindow.StateChanged -= OnHostStateChanged;
        _hostWindow = null;
    }

    private void OnHostStateChanged(object? sender, EventArgs eventArgs) => UpdateActivity();

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs eventArgs)
    {
        if (_stopped || !_ready) return;
        UpdateActivity();
    }

    private void UpdateActivity()
    {
        if (_stopped || !IsLoaded || !IsVisible || _hostWindow?.WindowState == WindowState.Minimized)
        {
            Pause();
            return;
        }

        _active = true;
        if (!_timer.IsEnabled) _timer.Start();
        Reevaluate();
    }

    private void Pause()
    {
        ++_evaluationVersion;
        _active = false;
        _timer.Stop();
        if (!_stopped) ClearDisplay();
    }

    private void OnTimerTick(object? sender, EventArgs eventArgs)
    {
        if (_stopped || !_active) return;
        Reevaluate();
    }

    private void OnOptInChanged(object sender, RoutedEventArgs eventArgs)
    {
        if (!_ready || _stopped) return;
        Reevaluate();
    }

    private void OnConfigurationChanged(object sender, TextChangedEventArgs eventArgs)
    {
        if (!_ready || _stopped) return;
        Reevaluate();
    }

    private void ClearDisplay()
    {
        _statusText.Text = string.Empty;
        _reasonText.Text = string.Empty;
        _measurementText.Text = string.Empty;
        _reviewButton.IsEnabled = false;
    }

    private void Reevaluate()
    {
        Dispatcher.VerifyAccess();
        if (_stopped || !_active || !IsLoaded || !IsVisible || _hostWindow?.WindowState == WindowState.Minimized) return;
        var version = ++_evaluationVersion;
        ClearDisplay();

        // Opt-in is the boundary for reading the source and clock at all.
        if (!IsOptedIn)
        {
            Record(new(LocalDiskSpaceRuleStatus.Disabled, "opt_in", null, null, null, null, false));
            return;
        }

        if (!TryParseThreshold(_thresholdBox.Text, out var threshold))
        {
            Record(new(LocalDiskSpaceRuleStatus.Blocked, "invalid_config", null, null, null, null, false));
            return;
        }

        var configuration = _baseline with { Enabled = true, PrimaryThreshold = threshold };
        if (!configuration.IsValid(out _))
        {
            Record(new(LocalDiskSpaceRuleStatus.Blocked, "invalid_config", null, null, null, null, false));
            return;
        }

        LocalDiskSpaceRuleResult result;
        try
        {
            var now = _utcNow();
            if (version != _evaluationVersion || !_active || _stopped) return;
            // Keep the high-water mark, not the last reading. A later rollback cannot re-admit old evidence.
            if (_highestNowUtc is { } highest && now < highest)
            {
                Record(new(LocalDiskSpaceRuleStatus.Blocked, "clock_changed", null, null, null, null, false));
                return;
            }
            _highestNowUtc = now;

            var source = _sourceProvider();
            if (version != _evaluationVersion || !_active || _stopped) return;
            result = LocalAutomationDiskSpaceRuleEvaluator.Evaluate(
                source.Snapshot, [configuration], source.State, now, _selectedVolume,
                _isSupportedDefaultVolume(_selectedVolume), _developerModeGate());
        }
        catch (Exception)
        {
            if (version == _evaluationVersion && _active && !_stopped)
                Record(new(LocalDiskSpaceRuleStatus.Blocked, "source_unavailable", null, null, null, null, false));
            return;
        }

        if (version == _evaluationVersion && _active && !_stopped)
            Record(result);
    }

    private void Record(LocalDiskSpaceRuleResult result)
    {
        _result = result;
        ShowResult(result);
    }

    private static bool TryParseThreshold(string? text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaximumThresholdTextLength) return false;
        if (!double.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)) return false;
        return double.IsFinite(value);
    }

    private void ShowResult(LocalDiskSpaceRuleResult result)
    {
        _statusText.Text = _labels.StatusName(result.Status);
        _reasonText.Text = _labels.Reason(result.Reason);
        _measurementText.Text = result is { FreeBytes: { } free, CapacityBytes: { } capacity, UsedPercent: { } percent }
            ? string.Format(_localization.Culture, _labels.MeasurementFormat, free, capacity, percent)
            : string.Empty;
        var routeAvailable = _scopedReviewRoute is not null || _reviewRoute is not null;
        var sessionAllowed = true;
        if (_maintenanceSession is not null)
        {
            // No clock or data read before the explicit session opt-in.
            if (IsOptedIn)
            {
                try { sessionAllowed = _maintenanceSession.CanOpen(_utcNow()); }
                catch { sessionAllowed = false; }
            }
            else sessionAllowed = false;
            var text = AutomationMaintenanceHistoryText.Format(_maintenanceSession, _localization);
            if (!string.Equals(_historyText.Text,text,StringComparison.Ordinal)) _historyText.Text=text;
        }
        _reviewButton.IsEnabled = result.RouteReviewAllowed && routeAvailable && sessionAllowed && !_stopped && _active;
    }

    private void OnReviewClick(object sender, RoutedEventArgs eventArgs)
    {
        if (_stopped || !_active || !_result.RouteReviewAllowed || (_scopedReviewRoute is null && _reviewRoute is null)) return;
        // Re-evaluate the exact cached source and current gates on the explicit click; never use a stale enabled button.
        Reevaluate();
        if (_stopped || !_active || !_reviewButton.IsEnabled || !_result.RouteReviewAllowed) return;
        if (_scopedReviewRoute is not null)
        {
            if (!TryParseThreshold(_thresholdBox.Text,out var threshold)) return;
            var configuration=_baseline with {Enabled=true,PrimaryThreshold=threshold};
            bool Revalidate()
            {
                if (_stopped || !_active || !IsOptedIn || !TryParseThreshold(_thresholdBox.Text,out var current) || current!=threshold)
                    return false;
                Reevaluate();
                // Revalidate the live rule, independent of history's active-review button gating.
                return !_stopped && _active && IsOptedIn && _result.RouteReviewAllowed &&
                    string.Equals(_result.Volume,_selectedVolume,StringComparison.OrdinalIgnoreCase);
            }
            _scopedReviewRoute(new(_selectedVolume,configuration,Revalidate));
            Reload();
            return;
        }
        // Legacy injected test seam only. Production uses the scoped route.
        _reviewRoute!(_selectedVolume);
    }

    private sealed record Labels(
        string Title,
        string Intro,
        string Enable,
        string Threshold,
        string TargetFormat,
        string MeasurementFormat,
        string Review,
        string Note,
        string ScopedReview,
        string ScopedNote,
        string Disabled,
        string NotTriggered,
        string Insufficient,
        string LowSpace,
        string Blocked,
        string Generic,
        Dictionary<string, string> Reasons)
    {
        public string StatusName(LocalDiskSpaceRuleStatus status) => status switch
        {
            LocalDiskSpaceRuleStatus.Disabled => Disabled,
            LocalDiskSpaceRuleStatus.NotTriggered => NotTriggered,
            LocalDiskSpaceRuleStatus.Insufficient => Insufficient,
            LocalDiskSpaceRuleStatus.LowSpaceEvidence => LowSpace,
            _ => Blocked
        };

        public string Reason(string code) => Reasons.TryGetValue(code, out var text) ? text : Generic;

        public static Labels For(string languageCode) => languageCode switch
        {
            "cs-CZ" => Czech,
            "de" => German,
            _ => English
        };

        private static readonly Labels English = new(
            Title: "Low free space evidence (read-only)",
            Intro: "This separate read-only panel inspects only capacity evidence already cached by the dashboard for the selected volume, not the synthetic scenarios below. It never probes, deletes, moves or frees anything, and it never claims a repair.",
            Enable: "Show low free space evidence for this session",
            Threshold: "Minimum free space (% of capacity); 1–25 %",
            TargetFormat: "Selected volume: {0}",
            MeasurementFormat: "Cached evidence: {0:N0} B free of {1:N0} B ({2:0.#} % used).",
            Review: "Review default volume in maintenance…",
            Note: "Low space here is an observation, not repair eligibility, a reversible capability, a Temp footprint, freed space or a completed repair. Any review only opens the existing read-only maintenance preview for the supported default volume and still requires its own approval; nothing is cleaned automatically.",
            ScopedReview: "Open real Temp quarantine review",
            ScopedNote: "This button opens a real maintenance review for the current user’s default Temp folder, not a simulation. In Developer mode, inspect the exact file preview and separately confirm the move; service approval and fresh evidence are still required. Each move is checked against the actual source and quarantine paths. Files are not deleted and can be reviewed or restored in standalone maintenance. Same-volume quarantine does not itself free disk space. Nothing runs automatically.",
            Disabled: "Off",
            NotTriggered: "Enough free space",
            Insufficient: "Not enough evidence",
            LowSpace: "Low free space observed",
            Blocked: "Unavailable",
            Generic: "The cached capacity evidence cannot be evaluated safely right now.",
            Reasons: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["opt_in"] = "Low free space evidence is off. Turn it on for this session to evaluate cached capacity evidence.",
                ["rule_disabled"] = "Low free space evidence is off. Turn it on for this session to evaluate cached capacity evidence.",
                ["invalid_config"] = "The entered free space threshold is not valid. Enter a value within the displayed range (use a decimal point).",
                ["rule_configuration_invalid"] = "The low free space rule configuration is not valid.",
                ["rule_configuration_missing"] = "The low free space rule configuration is not available.",
                ["rule_configuration_ambiguous"] = "The low free space rule configuration is not available.",
                ["missing_snapshot_or_configuration"] = "Cached capacity evidence is not available.",
                ["kill_switch_active"] = "Automation is paused by the kill switch, so no evidence is shown.",
                ["source_not_connected"] = "The data source is not connected, so no evidence is shown.",
                ["snapshot_degraded"] = "The dashboard is marked as degraded, so no evidence is shown.",
                ["unknown_mode"] = "The dashboard mode is unknown, so no evidence is shown.",
                ["target_invalid"] = "The selected volume could not be identified safely.",
                ["target_not_found"] = "The selected volume has no cached capacity evidence.",
                ["target_ambiguous"] = "The selected volume appears more than once, so its evidence cannot be trusted.",
                ["volume_evidence_partial"] = "Cached capacity evidence for the volumes is incomplete.",
                ["volume_list_too_large"] = "Cached capacity evidence contains an unexpected number of volumes.",
                ["disk_state_not_current"] = "The cached capacity evidence is not current.",
                ["snapshot_not_fresh"] = "The cached dashboard snapshot is not current.",
                ["volume_not_current"] = "The selected volume's capacity evidence is not current.",
                ["volume_measurement_invalid"] = "The selected volume's free or capacity values are inconsistent.",
                ["above_threshold"] = "Observed free space is at or above the configured threshold.",
                ["review_route_unsupported"] = "Low free space was observed, but no supported review route exists for this volume.",
                ["review_route_no_current_recommendation"] = "Low free space was observed, but there is no current supported recommendation for a review.",
                ["low_free_space_review_available"] = "Observed free space is below the threshold. A separate review can be opened; this is not repair eligibility or freed space.",
                ["low_free_space_review_requires_developer"] = "Observed free space is below the threshold, but the review requires Developer mode.",
                ["low_free_space_review_policy_restricted"] = "Observed free space is below the threshold. Current dashboard limitations prevent opening a maintenance review.",
                ["low_free_space_review_unavailable"] = "Observed free space is below the threshold, but no current supported review is available for this volume.",
                ["clock_changed"] = "The system clock moved backwards, so older evidence was discarded.",
                ["source_unavailable"] = "The data source is currently unavailable, so no evidence is shown."
            });

        private static readonly Labels Czech = new(
            Title: "Důkazy o nedostatku místa (jen čtení)",
            Intro: "Tento samostatný panel jen pro čtení zkoumá pouze údaje o kapacitě, které už dashboard uložil pro vybraný svazek, nikoli simulované scénáře níže. Nic nezkoumá, nemaže, nepřesouvá ani neuvolňuje a nikdy netvrdí opravu.",
            Enable: "Zobrazovat důkazy o nedostatku místa pro tuto relaci",
            Threshold: "Minimální volné místo (% kapacity); 1–25 %",
            TargetFormat: "Vybraný svazek: {0}",
            MeasurementFormat: "Uložené údaje: {0:N0} B volných z {1:N0} B ({2:0.#} % využito).",
            Review: "Prohlédnout výchozí svazek v údržbě…",
            Note: "Nedostatek místa je zde pouze pozorování, nikoli nárok na opravu, vratná možnost, velikost složky Temp, uvolněné místo ani dokončená oprava. Prohlídka pouze otevře stávající náhled údržby jen pro čtení podporovaného výchozího svazku a stále vyžaduje vlastní schválení; nic se nečistí automaticky.",
            ScopedReview: "Otevřít skutečnou kontrolu karantény Temp",
            ScopedNote: "Toto tlačítko otevře skutečnou kontrolu údržby výchozí složky Temp aktuálního uživatele, nikoli simulaci. Ve vývojářském režimu zkontrolujte přesný náhled souborů a přesun samostatně potvrďte; nadále je nutné schválení služby a aktuální důkazy. Každý přesun se ověřuje podle skutečné zdrojové a karanténní cesty. Soubory se nemažou a lze je zkontrolovat nebo obnovit v samostatné údržbě. Karanténa na stejném svazku sama neuvolňuje místo. Nic se neprovádí automaticky.",
            Disabled: "Vypnuto",
            NotTriggered: "Dostatek volného místa",
            Insufficient: "Nedostatek důkazů",
            LowSpace: "Pozorován nedostatek volného místa",
            Blocked: "Nedostupné",
            Generic: "Uložené údaje o kapacitě nelze právě bezpečně vyhodnotit.",
            Reasons: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["opt_in"] = "Zobrazování nedostatku místa je vypnuté. Zapněte je pro tuto relaci, aby se uložené údaje o kapacitě vyhodnotily.",
                ["rule_disabled"] = "Zobrazování nedostatku místa je vypnuté. Zapněte je pro tuto relaci, aby se uložené údaje o kapacitě vyhodnotily.",
                ["invalid_config"] = "Zadaný limit volného místa není platný. Zadejte hodnotu v zobrazeném rozsahu (s desetinnou tečkou).",
                ["rule_configuration_invalid"] = "Konfigurace pravidla pro nedostatek místa není platná.",
                ["rule_configuration_missing"] = "Konfigurace pravidla pro nedostatek místa není dostupná.",
                ["rule_configuration_ambiguous"] = "Konfigurace pravidla pro nedostatek místa není dostupná.",
                ["missing_snapshot_or_configuration"] = "Uložené údaje o kapacitě nejsou dostupné.",
                ["kill_switch_active"] = "Automatizace je pozastavena hlavním vypínačem, proto se nic nezobrazuje.",
                ["source_not_connected"] = "Zdroj dat není připojený, proto se nic nezobrazuje.",
                ["snapshot_degraded"] = "Dashboard je označen jako omezený, proto se nic nezobrazuje.",
                ["unknown_mode"] = "Režim dashboardu je neznámý, proto se nic nezobrazuje.",
                ["target_invalid"] = "Vybraný svazek nešlo bezpečně identifikovat.",
                ["target_not_found"] = "Pro vybraný svazek nejsou uložené údaje o kapacitě.",
                ["target_ambiguous"] = "Vybraný svazek je uveden víckrát, proto jeho údajům nelze věřit.",
                ["volume_evidence_partial"] = "Uložené údaje o kapacitě svazků jsou neúplné.",
                ["volume_list_too_large"] = "Uložené údaje o kapacitě obsahují neočekávaný počet svazků.",
                ["disk_state_not_current"] = "Uložené údaje o kapacitě nejsou aktuální.",
                ["snapshot_not_fresh"] = "Uložený snapshot dashboardu není aktuální.",
                ["volume_not_current"] = "Údaje o kapacitě vybraného svazku nejsou aktuální.",
                ["volume_measurement_invalid"] = "Hodnoty volného místa nebo kapacity vybraného svazku jsou nekonzistentní.",
                ["above_threshold"] = "Pozorované volné místo je na zadaném limitu nebo nad ním.",
                ["review_route_unsupported"] = "Byl pozorován nedostatek místa, ale pro tento svazek neexistuje podporovaná cesta prohlídky.",
                ["review_route_no_current_recommendation"] = "Byl pozorován nedostatek místa, ale neexistuje aktuální podporované doporučení pro prohlídku.",
                ["low_free_space_review_available"] = "Pozorované volné místo je pod limitem. Lze otevřít samostatnou prohlídku; nejde o nárok na opravu ani o uvolněné místo.",
                ["low_free_space_review_requires_developer"] = "Pozorované volné místo je pod limitem, ale prohlídka vyžaduje vývojářský režim.",
                ["low_free_space_review_policy_restricted"] = "Pozorované volné místo je pod limitem. Aktuální omezení přehledu brání otevření prohlídky údržby.",
                ["low_free_space_review_unavailable"] = "Pozorované volné místo je pod limitem, ale aktuální podporovaná prohlídka tohoto svazku není dostupná.",
                ["clock_changed"] = "Systémové hodiny se posunuly zpět, proto byly starší důkazy zahozeny.",
                ["source_unavailable"] = "Zdroj dat právě není dostupný, proto se nic nezobrazuje."
            });

        private static readonly Labels German = new(
            Title: "Hinweise auf wenig freien Speicher (nur lesen)",
            Intro: "Dieses separate Nur-Lese-Feld prüft nur die bereits im Dashboard zwischengespeicherten Kapazitätsdaten des ausgewählten Volumes, nicht die Simulation unten. Es fragt nichts neu ab, löscht, verschiebt oder gibt nichts frei und behauptet keine Reparatur.",
            Enable: "Hinweise auf wenig freien Speicher für diese Sitzung anzeigen",
            Threshold: "Mindestens freier Speicher (% der Kapazität); 1–25 %",
            TargetFormat: "Ausgewähltes Volume: {0}",
            MeasurementFormat: "Zwischengespeicherte Daten: {0:N0} B frei von {1:N0} B ({2:0.#} % belegt).",
            Review: "Standardvolume in der Wartung prüfen…",
            Note: "Wenig Speicher ist hier nur eine Beobachtung, kein Anspruch auf Reparatur, keine umkehrbare Fähigkeit, keine Temp-Größe, kein freigegebener Speicher und keine abgeschlossene Reparatur. Eine Prüfung öffnet nur die bestehende Nur-Lese-Wartungsvorschau für das unterstützte Standardvolume und erfordert weiterhin eine eigene Zustimmung; es wird nichts automatisch bereinigt.",
            ScopedReview: "Echte Temp-Quarantäneprüfung öffnen",
            ScopedNote: "Diese Schaltfläche öffnet eine echte Wartungsprüfung für den Standard-Temp-Ordner des aktuellen Benutzers, keine Simulation. Im Entwicklermodus die genaue Dateivorschau prüfen und das Verschieben separat bestätigen; Dienstfreigabe und aktuelle Nachweise bleiben erforderlich. Jede Verschiebung wird anhand des tatsächlichen Quell- und Quarantänepfads geprüft. Dateien werden nicht gelöscht und können in der separaten Wartung geprüft oder wiederhergestellt werden. Quarantäne auf demselben Volume gibt selbst keinen Speicher frei. Nichts läuft automatisch.",
            Disabled: "Aus",
            NotTriggered: "Genug freier Speicher",
            Insufficient: "Nicht genug Belege",
            LowSpace: "Wenig freier Speicher beobachtet",
            Blocked: "Nicht verfügbar",
            Generic: "Die zwischengespeicherten Kapazitätsdaten können gerade nicht sicher bewertet werden.",
            Reasons: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["opt_in"] = "Die Hinweise auf wenig freien Speicher sind aus. Schalten Sie sie für diese Sitzung ein, um die Kapazitätsdaten zu bewerten.",
                ["rule_disabled"] = "Die Hinweise auf wenig freien Speicher sind aus. Schalten Sie sie für diese Sitzung ein, um die Kapazitätsdaten zu bewerten.",
                ["invalid_config"] = "Der eingegebene Grenzwert für freien Speicher ist ungültig. Geben Sie einen Wert im angezeigten Bereich ein (mit Dezimalpunkt).",
                ["rule_configuration_invalid"] = "Die Regelkonfiguration für wenig freien Speicher ist ungültig.",
                ["rule_configuration_missing"] = "Die Regelkonfiguration für wenig freien Speicher ist nicht verfügbar.",
                ["rule_configuration_ambiguous"] = "Die Regelkonfiguration für wenig freien Speicher ist nicht verfügbar.",
                ["missing_snapshot_or_configuration"] = "Zwischengespeicherte Kapazitätsdaten sind nicht verfügbar.",
                ["kill_switch_active"] = "Die Automatisierung ist durch den Hauptschalter pausiert, daher wird nichts angezeigt.",
                ["source_not_connected"] = "Die Datenquelle ist nicht verbunden, daher wird nichts angezeigt.",
                ["snapshot_degraded"] = "Das Dashboard ist als eingeschränkt markiert, daher wird nichts angezeigt.",
                ["unknown_mode"] = "Der Dashboard-Modus ist unbekannt, daher wird nichts angezeigt.",
                ["target_invalid"] = "Das ausgewählte Volume konnte nicht sicher identifiziert werden.",
                ["target_not_found"] = "Für das ausgewählte Volume liegen keine zwischengespeicherten Kapazitätsdaten vor.",
                ["target_ambiguous"] = "Das ausgewählte Volume erscheint mehrfach, daher sind seine Daten nicht vertrauenswürdig.",
                ["volume_evidence_partial"] = "Die zwischengespeicherten Kapazitätsdaten der Volumes sind unvollständig.",
                ["volume_list_too_large"] = "Die zwischengespeicherten Kapazitätsdaten enthalten eine unerwartete Anzahl von Volumes.",
                ["disk_state_not_current"] = "Die zwischengespeicherten Kapazitätsdaten sind nicht aktuell.",
                ["snapshot_not_fresh"] = "Der zwischengespeicherte Dashboard-Snapshot ist nicht aktuell.",
                ["volume_not_current"] = "Die Kapazitätsdaten des ausgewählten Volumes sind nicht aktuell.",
                ["volume_measurement_invalid"] = "Die Werte für freien Speicher oder Kapazität des ausgewählten Volumes sind inkonsistent.",
                ["above_threshold"] = "Der beobachtete freie Speicher liegt am oder über dem Grenzwert.",
                ["review_route_unsupported"] = "Wenig freier Speicher wurde beobachtet, aber für dieses Volume gibt es keine unterstützte Prüfroute.",
                ["review_route_no_current_recommendation"] = "Wenig freier Speicher wurde beobachtet, aber es gibt keine aktuelle unterstützte Empfehlung für eine Prüfung.",
                ["low_free_space_review_available"] = "Der beobachtete freie Speicher liegt unter dem Grenzwert. Eine separate Prüfung kann geöffnet werden; das ist kein Anspruch auf Reparatur und kein freigegebener Speicher.",
                ["low_free_space_review_requires_developer"] = "Der beobachtete freie Speicher liegt unter dem Grenzwert, aber die Prüfung erfordert den Entwicklermodus.",
                ["low_free_space_review_policy_restricted"] = "Der beobachtete freie Speicher liegt unter dem Grenzwert. Aktuelle Dashboard-Einschränkungen verhindern eine Wartungsprüfung.",
                ["low_free_space_review_unavailable"] = "Der beobachtete freie Speicher liegt unter dem Grenzwert, aber eine aktuelle unterstützte Prüfung ist für dieses Volume nicht verfügbar.",


                ["clock_changed"] = "Die Systemuhr wurde zurückgestellt, daher wurden ältere Belege verworfen.",
                ["source_unavailable"] = "Die Datenquelle ist gerade nicht verfügbar, daher wird nichts angezeigt."
            });
    }
}
