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

internal sealed record LocalCpuGuidanceSource(DashboardSnapshot? Snapshot, string State);

/// <summary>
/// Reusable, read-only live CPU guidance panel. It only reads the cached
/// dashboard snapshot supplied by the owner and never probes, executes or
/// changes anything. Session-only and disabled until the user opts in.
/// </summary>
internal sealed class LocalAutomationCpuGuidanceView : GroupBox
{
    private const int MaximumThresholdTextLength = 6;
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);

    private readonly AutomationLocalization _localization;
    private readonly Labels _labels;
    private readonly Func<LocalCpuGuidanceSource> _sourceProvider;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly RuleConfiguration _baseline;
    private readonly DispatcherTimer _timer;

    private readonly CheckBox _enableCheck;
    private readonly TextBlock _thresholdLabel;
    private readonly TextBlock _secondsLabel;
    private readonly TextBox _thresholdBox;
    private readonly TextBox _secondsBox;
    private readonly TextBlock _statusText;
    private readonly TextBlock _reasonText;
    private readonly TextBlock _coverageText;

    private bool _ready;
    private bool _active;
    private bool _stopped;
    private DateTimeOffset? _highestNowUtc;
    private long _evaluationVersion;
    private Window? _hostWindow;

    internal LocalAutomationCpuGuidanceView(
        AutomationLocalization localization,
        Func<LocalCpuGuidanceSource> sourceProvider,
        Func<DateTimeOffset> utcNow)
    {
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
        _sourceProvider = sourceProvider ?? throw new ArgumentNullException(nameof(sourceProvider));
        _utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
        _labels = Labels.For(_localization.LanguageCode);
        _baseline = RuleConfiguration.Default(RuleId.SustainedCpuLoadGuidance);

        Margin = new Thickness(0, 0, 0, 12);
        Header = _labels.Title;
        AutomationProperties.SetName(this, _labels.Title);

        var intro = new TextBlock
        {
            Text = _labels.Intro,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };

        _enableCheck = new CheckBox
        {
            IsChecked = false,
            Content = _labels.Enable
        };
        _enableCheck.Checked += OnOptInChanged;
        _enableCheck.Unchecked += OnOptInChanged;
        AutomationProperties.SetName(_enableCheck, _labels.Enable);

        _thresholdLabel = new TextBlock { Text = _labels.Threshold, VerticalAlignment = VerticalAlignment.Center };
        _secondsLabel = new TextBlock { Text = _labels.Seconds, VerticalAlignment = VerticalAlignment.Center };
        _thresholdBox = new TextBox
        {
            MaxLength = MaximumThresholdTextLength,
            Text = _baseline.PrimaryThreshold.ToString("0.##", CultureInfo.InvariantCulture)
        };
        _secondsBox = new TextBox
        {
            MaxLength = MaximumThresholdTextLength,
            Text = _baseline.SecondaryThreshold.ToString("0.##", CultureInfo.InvariantCulture)
        };
        _thresholdBox.TextChanged += OnConfigurationChanged;
        _secondsBox.TextChanged += OnConfigurationChanged;
        AutomationProperties.SetName(_thresholdBox, _labels.Threshold);
        AutomationProperties.SetName(_secondsBox, _labels.Seconds);

        var settings = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        settings.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        settings.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        settings.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        settings.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _thresholdLabel.Margin = new Thickness(0, 0, 8, 4);
        _secondsLabel.Margin = new Thickness(0, 0, 8, 0);
        _thresholdBox.Margin = new Thickness(0, 0, 0, 4);
        Grid.SetRow(_thresholdLabel, 0);
        Grid.SetColumn(_thresholdLabel, 0);
        Grid.SetRow(_thresholdBox, 0);
        Grid.SetColumn(_thresholdBox, 1);
        Grid.SetRow(_secondsLabel, 1);
        Grid.SetColumn(_secondsLabel, 0);
        Grid.SetRow(_secondsBox, 1);
        Grid.SetColumn(_secondsBox, 1);
        settings.Children.Add(_thresholdLabel);
        settings.Children.Add(_thresholdBox);
        settings.Children.Add(_secondsLabel);
        settings.Children.Add(_secondsBox);

        _statusText = new TextBlock { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 4) };
        _reasonText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        _coverageText = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        var note = new TextBlock
        {
            Text = _labels.ObservedNote,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0)
        };

        var content = new StackPanel();
        content.Children.Add(intro);
        content.Children.Add(_enableCheck);
        content.Children.Add(settings);
        content.Children.Add(_statusText);
        content.Children.Add(_reasonText);
        content.Children.Add(_coverageText);
        content.Children.Add(note);
        Content = content;

        _timer = new DispatcherTimer { Interval = RefreshInterval };
        _timer.Tick += OnTimerTick;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;

        ShowStatus(LocalCpuGuidanceStatus.Disabled, "opt_in", sampleCount: 0, span: TimeSpan.Zero);
        _ready = true;
    }

    internal bool IsOptedIn => _enableCheck.IsChecked == true;
    internal bool IsStopped => _stopped;
    internal bool IsTimerRunning => _timer.IsEnabled;
    internal string HeaderText => Header as string ?? string.Empty;
    internal string StatusText => _statusText.Text;
    internal string ReasonText => _reasonText.Text;
    internal string CoverageText => _coverageText.Text;

    internal void SetOptInForTest(bool optedIn)
    {
        if (_stopped) return;
        _enableCheck.IsChecked = optedIn;
    }

    internal void SetThresholdsForTest(string threshold, string seconds)
    {
        if (_stopped) return;
        _thresholdBox.Text = threshold;
        _secondsBox.Text = seconds;
    }

    /// <summary>Reevaluates immediately from cached evidence. Never issues live probes.</summary>
    internal void Reload()
    {
        Dispatcher.VerifyAccess();
        if (_stopped || !_active) return;
        Reevaluate();
    }

    /// <summary>Permanently stops the panel and clears any previously shown guidance.</summary>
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
        _secondsBox.TextChanged -= OnConfigurationChanged;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        IsVisibleChanged -= OnIsVisibleChanged;
        DetachHostWindow();
        _statusText.Text = string.Empty;
        _reasonText.Text = string.Empty;
        _coverageText.Text = string.Empty;
    }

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
        _coverageText.Text = string.Empty;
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
            ShowStatus(LocalCpuGuidanceStatus.Disabled, "opt_in", 0, TimeSpan.Zero);
            return;
        }

        if (!TryBuildConfiguration(out var configuration))
        {
            ShowStatus(LocalCpuGuidanceStatus.Blocked, "invalid_config", 0, TimeSpan.Zero);
            return;
        }

        LocalCpuGuidanceResult result;
        try
        {
            var now = _utcNow();
            if (version != _evaluationVersion || !_active || _stopped) return;
            // Keep the high-water mark, not the last (possibly regressed) reading.
            // Repeated reevaluations during a rollback cannot re-admit old evidence.
            if (_highestNowUtc is { } highest && now < highest)
            {
                ShowStatus(LocalCpuGuidanceStatus.Blocked, "clock_changed", 0, TimeSpan.Zero);
                return;
            }
            _highestNowUtc = now;

            var source = _sourceProvider();
            if (version != _evaluationVersion || !_active || _stopped) return;
            result = LocalAutomationCpuGuidanceEvaluator.Evaluate(
                source.Snapshot, [configuration], source.State, now);
        }
        catch (Exception)
        {
            if (version == _evaluationVersion && _active && !_stopped)
                ShowStatus(LocalCpuGuidanceStatus.Blocked, "source_unavailable", 0, TimeSpan.Zero);
            return;
        }

        if (version == _evaluationVersion && _active && !_stopped)
            ShowStatus(result.Status, result.Reason, result.SampleCount, result.ObservedSpan);
    }

    private bool TryBuildConfiguration(out RuleConfiguration configuration)
    {
        configuration = _baseline;
        if (!TryParseInvariant(_thresholdBox.Text, out var threshold) ||
            !TryParseInvariant(_secondsBox.Text, out var seconds))
            return false;

        var candidate = _baseline with
        {
            Enabled = _enableCheck.IsChecked == true,
            PrimaryThreshold = threshold,
            SecondaryThreshold = seconds
        };
        if (!candidate.IsValid(out _))
            return false;

        configuration = candidate;
        return true;
    }

    private static bool TryParseInvariant(string? text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaximumThresholdTextLength) return false;
        if (!double.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)) return false;
        if (!double.IsFinite(value)) return false;
        return true;
    }

    private void ShowStatus(LocalCpuGuidanceStatus status, string reasonCode, int sampleCount, TimeSpan span)
    {
        _statusText.Text = _labels.StatusName(status);
        _reasonText.Text = _labels.Reason(reasonCode);
        _coverageText.Text = sampleCount > 0
            ? string.Format(_localization.Culture, _labels.CoverageFormat, sampleCount, span.TotalSeconds)
            : string.Empty;
    }

    private sealed record Labels(
        string Title,
        string Intro,
        string Enable,
        string Threshold,
        string Seconds,
        string CoverageFormat,
        string ObservedNote,
        string Disabled,
        string NotTriggered,
        string Insufficient,
        string Eligible,
        string Blocked,
        string Generic,
        Dictionary<string, string> Reasons)
    {
        public string StatusName(LocalCpuGuidanceStatus status) => status switch
        {
            LocalCpuGuidanceStatus.Disabled => Disabled,
            LocalCpuGuidanceStatus.NotTriggered => NotTriggered,
            LocalCpuGuidanceStatus.Insufficient => Insufficient,
            LocalCpuGuidanceStatus.EligibleGuidance => Eligible,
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
            Title: "Live CPU guidance (read-only)",
            Intro: "This separate live panel reads only CPU evidence already cached by the dashboard, not the synthetic scenario below. It never probes, starts, stops or changes anything on this PC.",
            Enable: "Show live CPU guidance for this session",
            Threshold: "CPU threshold (50–100 %)",
            Seconds: "Required period (15–3600 s)",
            CoverageFormat: "Observed {0} one-minute minima over {1:0} s.",
            ObservedNote: "The dashboard reports observed one-minute minima, not a continuous CPU waveform. A sustained period is shown only when the trailing run of these observed minima covers the required duration. Only the most recent five minutes of evidence can count; longer periods cannot yet be proven.",
            Disabled: "Off",
            NotTriggered: "Below threshold",
            Insufficient: "Not enough evidence",
            Eligible: "Guidance available",
            Blocked: "Unavailable",
            Generic: "The cached evidence cannot be evaluated safely right now.",
            Reasons: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["opt_in"] = "Live guidance is off. Turn it on for this session to evaluate cached evidence.",
                ["rule_disabled"] = "Live guidance is off. Turn it on for this session to evaluate cached evidence.",
                ["invalid_config"] = "The entered threshold or duration is not valid. Enter a value within the displayed range (use a decimal point).",
                ["rule_configuration_invalid"] = "The entered threshold or duration is not valid. Enter a value within the displayed range (use a decimal point).",
                ["rule_configuration_missing"] = "The CPU guidance rule configuration is not available.",
                ["rule_configuration_ambiguous"] = "The CPU guidance rule configuration is not available.",
                ["missing_snapshot_or_configuration"] = "Cached CPU evidence is not available.",
                ["kill_switch_active"] = "Automation is paused by the main switch, so guidance is not shown.",
                ["source_not_connected"] = "The data source is not connected, so guidance is not shown.",
                ["snapshot_degraded"] = "The dashboard is marked as limited, so guidance is not shown.",
                ["unknown_mode"] = "The dashboard mode is not recognized, so guidance is not shown.",
                ["snapshot_not_fresh"] = "The cached CPU evidence is not current.",
                ["current_cpu_not_current"] = "The current CPU reading is not current.",
                ["cpu_state_not_current"] = "The current CPU reading is not current.",
                ["future_sample"] = "The cached CPU samples are not consistent with the current time.",
                ["cpu_history_missing"] = "Cached CPU history is incomplete or inconsistent.",
                ["invalid_sample"] = "Cached CPU history is incomplete or inconsistent.",
                ["sample_limit_exceeded"] = "Cached CPU history is incomplete or inconsistent.",
                ["samples_not_chronological"] = "Cached CPU history is incomplete or inconsistent.",
                ["sample_gap_or_bucket_mismatch"] = "Cached CPU history is incomplete or inconsistent.",
                ["current_cpu_mismatch"] = "Cached CPU history is incomplete or inconsistent.",
                ["threshold_not_met"] = "The current CPU reading is below the selected threshold.",
                ["sustained_duration_not_proven"] = "The contiguous trailing run of observed minima does not yet cover the required duration.",
                ["observed_trailing_minima"] = "The contiguous trailing run of observed one-minute minima covers the required duration. This is guidance only, not an action that was taken.",
                ["clock_changed"] = "The system clock moved backwards, so older guidance was cleared.",
                ["source_unavailable"] = "The data source is unavailable right now, so guidance is not shown."
            });

        private static readonly Labels Czech = new(
            Title: "Živé doporučení pro CPU (jen čtení)",
            Intro: "Tento samostatný panel vychází ze skutečných údajů o CPU uložených v přehledu, nikoli ze simulace níže. Nic zde neměří, nespouští, nezastavuje ani nemění.",
            Enable: "Zobrazit živé doporučení pro CPU v této relaci",
            Threshold: "Prahová hodnota CPU (50–100 %)",
            Seconds: "Požadované trvání (15–3600 s)",
            CoverageFormat: "Pozorováno {0} minutových minim za {1:0} s.",
            ObservedNote: "Přehled uvádí pozorovaná minutová minima, nikoli spojitý průběh CPU. Trvání se zobrazí jen tehdy, když souvislá koncová řada těchto pozorovaných minim pokrývá požadovanou dobu. Započítat lze nejvýše posledních pět minut údajů; delší období proto zatím nelze doložit.",
            Disabled: "Vypnuto",
            NotTriggered: "Pod prahem",
            Insufficient: "Málo důkazů",
            Eligible: "Doporučení k dispozici",
            Blocked: "Nedostupné",
            Generic: "Uložené důkazy nyní nelze bezpečně vyhodnotit.",
            Reasons: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["opt_in"] = "Živé doporučení je vypnuté. Zapněte jej pro tuto relaci, aby se uložené důkazy vyhodnotily.",
                ["rule_disabled"] = "Živé doporučení je vypnuté. Zapněte jej pro tuto relaci, aby se uložené důkazy vyhodnotily.",
                ["invalid_config"] = "Zadaný práh nebo trvání není platné. Zadejte hodnotu v uvedeném rozsahu (desetinnou tečkou).",
                ["rule_configuration_invalid"] = "Zadaný práh nebo trvání není platné. Zadejte hodnotu v uvedeném rozsahu (desetinnou tečkou).",
                ["rule_configuration_missing"] = "Nastavení pravidla pro CPU není k dispozici.",
                ["rule_configuration_ambiguous"] = "Nastavení pravidla pro CPU není k dispozici.",
                ["missing_snapshot_or_configuration"] = "Uložené důkazy o CPU nejsou k dispozici.",
                ["kill_switch_active"] = "Automatizace je pozastavená hlavním vypínačem, proto se doporučení nezobrazuje.",
                ["source_not_connected"] = "Zdroj dat není připojený, proto se doporučení nezobrazuje.",
                ["snapshot_degraded"] = "Přehled je označený jako omezený, proto se doporučení nezobrazuje.",
                ["unknown_mode"] = "Režim přehledu není rozpoznaný, proto se doporučení nezobrazuje.",
                ["snapshot_not_fresh"] = "Uložené důkazy o CPU nejsou aktuální.",
                ["current_cpu_not_current"] = "Aktuální údaj o CPU není aktuální.",
                ["cpu_state_not_current"] = "Aktuální údaj o CPU není aktuální.",
                ["future_sample"] = "Uložené vzorky CPU neodpovídají aktuálnímu času.",
                ["cpu_history_missing"] = "Uložená historie CPU je neúplná nebo nekonzistentní.",
                ["invalid_sample"] = "Uložená historie CPU je neúplná nebo nekonzistentní.",
                ["sample_limit_exceeded"] = "Uložená historie CPU je neúplná nebo nekonzistentní.",
                ["samples_not_chronological"] = "Uložená historie CPU je neúplná nebo nekonzistentní.",
                ["sample_gap_or_bucket_mismatch"] = "Uložená historie CPU je neúplná nebo nekonzistentní.",
                ["current_cpu_mismatch"] = "Uložená historie CPU je neúplná nebo nekonzistentní.",
                ["threshold_not_met"] = "Aktuální údaj o CPU je pod zvolenou prahovou hodnotou.",
                ["sustained_duration_not_proven"] = "Souvislá koncová řada pozorovaných minim zatím nepokrývá požadované trvání.",
                ["observed_trailing_minima"] = "Souvislá koncová řada pozorovaných minutových minim pokrývá požadované trvání. Jde pouze o doporučení, nikoli o provedenou akci.",
                ["clock_changed"] = "Čas počítače se posunul zpět, proto se starší doporučení zrušilo.",
                ["source_unavailable"] = "Zdroj dat právě není dostupný, proto se doporučení nezobrazuje."
            });

        private static readonly Labels German = new(
            Title: "Live-CPU-Hinweis (nur lesen)",
            Intro: "Dieses separate Live-Feld nutzt nur bereits im Dashboard vorhandene CPU-Daten, nicht die Simulation darunter. Es fragt nichts neu ab, startet, beendet oder verändert nichts auf diesem PC.",
            Enable: "Live-CPU-Hinweis für diese Sitzung anzeigen",
            Threshold: "CPU-Schwelle (50–100 %)",
            Seconds: "Erforderliche Dauer (15–3600 s)",
            CoverageFormat: "{0} beobachtete Minutenminima über {1:0} s.",
            ObservedNote: "Das Dashboard meldet beobachtete Minutenminima, keine durchgehende CPU-Kurve. Eine Dauer wird nur angezeigt, wenn die zusammenhängende Endfolge dieser beobachteten Minima die erforderliche Dauer abdeckt. Nur die letzten fünf Minuten der Belege zählen; längere Zeiträume lassen sich derzeit nicht belegen.",
            Disabled: "Aus",
            NotTriggered: "Unter der Schwelle",
            Insufficient: "Nicht genug Belege",
            Eligible: "Hinweis verfügbar",
            Blocked: "Nicht verfügbar",
            Generic: "Die zwischengespeicherten Belege können gerade nicht sicher bewertet werden.",
            Reasons: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["opt_in"] = "Der Live-Hinweis ist aus. Schalten Sie ihn für diese Sitzung ein, um die Belege zu bewerten.",
                ["rule_disabled"] = "Der Live-Hinweis ist aus. Schalten Sie ihn für diese Sitzung ein, um die Belege zu bewerten.",
                ["invalid_config"] = "Die eingegebene Schwelle oder Dauer ist ungültig. Geben Sie einen Wert im angezeigten Bereich ein (mit Dezimalpunkt).",
                ["rule_configuration_invalid"] = "Die eingegebene Schwelle oder Dauer ist ungültig. Geben Sie einen Wert im angezeigten Bereich ein (mit Dezimalpunkt).",
                ["rule_configuration_missing"] = "Die Regelkonfiguration für CPU ist nicht verfügbar.",
                ["rule_configuration_ambiguous"] = "Die Regelkonfiguration für CPU ist nicht verfügbar.",
                ["missing_snapshot_or_configuration"] = "Zwischengespeicherte CPU-Belege sind nicht verfügbar.",
                ["kill_switch_active"] = "Die Automatisierung ist durch den Hauptschalter pausiert, daher wird kein Hinweis angezeigt.",
                ["source_not_connected"] = "Die Datenquelle ist nicht verbunden, daher wird kein Hinweis angezeigt.",
                ["snapshot_degraded"] = "Das Dashboard ist als eingeschränkt markiert, daher wird kein Hinweis angezeigt.",
                ["unknown_mode"] = "Der Dashboard-Modus ist unbekannt, daher wird kein Hinweis angezeigt.",
                ["snapshot_not_fresh"] = "Die zwischengespeicherten CPU-Belege sind nicht aktuell.",
                ["current_cpu_not_current"] = "Der aktuelle CPU-Wert ist nicht aktuell.",
                ["cpu_state_not_current"] = "Der aktuelle CPU-Wert ist nicht aktuell.",
                ["future_sample"] = "Die zwischengespeicherten CPU-Werte passen nicht zur aktuellen Zeit.",
                ["cpu_history_missing"] = "Der zwischengespeicherte CPU-Verlauf ist unvollständig oder inkonsistent.",
                ["invalid_sample"] = "Der zwischengespeicherte CPU-Verlauf ist unvollständig oder inkonsistent.",
                ["sample_limit_exceeded"] = "Der zwischengespeicherte CPU-Verlauf ist unvollständig oder inkonsistent.",
                ["samples_not_chronological"] = "Der zwischengespeicherte CPU-Verlauf ist unvollständig oder inkonsistent.",
                ["sample_gap_or_bucket_mismatch"] = "Der zwischengespeicherte CPU-Verlauf ist unvollständig oder inkonsistent.",
                ["current_cpu_mismatch"] = "Der zwischengespeicherte CPU-Verlauf ist unvollständig oder inkonsistent.",
                ["threshold_not_met"] = "Der aktuelle CPU-Wert liegt unter der gewählten Schwelle.",
                ["sustained_duration_not_proven"] = "Die zusammenhängende Endfolge der beobachteten Minima deckt die erforderliche Dauer noch nicht ab.",
                ["observed_trailing_minima"] = "Die zusammenhängende Endfolge der beobachteten Minutenminima deckt die erforderliche Dauer ab. Dies ist nur ein Hinweis, keine ausgeführte Aktion.",
                ["clock_changed"] = "Die Systemuhr wurde zurückgestellt, daher wurden ältere Hinweise gelöscht.",
                ["source_unavailable"] = "Die Datenquelle ist gerade nicht verfügbar, daher wird kein Hinweis angezeigt."
            });
    }
}
