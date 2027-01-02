using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using HostAgent.Desktop;
using HostAgent.PowerDiagnostics;
using HostAgent.PowerDiagnostics.Localization;
using HostAgent.PowerDiagnostics.Models;
using HostAgent.PowerDiagnostics.Providers;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class PowerDiagnosticsPreviewOrbitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid HighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private static readonly Guid PowerSaver = new("a1841308-3541-4fab-bc81-f71556f20b4a");

    [Fact]
    public Task Plan_and_ac_dc_timeout_previews_use_one_service_and_never_write() => StaTest.RunTaskAsync(async () =>
    {
        var provider = new PreviewProvider(simulated: false);
        var loc = Language("en");
        var now = Now;
        var view = CreateView(provider, loc, () => now);

        await ReadAsync(view);
        var choice = Find<ComboBox>(view, "OrbitPowerPreviewChoice");
        var plan = choice.Items.Cast<OrbitPowerPreviewOption>()
            .Single(option => option.Kind == OrbitPowerPreviewKind.Plan && option.PlanName == "High performance");
        choice.SelectedItem = plan;
        Drain();

        Assert.Equal(loc.Text("OrbitPowerPreviewReady"), Text(view, "OrbitPowerPreviewStatusText"));
        Assert.Equal(loc.Text("OrbitPowerPreviewPlan", $"Balanced [{Balanced:D}]",
                $"High performance [{HighPerformance:D}]"),
            Text(view, "OrbitPowerPreviewDetailText"));
        Assert.Equal(loc.Text("OrbitPowerPreviewExpires", Now.Add(PowerControlPreviewBuilder.PreviewLifetime)
            .ToLocalTime().ToString("G", loc.Culture)), Text(view, "OrbitPowerPreviewExpiryText"));

        foreach (var (target, current, key) in new[]
        {
            (PowerSettingTarget.AcSleep, TimeSpan.FromMinutes(30), "OrbitPowerTargetAcSleep"),
            (PowerSettingTarget.DcSleep, TimeSpan.FromMinutes(15), "OrbitPowerTargetDcSleep")
        })
        {
            var timeout = choice.Items.Cast<OrbitPowerPreviewOption>().Single(option =>
                option.Target == target && option.TimeoutOption?.Minutes == 20);
            choice.SelectedItem = timeout;
            Drain();
            Assert.Equal(loc.Text("OrbitPowerPreviewReady"), Text(view, "OrbitPowerPreviewStatusText"));
            Assert.Equal(loc.Text("OrbitPowerPreviewTimeout", loc.Text(key),
                ExactSeconds(current, loc.LanguageCode),
                ExactSeconds(TimeSpan.FromMinutes(20), loc.LanguageCode)),
                Text(view, "OrbitPowerPreviewDetailText"));
        }

        Assert.Equal(0, provider.PlanWrites);
        Assert.Equal(0, provider.TimeoutWrites);
    });

    [Fact]
    public Task Diagnostics_and_preview_use_the_same_current_time_after_delayed_read() => StaTest.RunTaskAsync(async () =>
    {
        var provider = new PreviewProvider(simulated: false);
        var loc = Language("en");
        var now = Now.AddMinutes(4);
        var view = CreateView(provider, loc, () => now);

        await ReadAsync(view);
        Assert.Equal(loc.Text("OrbitPowerDiagnosticsStale"), Text(view, "OrbitPowerDiagnosticsStatusText"));

        var choice = Find<ComboBox>(view, "OrbitPowerPreviewChoice");
        choice.SelectedItem = choice.Items.Cast<OrbitPowerPreviewOption>()
            .First(option => option.Kind == OrbitPowerPreviewKind.Plan);
        Drain();
        Assert.Equal(loc.Text("OrbitPowerPreviewDeniedStale"), Text(view, "OrbitPowerPreviewStatusText"));
        Assert.Empty(Text(view, "OrbitPowerPreviewDetailText"));
    });

    [Theory]
    [InlineData("en")]
    [InlineData("cs-CZ")]
    [InlineData("de")]
    public Task Preview_age_explains_shorter_validity_and_refresh_requires_explicit_new_selection(string language) => StaTest.RunTaskAsync(async () =>
    {
        var provider = new PreviewProvider(simulated: false);
        var loc = Language(language);
        var now = Now;
        var view = CreateView(provider, loc, () => now);
        await ReadAsync(view);
        var choice = Find<ComboBox>(view, "OrbitPowerPreviewChoice");
        Assert.Contains(loc.Text("OrbitPowerPreviewAgeSeconds", 0), Text(view, "OrbitPowerPreviewEvidenceText"), StringComparison.Ordinal);
        Assert.Contains(provider.SourceDescription, Text(view, "OrbitPowerPreviewEvidenceText"), StringComparison.Ordinal);
        Assert.Equal(loc.Text("OrbitPowerPreviewFreshnessRule", (int)PowerControlPreviewBuilder.MaximumEvidenceAge.TotalSeconds),
            Text(view, "OrbitPowerPreviewFreshnessText"));

        var initialStatus = Text(view, "OrbitPowerDiagnosticsStatusText");
        Assert.Contains(initialStatus, new[] { loc.Text("OrbitPowerDiagnosticsAvailable"), loc.Text("OrbitPowerDiagnosticsPartial") });
        // Read-only dashboard evidence can be current while a change preview is already stale.
        now = Now.Add(PowerControlPreviewBuilder.MaximumEvidenceAge);
        view.Render(null, loc, now);
        Assert.Equal(initialStatus, Text(view, "OrbitPowerDiagnosticsStatusText"));
        Assert.Contains(loc.Text("OrbitPowerPreviewAgeSeconds", (int)PowerControlPreviewBuilder.MaximumEvidenceAge.TotalSeconds),
            Text(view, "OrbitPowerPreviewEvidenceText"), StringComparison.Ordinal);
        Assert.Equal(loc.Text("OrbitPowerPreviewDeniedStale"), Text(view, "OrbitPowerPreviewFreshnessText"));
        choice.SelectedItem = choice.Items.Cast<OrbitPowerPreviewOption>()
            .Single(option => option.Kind == OrbitPowerPreviewKind.Plan && option.PlanGuid == PowerSaver);
        Assert.Equal(loc.Text("OrbitPowerPreviewDeniedStale"), Text(view, "OrbitPowerPreviewStatusText"));
        Assert.Empty(Text(view, "OrbitPowerPreviewDetailText"));

        // Explicit new read, not promotion of the stale choice, restores a new preview opportunity.
        view.LoadOrbitPowerDiagnosticsAsync = async () =>
        {
            var service = new PowerDiagnosticsService(provider, () => now);
            return new OrbitPowerDiagnosticsLoad(await service.RefreshAsync(), await service.ReadPlanCatalogSnapshotAsync());
        };
        await ReadAsync(view);
        Assert.Null(choice.SelectedItem);
        Assert.Equal(loc.Text("OrbitPowerPreviewChoose"), Text(view, "OrbitPowerPreviewStatusText"));
        Assert.Empty(Text(view, "OrbitPowerPreviewDetailText"));
        choice.SelectedItem = choice.Items.Cast<OrbitPowerPreviewOption>()
            .Single(option => option.Kind == OrbitPowerPreviewKind.Plan && option.PlanGuid == PowerSaver);
        Assert.Equal(loc.Text("OrbitPowerPreviewReady"), Text(view, "OrbitPowerPreviewStatusText"));
        Assert.Contains(PowerSaver.ToString("D"), Text(view, "OrbitPowerPreviewDetailText"), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, provider.PlanWrites);
        Assert.Equal(0, provider.TimeoutWrites);
    });

    [Fact]
    public Task Duplicate_plan_names_show_stable_guid_in_picker_and_preview() => StaTest.RunTaskAsync(async () =>
    {
        var provider = new PreviewProvider(simulated: false) { DuplicatePlanNames = true };
        var loc = Language("en");
        var view = CreateView(provider, loc, () => Now);

        await ReadAsync(view);
        var choice = Find<ComboBox>(view, "OrbitPowerPreviewChoice");
        var duplicates = choice.Items.Cast<OrbitPowerPreviewOption>()
            .Where(option => option.Kind == OrbitPowerPreviewKind.Plan && option.PlanName == "High performance")
            .ToArray();
        Assert.Equal(2, duplicates.Length);
        Assert.NotEqual(duplicates[0].Text, duplicates[1].Text);
        Assert.Contains(duplicates[0].PlanGuid!.Value.ToString("D"), duplicates[0].Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(duplicates[1].PlanGuid!.Value.ToString("D"), duplicates[1].Text, StringComparison.OrdinalIgnoreCase);

        choice.SelectedItem = duplicates[1];
        Drain();
        var targetId = duplicates[1].PlanGuid!.Value.ToString("D");
        var currentId = Balanced.ToString("D");
        Assert.Contains(targetId, Text(view, "OrbitPowerPreviewDetailText"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(currentId, Text(view, "OrbitPowerPreviewDetailText"), StringComparison.OrdinalIgnoreCase);
        var typedPreview = new PowerPlanChangePreview(
            new PowerControlEvidence(Balanced, "High performance", "test", Now, Now, Now, Now.AddMinutes(1)),
            duplicates[1].PlanGuid!.Value, "High performance", PowerPlanKind.PowerSaver);
        choice.SelectedItem = duplicates[0];
        var renderedCapturedPreview = SituationSubsystemView.FormatPlanPreviewForTesting(loc, typedPreview);
        Assert.Contains(targetId, renderedCapturedPreview, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(currentId, renderedCapturedPreview, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, provider.PlanWrites);
    });

    [Fact]
    public Task Timeout_preview_displays_exact_seconds_for_current_and_requested_values() => StaTest.RunTaskAsync(async () =>
    {
        var provider = new PreviewProvider(simulated: false) { AcSleepTimeoutSeconds = 90 };
        var loc = Language("en");
        var view = CreateView(provider, loc, () => Now);

        await ReadAsync(view);
        var choice = Find<ComboBox>(view, "OrbitPowerPreviewChoice");
        var timeout = choice.Items.Cast<OrbitPowerPreviewOption>().Single(option =>
            option.Target == PowerSettingTarget.AcSleep && option.TimeoutOption?.Minutes == 20);
        choice.SelectedItem = timeout;
        Drain();

        Assert.Equal(loc.Text("OrbitPowerPreviewTimeout", loc.Text("OrbitPowerTargetAcSleep"),
            ExactSeconds(TimeSpan.FromSeconds(90), loc.LanguageCode),
            ExactSeconds(TimeSpan.FromMinutes(20), loc.LanguageCode)), Text(view, "OrbitPowerPreviewDetailText"));
        Assert.Contains("90", Text(view, "OrbitPowerPreviewDetailText"), StringComparison.Ordinal);
        Assert.Contains("1200", Text(view, "OrbitPowerPreviewDetailText"), StringComparison.Ordinal);
        Assert.Equal(0, provider.TimeoutWrites);
    });

    [Fact]
    public Task Preview_clears_on_selection_clear_expiry_refresh_and_error() => StaTest.RunTaskAsync(async () =>
    {
        var provider = new PreviewProvider(simulated: false);
        var loc = Language("en");
        var now = Now;
        var view = CreateView(provider, loc, () => now);

        await ReadAsync(view);
        var choice = Find<ComboBox>(view, "OrbitPowerPreviewChoice");
        var plan = choice.Items.Cast<OrbitPowerPreviewOption>().First(option => option.Kind == OrbitPowerPreviewKind.Plan);
        choice.SelectedItem = plan;
        Drain();
        Assert.NotEmpty(Text(view, "OrbitPowerPreviewDetailText"));

        choice.SelectedItem = null;
        Drain();
        Assert.Empty(Text(view, "OrbitPowerPreviewDetailText"));
        Assert.Equal(loc.Text("OrbitPowerPreviewChoose"), Text(view, "OrbitPowerPreviewStatusText"));

        choice.SelectedItem = choice.Items.Cast<OrbitPowerPreviewOption>().First(option => option.Kind == OrbitPowerPreviewKind.Plan);
        Drain();
        now = Now.Add(PowerControlPreviewBuilder.PreviewLifetime);
        view.Render(null, loc, now);
        Drain();
        Assert.Equal(loc.Text("OrbitPowerPreviewExpired"), Text(view, "OrbitPowerPreviewStatusText"));
        Assert.Empty(Text(view, "OrbitPowerPreviewDetailText"));
        Assert.Empty(Text(view, "OrbitPowerPreviewExpiryText"));

        now = Now;
        await ReadAsync(view);
        Assert.Empty(Text(view, "OrbitPowerPreviewDetailText"));

        view.LoadOrbitPowerDiagnosticsAsync = () => Task.FromException<OrbitPowerDiagnosticsLoad>(
            new InvalidOperationException("deterministic_test_error"));
        Find<Button>(view, "OrbitPowerDiagnosticsReadAction")
            .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        await WaitUntil(() => Text(view, "OrbitPowerDiagnosticsStatusText") == loc.Text("OrbitPowerDiagnosticsUnavailable"));
        Assert.Empty(Text(view, "OrbitPowerPreviewDetailText"));
        Assert.Equal(0, provider.PlanWrites);
        Assert.Equal(0, provider.TimeoutWrites);
    });

    [Fact]
    public Task Simulated_evidence_is_rejected_by_the_existing_builder_with_localized_denial() => StaTest.RunTaskAsync(async () =>
    {
        var provider = new PreviewProvider(simulated: true);
        var loc = Language("en");
        var view = CreateView(provider, loc, () => Now);

        await ReadAsync(view);
        var choice = Find<ComboBox>(view, "OrbitPowerPreviewChoice");
        choice.SelectedItem = choice.Items.Cast<OrbitPowerPreviewOption>()
            .First(option => option.Kind == OrbitPowerPreviewKind.Plan);
        Drain();

        Assert.Equal(loc.Text("OrbitPowerPreviewDeniedSimulated"), Text(view, "OrbitPowerPreviewStatusText"));
        Assert.Empty(Text(view, "OrbitPowerPreviewDetailText"));
        Assert.Equal(0, provider.PlanWrites);
        Assert.Equal(0, provider.TimeoutWrites);
    });

    [Fact]
    public Task Localized_denial_and_expiry_survive_periodic_render_and_clock_rollback() => StaTest.RunTaskAsync(async () =>
    {
        var provider = new PreviewProvider(simulated: false);
        var loc = Language("en");
        var now = Now;
        var view = CreateView(provider, loc, () => now);
        await ReadAsync(view);
        var choice = Find<ComboBox>(view, "OrbitPowerPreviewChoice");
        choice.SelectedItem = choice.Items.Cast<OrbitPowerPreviewOption>().First(option => option.Kind == OrbitPowerPreviewKind.Plan);
        Assert.NotEmpty(Text(view, "OrbitPowerPreviewDetailText"));
        now = Now.AddSeconds(-1);
        view.Render(null, loc, now);
        Assert.Empty(Text(view, "OrbitPowerPreviewDetailText"));
        Assert.Equal(loc.Text("OrbitPowerPreviewExpired"), Text(view, "OrbitPowerPreviewStatusText"));
        view.Render(null, loc, now);
        Assert.Equal(loc.Text("OrbitPowerPreviewExpired"), Text(view, "OrbitPowerPreviewStatusText"));
        now = Now.AddMinutes(2);
        choice.SelectedItem = choice.Items.Cast<OrbitPowerPreviewOption>().First(option => option.Kind == OrbitPowerPreviewKind.Plan);
        Assert.Equal(loc.Text("OrbitPowerPreviewDeniedStale"), Text(view, "OrbitPowerPreviewStatusText"));
        view.Render(null, loc, now);
        Assert.Equal(loc.Text("OrbitPowerPreviewDeniedStale"), Text(view, "OrbitPowerPreviewStatusText"));
        Assert.Empty(Text(view, "OrbitPowerPreviewDetailText"));
        Assert.Equal(0, provider.PlanWrites);
    });

    [Fact]
    public Task Unloaded_view_discards_pending_preview_load() => StaTest.RunTaskAsync(async () =>
    {
        var provider = new PreviewProvider(simulated: false);
        var loc = Language("en");
        var view = CreateView(provider, loc, () => Now);
        var service = new PowerDiagnosticsService(provider, () => Now);
        var load = new OrbitPowerDiagnosticsLoad(await service.RefreshAsync(), await service.ReadPlanCatalogSnapshotAsync());
        var pending = new TaskCompletionSource<OrbitPowerDiagnosticsLoad>(TaskCreationOptions.RunContinuationsAsynchronously);
        view.LoadOrbitPowerDiagnosticsAsync = () => pending.Task;
        Find<Button>(view, "OrbitPowerDiagnosticsReadAction").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.False(Find<Button>(view, "OrbitPowerDiagnosticsReadAction").IsEnabled);
        view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        pending.SetResult(load);
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.Empty(Find<ComboBox>(view, "OrbitPowerPreviewChoice").Items);
        Assert.Empty(Text(view, "OrbitPowerPreviewDetailText"));
        Assert.Equal(loc.Text("OrbitPowerPreviewUnavailable"), Text(view, "OrbitPowerPreviewStatusText"));
        Assert.Equal(0, provider.PlanWrites);
    });

    private static SituationSubsystemView CreateView(PreviewProvider provider, DesktopLocalization loc,
        Func<DateTimeOffset> clock)
    {
        var view = new SituationSubsystemView { OrbitPowerPreviewClock = clock };
        view.LoadOrbitPowerDiagnosticsAsync = async () =>
        {
            var service = new PowerDiagnosticsService(provider, () => Now);
            var snapshot = await service.RefreshAsync();
            var catalog = await service.ReadPlanCatalogSnapshotAsync();
            return new OrbitPowerDiagnosticsLoad(snapshot, catalog);
        };
        view.Render(null, loc, Now);
        return view;
    }

    private static async Task ReadAsync(SituationSubsystemView view)
    {
        Find<Button>(view, "OrbitPowerDiagnosticsReadAction")
            .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        await WaitUntil(() => Find<ComboBox>(view, "OrbitPowerPreviewChoice").Items.Count > 0);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 200 && !condition(); attempt++)
        {
            Drain();
            await Task.Delay(10);
        }
        Assert.True(condition(), "The deterministic UI condition was not reached.");
    }

    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
    private static DesktopLocalization Language(string code) { var localization = TestLocalization.Czech(); localization.SelectLanguage(code); return localization; }
    private static T Find<T>(SituationSubsystemView view, string name) => Assert.IsAssignableFrom<T>(view.FindName(name));
    private static string Text(SituationSubsystemView view, string name) => Find<TextBlock>(view, name).Text;

    private static string ExactSeconds(TimeSpan timeout, string languageCode) =>
        $"{timeout.TotalSeconds.ToString("0.###", CultureInfo.GetCultureInfo(languageCode))} {PowerDiagnosticsText.Get(languageCode, "UnitSecond")}";

    private sealed class PreviewProvider(bool simulated) : IPowerDataProvider
    {
        public int PlanWrites { get; private set; }
        public int TimeoutWrites { get; private set; }
        public uint AcSleepTimeoutSeconds { get; init; } = 1800;
        public bool DuplicatePlanNames { get; init; }
        public string SourceDescription => "Deterministic preview evidence";
        public bool IsSimulated => simulated;

        public Task<PowerRawData> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new PowerRawData(
                new SystemPowerStatusRaw(true, 0, 0, 74, 0, 5400, 21600),
                new ActiveSchemeRaw(true, Balanced, "Balanced"),
                new IdleTimeoutsRaw(true, AcSleepTimeoutSeconds, 900, 600, 300),
                new SleepCapabilitiesRaw(true, false, false, true, true, true, true, false, true, true, true, true, true, false),
                new BatteryHealthRaw(true, 1, true, "Test battery", "BAT0", 56000, 49000, 214, false),
                null, []));

        public Task<PowerPlanCatalog> ReadPlanCatalogAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new PowerPlanCatalog(DataAvailability.Available,
            [
                new PowerPlanOption(Balanced, "Balanced", true, PowerPlanKind.Balanced),
                new PowerPlanOption(HighPerformance, "High performance", false, PowerPlanKind.HighPerformance),
                new PowerPlanOption(PowerSaver, DuplicatePlanNames ? "High performance" : "Power saver", false, PowerPlanKind.PowerSaver)
            ], Balanced, null, SourceDescription));

        public Task<PowerPlanSwitchResult> SetActivePlanAsync(Guid schemeGuid,
            CancellationToken cancellationToken = default)
        {
            PlanWrites++;
            throw new InvalidOperationException("read_only_preview_test_must_not_write");
        }

        public Task<PowerTimeoutUpdateResult> SetTimeoutAsync(Guid expectedActiveSchemeGuid,
            PowerSettingTarget target, PowerTimeout timeout, CancellationToken cancellationToken = default)
        {
            TimeoutWrites++;
            throw new InvalidOperationException("read_only_preview_test_must_not_write");
        }
    }
}
