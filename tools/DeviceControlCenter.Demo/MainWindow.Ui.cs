using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HostAgent.DeviceControlCenter.Diagnostics;
using HostAgent.DeviceControlCenter.Localization;
using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Services;

namespace DeviceControlCenter.Demo;

public partial class MainWindow
{
    private int displayedDeviceCount;
    private int totalDeviceCount;

    private string T(string key, params object?[] arguments) => localization.Text(key, arguments);

    private string LocalizedOrCode(string code) => DeviceCenterViewLogic.LocalizeOrCode(localization, code);

    private string FormatTime(DateTimeOffset timestamp) =>
        timestamp == default
            ? T("CommonUnknown")
            : timestamp.ToLocalTime().ToString("g", localization.Culture);

    private string DescribeOperationResult(OperationResult result)
        => DeviceCenterViewLogic.DescribeOperationResult(localization, result);

    private void ApplyLanguage()
    {
        suppressSelection = true;
        try
        {
            Title = T("AppTitle");
            AppTitleText.Text = T("AppTitle");
            LanguageLabel.Text = T("Language");
            ModeLabel.Text = T("CommonMode");
            SearchLabel.Text = T("SearchLabel");
            FilterLabel.Text = T("FilterLabel");
            SearchBox.ToolTip = T("SearchPlaceholder");
            RefreshButton.Content = T("Refresh");
            CancelButton.Content = T("Cancel");
            OverviewTab.Header = T("SectionOverview");
            AudioTab.Header = T("SectionAudio");
            BluetoothTab.Header = T("SectionBluetooth");
            PrintersTab.Header = T("SectionPrinters");
            MonitorsTab.Header = T("SectionMonitors");
            PeripheralsTab.Header = T("SectionPeripherals");

            LanguageCombo.ItemsSource = DeviceCenterLocalization.Languages;
            LanguageCombo.SelectedValue = localization.LanguageCode;

            ModeCombo.ItemsSource = new[]
            {
                new ComboOption<bool>(false, T("ModeSimulated")),
                new ComboOption<bool>(true, T("ModeLive")),
            };
            ModeCombo.SelectedValue = isLiveMode;

            FilterCombo.ItemsSource = new[]
            {
                new ComboOption<DeviceFilter>(DeviceFilter.All, T("FilterAll")),
                new ComboOption<DeviceFilter>(DeviceFilter.Problems, T("FilterProblems")),
                new ComboOption<DeviceFilter>(DeviceFilter.Available, T("FilterAvailable")),
                new ComboOption<DeviceFilter>(DeviceFilter.Unavailable, T("FilterUnavailable")),
                new ComboOption<DeviceFilter>(DeviceFilter.NotSupported, T("FilterNotSupported")),
            };
            FilterCombo.SelectedValue = filter;

            UpdateModeBadge();
            UpdateFilteredCountText();
        }
        finally
        {
            suppressSelection = false;
        }
    }

    private void BuildAllUi()
    {
        displayedDeviceCount = 0;
        totalDeviceCount = 0;
        BuildOverview();
        BuildAudioSection();
        BuildBluetoothSection();
        BuildPrintersSection();
        BuildMonitorsSection();
        BuildPeripheralsSection();
        UpdateFilteredCountText();
        UpdateModeBadge();
    }

    private void UpdateModeBadge()
    {
        ModeBadgeText.Text = T(isLiveMode ? "ModeBadgeLive" : "ModeBadgeSimulated");
        ModeBadgeBorder.SetResourceReference(Border.BackgroundProperty, isLiveMode ? "GreenSurfaceBrush" : "WarningSurfaceBrush");
        ModeBadgeText.SetResourceReference(TextBlock.ForegroundProperty, isLiveMode ? "GreenBrush" : "WarningBrush");
        ModeHintText.Text = T(isLiveMode ? "CommonLiveHint" : "ModeSimulationHint");
    }

    private void UpdateFilteredCountText()
    {
        if (snapshot is null)
        {
            FilteredCountText.Text = string.Empty;
            return;
        }

        FilteredCountText.Text = T(
            "FilteredSummary",
            displayedDeviceCount.ToString(localization.Culture),
            totalDeviceCount.ToString(localization.Culture));
    }

    private Brush FindBrush(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    private TextBlock CreateText(
        string text,
        double fontSize = 14,
        FontWeight? fontWeight = null,
        Brush? foreground = null,
        Thickness? margin = null,
        bool wrap = true)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            Foreground = foreground ?? FindBrush("InkBrush", Brushes.White),
        };
        if (fontWeight is FontWeight weight)
        {
            block.FontWeight = weight;
        }

        if (margin is Thickness value)
        {
            block.Margin = value;
        }

        return block;
    }

    private Border CreateCard()
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16),
            Margin = new Thickness(0, 0, 0, 12),
        };
        card.SetResourceReference(Border.BackgroundProperty, "CardBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        return card;
    }

    private Button CreateButton(
        string text,
        Action onClick,
        bool primary = false,
        bool enabled = true,
        string? toolTip = null)
    {
        var button = new Button
        {
            Content = text,
            Margin = new Thickness(0, 0, 8, 8),
            MinHeight = 32,
            IsEnabled = enabled,
        };
        if (TryFindResource(primary ? "PrimaryButton" : "SecondaryButton") is Style style)
        {
            button.Style = style;
        }

        if (!string.IsNullOrWhiteSpace(toolTip))
        {
            button.ToolTip = toolTip;
        }

        button.Click += (_, _) => onClick();
        return button;
    }

    private Border CreateBadge(string text, DeviceStatus status)
    {
        var (backgroundKey, foregroundKey) = status switch
        {
            DeviceStatus.Available => ("GreenSurfaceBrush", "GreenBrush"),
            DeviceStatus.Partial or DeviceStatus.Stale => ("WarningSurfaceBrush", "WarningBrush"),
            DeviceStatus.Error => ("ErrorSurfaceBrush", "ErrorBrush"),
            _ => ("AlternateBrush", "MutedBrush"),
        };
        return CreateInlineBadge(text, backgroundKey, foregroundKey, new Thickness(10, 3, 10, 3), 12);
    }

    private Border CreateInlineBadge(
        string text,
        string backgroundKey = "AlternateBrush",
        string foregroundKey = "MutedBrush",
        Thickness? padding = null,
        double fontSize = 11)
    {
        var badge = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = padding ?? new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 6, 4),
            VerticalAlignment = VerticalAlignment.Center,
        };
        badge.SetResourceReference(Border.BackgroundProperty, backgroundKey);
        badge.Child = CreateText(text, fontSize, FontWeights.SemiBold, FindBrush(foregroundKey, Brushes.Gray));
        return badge;
    }

    private Grid CreateHeaderGrid(string title, UIElement badge)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(CreateText(title, 16, FontWeights.SemiBold));
        Grid.SetColumn(badge, 1);
        grid.Children.Add(badge);
        return grid;
    }

    private Border CreateStatTile(string label, string value)
    {
        var tile = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 10, 10),
            MinWidth = 118,
        };
        tile.SetResourceReference(Border.BackgroundProperty, "AlternateBrush");
        var content = new StackPanel();
        content.Children.Add(CreateText(value, 20, FontWeights.SemiBold));
        content.Children.Add(CreateText(label, 12, foreground: FindBrush("MutedBrush", Brushes.Gray)));
        tile.Child = content;
        return tile;
    }

    private void AddLabeledRow(Panel parent, string label, string value)
    {
        var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var labelBlock = CreateText(label, 12, FontWeights.SemiBold, FindBrush("MutedBrush", Brushes.Gray));
        var valueBlock = CreateText(
            string.IsNullOrWhiteSpace(value) ? T("CommonNotAvailable") : value,
            12,
            foreground: FindBrush("InkBrush", Brushes.White));
        Grid.SetColumn(valueBlock, 1);
        row.Children.Add(labelBlock);
        row.Children.Add(valueBlock);
        parent.Children.Add(row);
    }

    private Expander CreateDetailsExpander(IReadOnlyList<DeviceDetailLine> details)
    {
        var expander = new Expander
        {
            IsExpanded = false,
            Margin = new Thickness(0, 10, 0, 0),
            Header = CreateText(T("TechnicalDetails"), 13, FontWeights.SemiBold),
        };
        var content = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        var loaded = false;
        expander.Expanded += (_, _) =>
        {
            if (loaded)
            {
                return;
            }

            loaded = true;
            foreach (var line in details)
            {
                AddLabeledRow(content, line.Label, line.Value);
            }
        };
        expander.Content = content;
        return expander;
    }

    private void AddLoadingCard(Panel parent)
    {
        var card = CreateCard();
        card.Child = CreateText(T("CommonLoading"), 14, foreground: FindBrush("MutedBrush", Brushes.Gray));
        parent.Children.Add(card);
    }

    private void AddEmptyNotice(Panel parent, string emptyKey)
    {
        var key = filter == DeviceFilter.All && string.IsNullOrWhiteSpace(searchQuery) ? emptyKey : "NoItems";
        var card = CreateCard();
        card.Padding = new Thickness(14);
        card.Child = CreateText(T(key), 13, foreground: FindBrush("MutedBrush", Brushes.Gray));
        parent.Children.Add(card);
    }

    private void AddGroupTitle(Panel parent, string titleKey, int count)
    {
        var title = $"{T(titleKey)} ({count.ToString(localization.Culture)})";
        parent.Children.Add(CreateText(title, 15, FontWeights.SemiBold, margin: new Thickness(2, 8, 0, 6)));
    }

    private void AddIssueList(
        Panel parent,
        IEnumerable<DeviceIssue> issues,
        bool showEmpty = false,
        bool includeTitle = false)
    {
        var unique = DistinctIssues(issues);
        if (unique.Count == 0)
        {
            if (showEmpty)
            {
                parent.Children.Add(CreateText(
                    T("OverviewNoIssues"),
                    13,
                    foreground: FindBrush("MutedBrush", Brushes.Gray),
                    margin: new Thickness(0, 6, 0, 0)));
            }

            return;
        }

        if (includeTitle)
        {
            parent.Children.Add(CreateText(
                T("CommonIssues"),
                12,
                FontWeights.SemiBold,
                FindBrush("MutedBrush", Brushes.Gray),
                new Thickness(0, 8, 0, 2)));
        }

        foreach (var issue in unique)
        {
            var brush = issue.Severity switch
            {
                IssueSeverity.Error => FindBrush("ErrorBrush", Brushes.IndianRed),
                IssueSeverity.Warning => FindBrush("WarningBrush", Brushes.Orange),
                _ => FindBrush("MutedBrush", Brushes.Gray),
            };
            parent.Children.Add(CreateText("• " + IssueText(issue), 12, foreground: brush, margin: new Thickness(0, 2, 0, 0)));
        }
    }

    private string IssueText(DeviceIssue issue) => LocalizedOrCode(issue.Code);

    private static IReadOnlyList<DeviceIssue> DistinctIssues(IEnumerable<DeviceIssue> issues) =>
        issues
            .DistinctBy(issue => $"{issue.Code}|{(int)issue.Severity}|{issue.TargetId}")
            .ToArray();

    private IReadOnlyList<DeviceDetailLine> BuildBaseDetails(DeviceRecord record)
    {
        var details = new List<DeviceDetailLine>
        {
            new(T("CommonIdentity"), record.Identity.ToString()),
            new(T("CommonSource"), record.Source),
            new(T("CommonMeasuredAt"), FormatTime(record.MeasuredAt)),
        };
        if (!string.IsNullOrWhiteSpace(record.IdentityFingerprint))
        {
            details.Add(new DeviceDetailLine(T("CommonFingerprint"), record.IdentityFingerprint));
        }

        if (!string.IsNullOrWhiteSpace(record.LimitationCode))
        {
            details.Add(new DeviceDetailLine(T("CommonLimitation"), LocalizedOrCode(record.LimitationCode)));
        }

        return details;
    }

    private bool AddDeviceCard(
        Panel parent,
        DeviceRecord record,
        string subtitle,
        IReadOnlyList<string> summaryLines,
        IReadOnlyList<DeviceDetailLine> specificDetails,
        IReadOnlyList<DeviceIssue>? additionalIssues = null,
        Action<WrapPanel>? addActions = null,
        Action<StackPanel>? addExtraBody = null,
        Brush? subtitleBrush = null,
        FontWeight? subtitleWeight = null)
    {
        var issues = DistinctIssues(record.Issues.Concat(additionalIssues ?? []));
        var details = specificDetails.Concat(BuildBaseDetails(record)).ToArray();
        totalDeviceCount++;

        var statusText = T(DeviceCenterViewLogic.StatusKey(record.Status));
        var searchParts = new List<string?>
        {
            record.DisplayName,
            subtitle,
            record.Identity.StableId,
            record.Identity.ContainerId,
            statusText,
            record.Source,
            record.LimitationCode,
        };
        searchParts.AddRange(summaryLines);
        foreach (var line in details)
        {
            searchParts.Add(line.Label);
            searchParts.Add(line.Value);
        }

        foreach (var issue in issues)
        {
            searchParts.Add(IssueText(issue));
        }

        var searchable = string.Join(' ', searchParts.Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part!));
        if (!DeviceCenterViewLogic.MatchesSearch(searchQuery, searchable))
        {
            return false;
        }

        var hasProblems = DeviceCenterViewLogic.HasProblems(record.Status, issues);
        if (!DeviceCenterViewLogic.MatchesFilter(record.Status, hasProblems, filter))
        {
            return false;
        }

        displayedDeviceCount++;
        var card = CreateCard();
        var body = new StackPanel();
        var titleStack = new StackPanel();
        titleStack.Children.Add(CreateText(record.DisplayName, 16, FontWeights.SemiBold));
        titleStack.Children.Add(CreateText(
            subtitle,
            12,
            subtitleWeight,
            subtitleBrush ?? FindBrush("MutedBrush", Brushes.Gray),
            new Thickness(0, 2, 0, 0)));
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(titleStack);
        var badge = CreateBadge(statusText, record.Status);
        Grid.SetColumn(badge, 1);
        header.Children.Add(badge);
        body.Children.Add(header);

        foreach (var line in summaryLines)
        {
            body.Children.Add(CreateText(line, 13, margin: new Thickness(0, 4, 0, 0)));
        }

        if (issues.Count > 0)
        {
            AddIssueList(body, issues, includeTitle: true);
        }

        if (addActions is not null)
        {
            var actions = new WrapPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 8, 0, 0),
            };
            addActions(actions);
            if (actions.Children.Count > 0)
            {
                body.Children.Add(actions);
            }
        }

        addExtraBody?.Invoke(body);
        body.Children.Add(CreateDetailsExpander(details));
        card.Child = body;
        parent.Children.Add(card);
        return true;
    }

    private StackPanel CreateVolumeControlRow(string label, float? current, Action<float> apply)
    {
        var hasValidVolume = current is float currentValue && float.IsFinite(currentValue);
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 12, 8),
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(CreateText(
            label,
            12,
            foreground: FindBrush("MutedBrush", Brushes.Gray),
            margin: new Thickness(0, 0, 8, 0)));
        var slider = new Slider
        {
            Minimum = 0,
            Maximum = 100,
            Width = 190,
            SmallChange = 1,
            LargeChange = 5,
            IsSnapToTickEnabled = false,
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = hasValidVolume,
        };
        if (hasValidVolume && current is float value)
        {
            slider.Value = Math.Clamp(value * 100.0, 0.0, 100.0);
        }

        var valueText = CreateText(
            hasValidVolume
                ? Math.Round(slider.Value).ToString("0", localization.Culture) + "%"
                : T("CommonNotAvailable"),
            12,
            FontWeights.SemiBold,
            FindBrush("MutedBrush", Brushes.Gray),
            new Thickness(8, 0, 8, 0));
        valueText.MinWidth = 44;
        slider.ValueChanged += (_, _) =>
            valueText.Text = Math.Round(slider.Value).ToString("0", localization.Culture) + "%";
        row.Children.Add(slider);
        row.Children.Add(valueText);
        var applyButton = CreateButton(
            T("CommonApply"),
            () => apply((float)Math.Clamp(slider.Value / 100.0, 0.0, 1.0)),
            enabled: hasValidVolume);
        applyButton.Margin = new Thickness(0, 0, 0, 0);
        row.Children.Add(applyButton);
        return row;
    }

    private SectionSummary? FindSectionSummary(string sectionCode) =>
        snapshot?.Overview.Sections.FirstOrDefault(section =>
            string.Equals(section.SectionCode, sectionCode, StringComparison.Ordinal));

    private string SectionTitle(string sectionCode) => sectionCode switch
    {
        SectionCodes.Audio => T("SectionAudio"),
        SectionCodes.Bluetooth => T("SectionBluetooth"),
        SectionCodes.Printers => T("SectionPrinters"),
        SectionCodes.Monitors => T("SectionMonitors"),
        SectionCodes.Peripherals => T("SectionPeripherals"),
        _ => sectionCode,
    };

    private void AddSectionHeaderCard(
        Panel parent,
        string sectionCode,
        string titleKey,
        Action<WrapPanel>? addActions = null,
        Action<StackPanel>? addBody = null)
    {
        var card = CreateCard();
        var content = new StackPanel();
        var section = FindSectionSummary(sectionCode);
        if (section is not null)
        {
            content.Children.Add(CreateHeaderGrid(
                T(titleKey),
                CreateBadge(T(DeviceCenterViewLogic.StatusKey(section.Status)), section.Status)));
        }
        else
        {
            content.Children.Add(CreateText(T(titleKey), 18, FontWeights.SemiBold));
        }

        addBody?.Invoke(content);
        if (addActions is not null)
        {
            var actions = new WrapPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 8, 0, 0),
            };
            addActions(actions);
            if (actions.Children.Count > 0)
            {
                content.Children.Add(actions);
            }
        }

        card.Child = content;
        parent.Children.Add(card);
    }

    private void SwitchToSection(string sectionCode)
    {
        var tab = sectionCode switch
        {
            SectionCodes.Audio => AudioTab,
            SectionCodes.Bluetooth => BluetoothTab,
            SectionCodes.Printers => PrintersTab,
            SectionCodes.Monitors => MonitorsTab,
            SectionCodes.Peripherals => PeripheralsTab,
            _ => OverviewTab,
        };
        SectionTabs.SelectedItem = tab;
    }

    private void BuildOverview()
    {
        OverviewPanel.Children.Clear();
        if (snapshot is null)
        {
            AddLoadingCard(OverviewPanel);
            return;
        }

        var overview = snapshot.Overview;
        var summaryCard = CreateCard();
        var summary = new StackPanel();
        summary.Children.Add(CreateHeaderGrid(
            T("CommonOverview"),
            CreateBadge(T(DeviceCenterViewLogic.StatusKey(overview.Status)), overview.Status)));
        var stats = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        stats.Children.Add(CreateStatTile(T("OverviewTotal"), overview.DeviceCount.ToString(localization.Culture)));
        stats.Children.Add(CreateStatTile(T("OverviewProblems"), overview.ProblemCount.ToString(localization.Culture)));
        stats.Children.Add(CreateStatTile(T("OverviewSections"), overview.Sections.Count.ToString(localization.Culture)));
        summary.Children.Add(stats);
        summaryCard.Child = summary;
        OverviewPanel.Children.Add(summaryCard);

        var issuesCard = CreateCard();
        var issues = new StackPanel();
        issues.Children.Add(CreateText(T("OverviewIssues"), 15, FontWeights.SemiBold));
        AddIssueList(issues, overview.Issues, showEmpty: true);
        issuesCard.Child = issues;
        OverviewPanel.Children.Add(issuesCard);

        foreach (var section in overview.Sections)
        {
            var card = CreateCard();
            var content = new StackPanel();
            content.Children.Add(CreateHeaderGrid(
                SectionTitle(section.SectionCode),
                CreateBadge(T(DeviceCenterViewLogic.StatusKey(section.Status)), section.Status)));
            var sectionStats = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            sectionStats.Children.Add(CreateStatTile(T("OverviewDevices"), section.TotalCount.ToString(localization.Culture)));
            sectionStats.Children.Add(CreateStatTile(T("OverviewProblems"), section.ProblemCount.ToString(localization.Culture)));
            content.Children.Add(sectionStats);
            if (section.Issues.Count > 0)
            {
                AddIssueList(content, section.Issues);
            }

            var openButton = CreateButton(T("CommonOpenSection"), () => SwitchToSection(section.SectionCode));
            openButton.Margin = new Thickness(0, 8, 0, 0);
            content.Children.Add(openButton);
            card.Child = content;
            OverviewPanel.Children.Add(card);
        }
    }
}
