using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Xunit;
using CoreDashboard = global::HostAgent.Core.Dashboard;
using Guided = HostAgent.GuidedRecommendations;

namespace HostAgent.Desktop.Tests;

public sealed class GuidedRecommendationsLiveBindingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(Guided.GuidedLanguage.Czech)]
    [InlineData(Guided.GuidedLanguage.English)]
    [InlineData(Guided.GuidedLanguage.German)]
    public async Task Valid_cached_snapshot_shows_real_adapted_recommendation_display_only(
        Guided.GuidedLanguage language)
    {
        await StaTest.RunAsync(() =>
        {
            var snapshot = Snapshot(recentCpu: Samples(95));
            var window = new GuidedRecommendationsWindow(
                language,
                () => new GuidedDashboardSnapshot(snapshot, "connected"),
                () => Now);
            try
            {
                window.Show();
                var list = Assert.IsType<ListBox>(window.FindName("RecommendationList"));
                Assert.Single(list.Items);
                Assert.Equal(0, list.SelectedIndex);

                Assert.Equal("sustained_cpu",
                    Assert.IsType<TextBlock>(window.FindName("CodeValue")).Text);
                Assert.Equal(Guided.GuidedTextCatalog.Text(language, "action.Startup"),
                    Assert.IsType<TextBlock>(window.FindName("ActionValue")).Text);
                Assert.Equal("startup",
                    Assert.IsType<TextBlock>(window.FindName("TargetValue")).Text);
                Assert.Equal("startup",
                    Assert.IsType<TextBlock>(window.FindName("BoundRouteValue")).Text);
                Assert.Equal(Guided.GuidedTextCatalog.Text(language, "live.displayOnly"),
                    Assert.IsType<TextBlock>(window.FindName("StatusText")).Text);
                Assert.Equal(Guided.GuidedTextCatalog.Text(language, "severity.Warning"),
                    Assert.IsType<TextBlock>(window.FindName("SeverityValue")).Text);
                Assert.Equal(Guided.GuidedTextCatalog.Text(language, "evidence.Current"),
                    Assert.IsType<TextBlock>(window.FindName("EvidenceValue")).Text);
                Assert.Equal(Guided.GuidedTextCatalog.Text(language, "route.Unknown"),
                    Assert.IsType<TextBlock>(window.FindName("RouteAvailabilityValue")).Text);
                Assert.Equal(
                    Guided.GuidedRecommendationLocalizer.NarrativeTitle(Guided.RecommendationCode.SustainedCpu, language),
                    Assert.IsType<TextBlock>(window.FindName("SelectedTitle")).Text);

                Assert.Equal(Guided.GuidedTextCatalog.Text(language, "live.subtitle"),
                    Assert.IsType<TextBlock>(window.FindName("SubtitleText")).Text);
                Assert.Equal(Guided.GuidedTextCatalog.Text(language, "live.footer"),
                    Assert.IsType<TextBlock>(window.FindName("FooterText")).Text);
                Assert.Equal(Guided.GuidedTextCatalog.Text(language, "live.details.heading"),
                    Assert.IsType<TextBlock>(window.FindName("DetailsHeading")).Text);
                Assert.Equal(
                    ExpectedDescription(language, Now, Now, "live.freshness.current"),
                    Assert.IsType<TextBlock>(window.FindName("ScenarioDescription")).Text);
                Assert.Equal(Guided.GuidedTextCatalog.Text(language, "live.displayOnly"),
                    Assert.IsType<TextBlock>(window.FindName("SimulateHint")).Text);

                var simulate = Assert.IsType<Button>(window.FindName("SimulateButton"));
                Assert.Equal(Visibility.Collapsed, simulate.Visibility);
                Assert.False(simulate.IsEnabled);
                Assert.Equal(Visibility.Collapsed,
                    Assert.IsType<Button>(window.FindName("ClearButton")).Visibility);
                Assert.Equal(Visibility.Collapsed,
                    Assert.IsType<Border>(window.FindName("ReceiptPanel")).Visibility);

                simulate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                Assert.Equal(Visibility.Collapsed,
                    Assert.IsType<Border>(window.FindName("ReceiptPanel")).Visibility);
                Assert.Equal("sustained_cpu",
                    Assert.IsType<TextBlock>(window.FindName("CodeValue")).Text);
                Assert.Equal(Guided.GuidedTextCatalog.Text(language, "live.displayOnly"),
                    Assert.IsType<TextBlock>(window.FindName("StatusText")).Text);

                Assert.Empty(Assert.IsType<ListBox>(window.FindName("ScenarioList")).Items);
                Assert.Equal(Visibility.Collapsed,
                    Assert.IsType<StackPanel>(window.FindName("ScenarioPanel")).Visibility);
            }
            finally
            {
                window.Close();
            }
        }, TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("missing", "disconnected", "live.state.missing", "live.freshness.unavailable")]
    [InlineData("stale-controller", "stale", "live.state.stale", "live.freshness.stale")]
    [InlineData("stale-snapshot", "connected", "live.state.stale", "live.freshness.stale")]
    [InlineData("retained-snapshot", "disconnected", "live.state.missing", "live.freshness.unavailable")]
    [InlineData("retained-snapshot", "stale", "live.state.stale", "live.freshness.stale")]
    [InlineData("degraded", "connected", "live.state.degraded", "live.freshness.degraded")]
    [InlineData("rejected-partial", "connected", "live.state.rejected", "live.freshness.current")]
    [InlineData("empty", "connected", "live.state.empty", "live.freshness.current")]
    public async Task Non_current_snapshot_is_truthful_and_never_falls_back_to_synthetic(
        string variant,
        string controllerState,
        string stateKey,
        string freshnessKey)
    {
        await StaTest.RunAsync(() =>
        {
            CoreDashboard.DashboardSnapshot? snapshot;
            DateTimeOffset? snapshotAt;
            switch (variant)
            {
                case "missing":
                case "stale-controller":
                    snapshot = null;
                    snapshotAt = null;
                    break;
                case "retained-snapshot":
                    snapshot = Snapshot(recentCpu: Samples(95));
                    snapshotAt = Now;
                    break;
                case "stale-snapshot":
                    snapshot = Snapshot(recentCpu: Samples(95), generatedAt: Now.AddMinutes(-4));
                    snapshotAt = Now.AddMinutes(-4);
                    break;
                case "degraded":
                    snapshot = Snapshot(recentCpu: Samples(95), degraded: true);
                    snapshotAt = Now;
                    break;
                case "rejected-partial":
                    snapshot = Snapshot(recentCpu: Samples(95), cpuState: State("partial"));
                    snapshotAt = Now;
                    break;
                case "empty":
                    snapshot = Snapshot();
                    snapshotAt = Now;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(variant));
            }

            const Guided.GuidedLanguage Language = Guided.GuidedLanguage.English;
            var window = new GuidedRecommendationsWindow(
                Language,
                () => new GuidedDashboardSnapshot(snapshot, controllerState),
                () => Now);
            try
            {
                window.Show();
                var list = Assert.IsType<ListBox>(window.FindName("RecommendationList"));
                Assert.Empty(list.Items);
                Assert.Equal(Guided.GuidedTextCatalog.Text(Language, "empty.heading"),
                    Assert.IsType<TextBlock>(window.FindName("SelectedTitle")).Text);
                Assert.Equal(Guided.GuidedTextCatalog.Text(Language, stateKey),
                    Assert.IsType<TextBlock>(window.FindName("StatusText")).Text);
                Assert.Equal(
                    ExpectedDescription(Language, snapshotAt, Now, freshnessKey),
                    Assert.IsType<TextBlock>(window.FindName("ScenarioDescription")).Text);
                Assert.Equal(string.Empty,
                    Assert.IsType<TextBlock>(window.FindName("CodeValue")).Text);
                Assert.Equal(Guided.GuidedTextCatalog.Text(Language, "value.notBound"),
                    Assert.IsType<TextBlock>(window.FindName("RouteAvailabilityValue")).Text);
                Assert.Equal(Guided.GuidedTextCatalog.Text(Language, "live.subtitle"),
                    Assert.IsType<TextBlock>(window.FindName("SubtitleText")).Text);
                Assert.NotEqual(Guided.GuidedTextCatalog.Text(Language, "app.subtitle"),
                    Assert.IsType<TextBlock>(window.FindName("SubtitleText")).Text);
                Assert.Empty(Assert.IsType<ListBox>(window.FindName("ScenarioList")).Items);
                Assert.Equal(Visibility.Collapsed,
                    Assert.IsType<StackPanel>(window.FindName("ScenarioPanel")).Visibility);
                Assert.Equal(Visibility.Collapsed,
                    Assert.IsType<Button>(window.FindName("SimulateButton")).Visibility);
                Assert.Equal(Visibility.Collapsed,
                    Assert.IsType<Border>(window.FindName("ReceiptPanel")).Visibility);
            }
            finally
            {
                window.Close();
            }
        }, TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(Guided.GuidedLanguage.Czech)]
    [InlineData(Guided.GuidedLanguage.English)]
    [InlineData(Guided.GuidedLanguage.German)]
    public async Task Missing_snapshot_is_localized_in_each_supported_language(Guided.GuidedLanguage language)
    {
        await StaTest.RunAsync(() =>
        {
            var window = new GuidedRecommendationsWindow(
                language,
                () => new GuidedDashboardSnapshot(null, "disconnected"),
                () => Now);
            try
            {
                window.Show();
                Assert.Equal(Guided.GuidedTextCatalog.Text(language, "live.state.missing"),
                    Assert.IsType<TextBlock>(window.FindName("StatusText")).Text);
                Assert.Equal(Guided.GuidedTextCatalog.Text(language, "live.subtitle"),
                    Assert.IsType<TextBlock>(window.FindName("SubtitleText")).Text);
                Assert.Equal(Guided.GuidedTextCatalog.Text(language, "live.footer"),
                    Assert.IsType<TextBlock>(window.FindName("FooterText")).Text);
                Assert.Equal(
                    ExpectedDescription(language, null, Now, "live.freshness.unavailable"),
                    Assert.IsType<TextBlock>(window.FindName("ScenarioDescription")).Text);
            }
            finally
            {
                window.Close();
            }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Language_change_preserves_selection_and_updates_localized_details_and_timestamp()
    {
        await StaTest.RunAsync(() =>
        {
            var snapshot = Snapshot(
                recentCpu: Samples(95),
                disks: new[] { Disk("C:", lowSpace: true) });
            var window = new GuidedRecommendationsWindow(
                Guided.GuidedLanguage.English,
                () => new GuidedDashboardSnapshot(snapshot, "connected"),
                () => Now);
            try
            {
                window.Show();
                var list = Assert.IsType<ListBox>(window.FindName("RecommendationList"));
                Assert.Equal(2, list.Items.Count);
                list.SelectedIndex = 1;
                Assert.Equal("disk_space:C:",
                    Assert.IsType<TextBlock>(window.FindName("CodeValue")).Text);

                Assert.IsType<ComboBox>(window.FindName("LanguageSelector")).SelectedIndex =
                    (int)Guided.GuidedLanguage.German;

                Assert.Equal(2, list.Items.Count);
                Assert.Equal(1, list.SelectedIndex);
                Assert.Equal("disk_space:C:",
                    Assert.IsType<TextBlock>(window.FindName("CodeValue")).Text);
                Assert.Equal(
                    Guided.GuidedRecommendationLocalizer.NarrativeTitle(
                        Guided.RecommendationCode.DiskSpace(Guided.DriveLetter.Create('C')),
                        Guided.GuidedLanguage.German),
                    Assert.IsType<TextBlock>(window.FindName("SelectedTitle")).Text);
                Assert.Equal(Guided.GuidedTextCatalog.Text(Guided.GuidedLanguage.German, "action.Storage"),
                    Assert.IsType<TextBlock>(window.FindName("ActionValue")).Text);
                Assert.Equal(Guided.GuidedTextCatalog.Text(Guided.GuidedLanguage.German, "live.displayOnly"),
                    Assert.IsType<TextBlock>(window.FindName("StatusText")).Text);
                Assert.Equal(Guided.GuidedTextCatalog.Text(Guided.GuidedLanguage.German, "route.Unknown"),
                    Assert.IsType<TextBlock>(window.FindName("RouteAvailabilityValue")).Text);
                Assert.Equal(
                    ExpectedDescription(Guided.GuidedLanguage.German, Now, Now, "live.freshness.current"),
                    Assert.IsType<TextBlock>(window.FindName("ScenarioDescription")).Text);
                Assert.Equal(Guided.GuidedTextCatalog.Text(Guided.GuidedLanguage.German, "live.subtitle"),
                    Assert.IsType<TextBlock>(window.FindName("SubtitleText")).Text);
                Assert.Equal(Visibility.Collapsed,
                    Assert.IsType<Border>(window.FindName("ReceiptPanel")).Visibility);
            }
            finally
            {
                window.Close();
            }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Data_change_preserves_matching_selection_and_drops_stale_selection_and_receipt()
    {
        await StaTest.RunAsync(() =>
        {
            const Guided.GuidedLanguage Language = Guided.GuidedLanguage.English;
            CoreDashboard.DashboardSnapshot? current = Snapshot(
                recentCpu: Samples(95),
                disks: new[] { Disk("C:", lowSpace: true) });
            var controllerState = "connected";
            var now = Now;
            var window = new GuidedRecommendationsWindow(
                Language,
                () => new GuidedDashboardSnapshot(current, controllerState),
                () => now);
            try
            {
                window.Show();
                var list = Assert.IsType<ListBox>(window.FindName("RecommendationList"));
                Assert.Equal(2, list.Items.Count);
                list.SelectedIndex = 1;
                Assert.Equal("disk_space:C:",
                    Assert.IsType<TextBlock>(window.FindName("CodeValue")).Text);

                now = Now.AddMinutes(1);
                current = Snapshot(
                    recentCpu: Samples(95, end: now.AddMinutes(-1)),
                    disks: new[] { Disk("C:", lowSpace: true, at: now.AddSeconds(-30)) },
                    generatedAt: now);
                window.ReloadLiveSnapshot();

                Assert.Equal(2, list.Items.Count);
                Assert.Equal(1, list.SelectedIndex);
                Assert.Equal("disk_space:C:",
                    Assert.IsType<TextBlock>(window.FindName("CodeValue")).Text);
                Assert.Equal(
                    ExpectedDescription(Language, now, now, "live.freshness.current"),
                    Assert.IsType<TextBlock>(window.FindName("ScenarioDescription")).Text);
                Assert.Equal(Visibility.Collapsed,
                    Assert.IsType<Border>(window.FindName("ReceiptPanel")).Visibility);

                now = Now.AddMinutes(5);
                current = Snapshot(recentCpu: Samples(95, end: now.AddMinutes(-1)), generatedAt: now);
                window.ReloadLiveSnapshot();
                list.SelectedIndex = 0;

                now = Now.AddMinutes(6);
                current = Snapshot(recentCpu: Samples(95, end: now.AddMinutes(-1)), generatedAt: now);
                window.ReloadLiveSnapshot();
                Assert.Single(list.Items);
                Assert.Equal(0, list.SelectedIndex);
                Assert.Equal("sustained_cpu",
                    Assert.IsType<TextBlock>(window.FindName("CodeValue")).Text);
                Assert.Equal(
                    ExpectedDescription(Language, now, now, "live.freshness.current"),
                    Assert.IsType<TextBlock>(window.FindName("ScenarioDescription")).Text);

                now = Now.AddMinutes(10);
                window.ReloadLiveSnapshot();
                Assert.Empty(list.Items);
                Assert.Equal(Guided.GuidedTextCatalog.Text(Language, "empty.heading"),
                    Assert.IsType<TextBlock>(window.FindName("SelectedTitle")).Text);
                Assert.Equal(Guided.GuidedTextCatalog.Text(Language, "live.state.stale"),
                    Assert.IsType<TextBlock>(window.FindName("StatusText")).Text);
                Assert.Equal(string.Empty,
                    Assert.IsType<TextBlock>(window.FindName("CodeValue")).Text);
                Assert.Equal(
                    ExpectedDescription(Language, now.AddMinutes(-4), now, "live.freshness.stale"),
                    Assert.IsType<TextBlock>(window.FindName("ScenarioDescription")).Text);
                Assert.Equal(Visibility.Collapsed,
                    Assert.IsType<Border>(window.FindName("ReceiptPanel")).Visibility);

                now = Now.AddMinutes(11);
                controllerState = "stale";
                current = null;
                window.ReloadLiveSnapshot();
                Assert.Empty(list.Items);
                Assert.Equal(Guided.GuidedTextCatalog.Text(Language, "live.state.stale"),
                    Assert.IsType<TextBlock>(window.FindName("StatusText")).Text);
                Assert.Equal(
                    ExpectedDescription(Language, null, now, "live.freshness.stale"),
                    Assert.IsType<TextBlock>(window.FindName("ScenarioDescription")).Text);
                Assert.Equal(Visibility.Collapsed,
                    Assert.IsType<Border>(window.FindName("ReceiptPanel")).Visibility);
            }
            finally
            {
                window.Close();
            }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Standalone_window_remains_explicitly_synthetic()
    {
        await StaTest.RunAsync(() =>
        {
            var window = new GuidedRecommendationsWindow(Guided.GuidedLanguage.English);
            try
            {
                window.Show();
                Assert.Equal(Guided.GuidedTextCatalog.Text(Guided.GuidedLanguage.English, "app.subtitle"),
                    Assert.IsType<TextBlock>(window.FindName("SubtitleText")).Text);
                Assert.Equal(Guided.GuidedTextCatalog.Text(Guided.GuidedLanguage.English, "footer.simulation"),
                    Assert.IsType<TextBlock>(window.FindName("FooterText")).Text);
                Assert.NotEmpty(Assert.IsType<ListBox>(window.FindName("ScenarioList")).Items);
                Assert.NotEmpty(Assert.IsType<ListBox>(window.FindName("RecommendationList")).Items);
                Assert.Equal(Visibility.Visible,
                    Assert.IsType<StackPanel>(window.FindName("ScenarioPanel")).Visibility);
                Assert.Equal(Visibility.Visible,
                    Assert.IsType<Button>(window.FindName("SimulateButton")).Visibility);
            }
            finally
            {
                window.Close();
            }
        }, TimeSpan.FromSeconds(10));
    }

    private static string ExpectedDescription(
        Guided.GuidedLanguage language,
        DateTimeOffset? snapshotAt,
        DateTimeOffset? evaluatedAt,
        string freshnessKey)
    {
        var unavailable = Guided.GuidedTextCatalog.Text(language, "live.freshness.unavailable");
        var snapshotText = snapshotAt is { } at ? FormatUtc(at, language) : unavailable;
        var evaluatedText = evaluatedAt is { } now ? FormatUtc(now, language) : unavailable;
        return string.Format(
            Guided.GuidedTextCatalog.CultureFor(language),
            Guided.GuidedTextCatalog.Text(language, "live.snapshotSummary"),
            snapshotText,
            evaluatedText,
            Guided.GuidedTextCatalog.Text(language, freshnessKey));
    }

    private static string FormatUtc(DateTimeOffset value, Guided.GuidedLanguage language)
        => value.UtcDateTime.ToString("g", Guided.GuidedTextCatalog.CultureFor(language)) + " UTC";

    private static CoreDashboard.DashboardSnapshot Snapshot(
        IReadOnlyList<CoreDashboard.ViewMetric>? recentCpu = null,
        IReadOnlyList<CoreDashboard.ViewMetric>? recentMemory = null,
        IReadOnlyList<CoreDashboard.ViewDisk>? disks = null,
        IReadOnlyList<CoreDashboard.ViewIncident>? incidents = null,
        CoreDashboard.ViewDataState? cpuState = null,
        DateTimeOffset? generatedAt = null,
        bool degraded = false)
    {
        var at = generatedAt ?? Now;
        var snapshot = new CoreDashboard.DashboardSnapshot(
            at,
            "Shadow",
            true,
            degraded,
            new CoreDashboard.ViewMetric(at.AddSeconds(-10), 95),
            new CoreDashboard.ViewMetric(at.AddSeconds(-10), 92),
            null,
            disks ?? Array.Empty<CoreDashboard.ViewDisk>(),
            Array.Empty<CoreDashboard.ViewProcess>(),
            Array.Empty<CoreDashboard.ViewService>(),
            null,
            incidents ?? Array.Empty<CoreDashboard.ViewIncident>(),
            Array.Empty<CoreDashboard.ViewHealth>(),
            recentCpu ?? Array.Empty<CoreDashboard.ViewMetric>(),
            recentMemory ?? Array.Empty<CoreDashboard.ViewMetric>());
        return snapshot with
        {
            DataState = new CoreDashboard.ViewOverviewData(
                cpuState ?? State("available", at),
                State("available", at),
                State("available", at),
                State("available", at),
                State("available", at),
                State("available", at),
                State("available", at))
        };
    }

    private static CoreDashboard.ViewDataState State(string status, DateTimeOffset? at = null)
        => new("synthetic", (at ?? Now).AddSeconds(-10), status, null);

    private static IReadOnlyList<CoreDashboard.ViewMetric> Samples(double value, DateTimeOffset? end = null)
    {
        var last = end ?? Now.AddMinutes(-1);
        return Enumerable.Range(0, 5)
            .Select(index => new CoreDashboard.ViewMetric(last.AddMinutes(index - 4), value))
            .ToArray();
    }

    private static CoreDashboard.ViewDisk Disk(string drive, bool lowSpace, DateTimeOffset? at = null)
        => new(drive, lowSpace ? 1_000_000_000L : 5_000_000_000L, 10_000_000_000L, at ?? Now.AddSeconds(-30))
        {
            IsLowSpace = lowSpace
        };
}
