using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using HostAgent.Core.Dashboard;
using HostAgent.Desktop;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Dashboard;
using HostAgent.PowerDiagnostics;
using HostAgent.PowerDiagnostics.Models;
using HostAgent.PowerDiagnostics.Native;
using HostAgent.PowerDiagnostics.Providers;
using HostAgent.PowerDiagnostics.Localization;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class PowerDiagnosticsControlOrbitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid HighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private static readonly Guid PowerSaver = new("a1841308-3541-4fab-bc81-f71556f20b4a");
    private const string DiagnosticsSource = "Windows API (live system data)";
    private const string CatalogSource = "PowerEnumerate / PowerReadFriendlyName";

    [Fact]
    public Task Valid_plan_confirmation_applies_once_and_reports_verified_readback() => StaTest.RunTaskAsync(async () =>
    {
        var provider = new GuardedPowerProvider(Native());
        using var fixture = new Harness(provider);
        var view = fixture.View;
        await ReadAsync(view);
        SelectPlan(view);

        await ConfirmAsync(view);

        Assert.Contains(fixture.Loc.Text("OrbitPowerControlSucceeded"), Text(view, "OrbitPowerPreviewOutcomeText"));
        Assert.Equal(fixture.Loc.Text("OrbitPowerPreviewReadbackPlan", PlanId(HighPerformance)),
            Text(view, "OrbitPowerPreviewReadbackText"));
        Assert.Equal(1, provider.Native.SetActiveCalls);
        Assert.Equal(0, provider.Native.WriteCalls);
        Assert.Equal(0, provider.LegacyCalls);
    });

    [Fact]
    public Task Plan_selection_reads_fresh_intent_and_requires_new_confirmation() => StaTest.RunTaskAsync(async () =>
    {
        var provider = new GuardedPowerProvider(Native());
        using var fixture = new Harness(provider);
        var view = fixture.View;
        await ReadAsync(view);
        var oldReadCount = provider.ReadCalls;
        Harness.AdvanceStatic(TimeSpan.FromSeconds(24));
        SelectPlan(view);
        await WaitUntil(() => Find<Button>(view, "OrbitPowerPreviewConfirmAction").IsEnabled);

        Assert.Equal(oldReadCount + 1, provider.ReadCalls);
        Assert.Equal(fixture.Loc.Text("OrbitPowerPreviewPlan", PlanId(Balanced), PlanId(HighPerformance)),
            Text(view, "OrbitPowerPreviewDetailText"));
        Assert.Equal(fixture.Loc.Text("OrbitPowerPreviewExpires", Harness.Clock.Add(PowerControlPreviewBuilder.PreviewLifetime)
            .ToLocalTime().ToString("G", fixture.Loc.Culture)), Text(view, "OrbitPowerPreviewExpiryText"));
        Assert.Equal(0, provider.Native.SetActiveCalls);

        // Seven seconds later the old dashboard evidence would be expired; the explicit
        // new intent is still current and must be confirmed separately before any write.
        Harness.AdvanceStatic(TimeSpan.FromSeconds(7));
        await ConfirmAsync(view);
        Assert.Equal(1, provider.Native.SetActiveCalls);
        Assert.Contains(fixture.Loc.Text("OrbitPowerControlSucceeded"), Text(view, "OrbitPowerPreviewOutcomeText"));
    });

    [Fact]
    public Task Changed_prior_during_intent_refresh_denies_without_substituting_plan() => StaTest.RunTaskAsync(async () =>
    {
        var provider = new GuardedPowerProvider(Native());
        using var fixture = new Harness(provider);
        var view = fixture.View;
        await ReadAsync(view);

        provider.Native.Active = PowerSaver;
        SelectPlan(view);
        await WaitUntil(() => Text(view, "OrbitPowerPreviewStatusText") ==
            fixture.Loc.Text("OrbitPowerPreviewDeniedConflictingPlan"));

        Assert.Empty(Text(view, "OrbitPowerPreviewDetailText"));
        Assert.Null(Find<ComboBox>(view, "OrbitPowerPreviewChoice").SelectedItem);
        Assert.Equal(Visibility.Collapsed, Find<Button>(view, "OrbitPowerPreviewConfirmAction").Visibility);
        Assert.Equal(0, provider.Native.SetActiveCalls);

        // A second explicit choice may now preview the genuinely current prior plan.
        SelectPlan(view);
        await WaitUntil(() => Find<Button>(view, "OrbitPowerPreviewConfirmAction").IsEnabled);
        Assert.Equal(fixture.Loc.Text("OrbitPowerPreviewPlan", PlanId(PowerSaver), PlanId(HighPerformance)),
            Text(view, "OrbitPowerPreviewDetailText"));
        Assert.Equal(0, provider.Native.SetActiveCalls);
    });

    [Fact]
    public Task Valid_timeout_confirmation_reports_exact_verified_seconds() => StaTest.RunTaskAsync(async () =>
    {
        var provider = new GuardedPowerProvider(Native());
        using var fixture = new Harness(provider);
        var view = fixture.View;
        await ReadAsync(view);
        SelectTimeout(view, PowerSettingTarget.AcSleep, 20);

        await ConfirmAsync(view);

        Assert.Contains(fixture.Loc.Text("OrbitPowerControlSucceeded"), Text(view, "OrbitPowerPreviewOutcomeText"));
        Assert.Equal(fixture.Loc.Text("OrbitPowerPreviewReadbackTimeout",
                fixture.Loc.Text("OrbitPowerTargetAcSleep"), Exact(1200, fixture.Loc.LanguageCode)),
            Text(view, "OrbitPowerPreviewReadbackText"));
        Assert.Equal(1, provider.Native.WriteCalls);
        Assert.Equal(1, provider.Native.SetActiveCalls);
        Assert.Equal(0, provider.LegacyCalls);
        Assert.Equal(Visibility.Collapsed, Find<Button>(view, "OrbitPowerPreviewConfirmAction").Visibility);
        await view.ConfirmOrbitPowerPreviewAsync();
        Assert.Equal(1, provider.Native.WriteCalls);
    });

    [Fact]
    public Task Double_click_keeps_a_single_in_flight_operation_and_writes_once() => StaTest.RunTaskAsync(async () =>
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var native = Native();
        native.BeforeSetActive = () => gate.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        var provider = new GuardedPowerProvider(native);
        using var fixture = new Harness(provider);
        var view = fixture.View;
        await ReadAsync(view);
        SelectPlan(view);

        Harness.AdvanceStatic(TimeSpan.FromSeconds(1));
        var first = view.ConfirmOrbitPowerPreviewAsync();
        var second = view.ConfirmOrbitPowerPreviewAsync();
        Assert.True(view.IsOrbitPowerControlInFlight);
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        gate.SetResult(true);
        await Task.WhenAll(first, second);

        Assert.Equal(1, native.SetActiveCalls);
        Assert.Contains(fixture.Loc.Text("OrbitPowerControlSucceeded"), Text(view, "OrbitPowerPreviewOutcomeText"));
    });

    [Fact]
    public Task Cancel_before_dispatch_revokes_grant_and_leaves_no_write_path() => StaTest.RunTaskAsync(async () =>
    {
        var provider = new GuardedPowerProvider(Native());
        using var fixture = new Harness(provider);
        var view = fixture.View;
        await ReadAsync(view);
        SelectPlan(view);

        Find<Button>(view, "OrbitPowerPreviewCancelAction").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Drain();

        Assert.Contains(fixture.Loc.Text("OrbitPowerControlCanceled"), Text(view, "OrbitPowerPreviewOutcomeText"));
        Assert.Equal(Visibility.Collapsed, Find<Button>(view, "OrbitPowerPreviewConfirmAction").Visibility);
        Assert.Equal(0, provider.Native.SetActiveCalls);
        Assert.Equal(0, provider.LegacyCalls);
    });

    [Fact]
    public Task Expired_evidence_is_rejected_without_any_provider_call() => StaTest.RunTaskAsync(async () =>
    {
        var provider = new GuardedPowerProvider(Native());
        using var fixture = new Harness(provider);
        var view = fixture.View;
        await ReadAsync(view);
        SelectPlan(view);

        Harness.AdvanceStatic(PowerControlPreviewBuilder.PreviewLifetime);
        await ConfirmAsync(view);

        Assert.Contains(fixture.Loc.Text("OrbitPowerControlDeniedStale"), Text(view, "OrbitPowerPreviewOutcomeText"));
        Assert.Equal(0, provider.Native.SetActiveCalls);
    });

    [Fact]
    public Task Changed_active_evidence_is_rejected_without_dispatch() => StaTest.RunTaskAsync(async () =>
    {
        var native = Native();
        var provider = new GuardedPowerProvider(native);
        using var fixture = new Harness(provider);
        var view = fixture.View;
        await ReadAsync(view);
        SelectPlan(view);

        native.Active = PowerSaver; // external change between preview and confirm
        await ConfirmAsync(view);

        Assert.Contains(fixture.Loc.Text("OrbitPowerControlDeniedChangedEvidence"), Text(view, "OrbitPowerPreviewOutcomeText"));
        Assert.Equal(0, native.SetActiveCalls);
        Assert.Equal(0, provider.LegacyCalls);
    });

    [Fact]
    public Task Selection_change_invalidates_pending_grant_and_hides_confirmation() => StaTest.RunTaskAsync(async () =>
    {
        var provider = new GuardedPowerProvider(Native());
        using var fixture = new Harness(provider);
        var view = fixture.View;
        await ReadAsync(view);
        SelectPlan(view);
        Assert.Equal(Visibility.Visible, Find<Button>(view, "OrbitPowerPreviewConfirmAction").Visibility);

        var choice = Find<ComboBox>(view, "OrbitPowerPreviewChoice");
        choice.SelectedItem = null;
        Drain();

        Assert.Equal(Visibility.Collapsed, Find<Button>(view, "OrbitPowerPreviewConfirmAction").Visibility);
        Assert.Equal(0, provider.Native.SetActiveCalls);
    });

    [Fact]
    public Task Unloaded_view_discards_late_inflight_success() => StaTest.RunTaskAsync(async () =>
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var native = Native();
        native.BeforeSetActive = () =>
        {
            entered.TrySetResult(true);
            gate.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        };
        var provider = new GuardedPowerProvider(native);
        using var fixture = new Harness(provider);
        var view = fixture.View;
        await ReadAsync(view);
        SelectPlan(view);

        Harness.AdvanceStatic(TimeSpan.FromSeconds(1));
        var confirm = view.ConfirmOrbitPowerPreviewAsync();
        Assert.True(view.IsOrbitPowerControlInFlight);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        gate.SetResult(true);
        await confirm;

        Assert.Contains(fixture.Loc.Text("OrbitPowerControlUncertain"), Text(view, "OrbitPowerPreviewOutcomeText"));
        Assert.Empty(Text(view, "OrbitPowerPreviewReadbackText"));
        Assert.False(view.IsOrbitPowerControlInFlight);
    });

    [Fact]
    public Task Uncertain_outcome_is_reported_without_success() => StaTest.RunTaskAsync(async () =>
    {
        var provider = new GuardedPowerProvider(Native()) { OverrideUncertain = true };
        using var fixture = new Harness(provider);
        var view = fixture.View;
        await ReadAsync(view);
        SelectPlan(view);
        await ConfirmAsync(view);

        Assert.Contains(fixture.Loc.Text("OrbitPowerControlUncertain"), Text(view, "OrbitPowerPreviewOutcomeText"));
        Assert.Equal(Visibility.Collapsed, Find<Button>(view, "OrbitPowerPreviewConfirmAction").Visibility);
        Assert.Empty(Find<ComboBox>(view, "OrbitPowerPreviewChoice").Items.Cast<object>());
        await view.ConfirmOrbitPowerPreviewAsync();
        Assert.Contains(fixture.Loc.Text("OrbitPowerControlUncertain"), Text(view, "OrbitPowerPreviewOutcomeText"));
        Assert.Equal(0, provider.Native.SetActiveCalls);
    });

    [Fact]
    public Task Partial_outcome_is_reported_distinctly() => StaTest.RunTaskAsync(async () =>
    {
        var native = Native();
        native.ActiveAfterSet = PowerSaver; // readback mismatch -> partial
        var provider = new GuardedPowerProvider(native);
        using var fixture = new Harness(provider);
        var view = fixture.View;
        await ReadAsync(view);
        SelectPlan(view);
        await ConfirmAsync(view);

        Assert.Contains(fixture.Loc.Text("OrbitPowerControlPartial"), Text(view, "OrbitPowerPreviewOutcomeText"));
        Assert.Contains(PowerSaver.ToString("D"), Text(view, "OrbitPowerPreviewReadbackText"), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("High performance", Text(view, "OrbitPowerPreviewReadbackText"));
        Assert.Equal(0, provider.LegacyCalls);
    });

    [Fact]
    public Task Failed_outcome_is_reported_distinctly() => StaTest.RunTaskAsync(async () =>
    {
        var provider = new GuardedPowerProvider(Native()) { OverrideFailed = true };
        using var fixture = new Harness(provider);
        var view = fixture.View;
        await ReadAsync(view);
        SelectPlan(view);
        await ConfirmAsync(view);

        Assert.Contains(fixture.Loc.Text("OrbitPowerControlFailed"), Text(view, "OrbitPowerPreviewOutcomeText"));
    });

    [Fact]
    public Task Timeout_shows_exact_active_plan_and_grants_original_preview() => StaTest.RunTaskAsync(async () =>
    {
        var provider = new GuardedPowerProvider(Native());
        using var fixture = new Harness(provider);
        await ReadAsync(fixture.View);
        SelectTimeout(fixture.View, PowerSettingTarget.DcDisplay, 20);
        Assert.Contains("Balanced", Text(fixture.View, "OrbitPowerPreviewPlanNameText"));
        Assert.Contains(Balanced.ToString("D"), Text(fixture.View, "OrbitPowerPreviewPlanGuidText"), StringComparison.OrdinalIgnoreCase);
        var original = typeof(SituationSubsystemView)
            .GetField("_powerTimeoutPreview", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(fixture.View);
        provider.BeforeGuarded = payload => Assert.Same(original, payload.TimeoutChange);
        await ConfirmAsync(fixture.View);
        Assert.Contains(fixture.Loc.Text("OrbitPowerControlSucceeded"), Text(fixture.View, "OrbitPowerPreviewOutcomeText"));
        Assert.Equal(1, provider.Native.WriteCalls);
    });

    [Fact]
    public Task Disconnected_preview_cannot_dispatch_and_requires_new_read() => StaTest.RunTaskAsync(async () =>
    {
        var provider = new GuardedPowerProvider(Native());
        using var fixture = new Harness(provider);
        await ReadAsync(fixture.View);
        SelectPlan(fixture.View);
        fixture.Connected = false;
        fixture.View.Render(null, fixture.Loc, Harness.Clock);
        await fixture.View.ConfirmOrbitPowerPreviewAsync();
        Assert.Contains(fixture.Loc.Text("OrbitPowerControlDeniedDisconnected"), Text(fixture.View, "OrbitPowerPreviewOutcomeText"));
        Assert.Equal(0, provider.Native.SetActiveCalls);
        fixture.Connected = true;
        fixture.View.Render(null, fixture.Loc, Harness.Clock);
        Assert.Equal(Visibility.Collapsed, Find<Button>(fixture.View, "OrbitPowerPreviewConfirmAction").Visibility);
        Assert.Empty(Find<ComboBox>(fixture.View, "OrbitPowerPreviewChoice").Items.Cast<object>());
    });

    [Fact]
    public Task Active_kill_switch_blocks_preview_confirmation_without_native_write() => StaTest.RunTaskAsync(async () =>
    {
        var provider = new GuardedPowerProvider(Native());
        using var fixture = new Harness(provider);
        await ReadAsync(fixture.View);
        SelectPlan(fixture.View);
        fixture.KillSwitchActive = true;

        await fixture.View.ConfirmOrbitPowerPreviewAsync();

        Assert.Contains(fixture.Loc.Text("OrbitPowerControlDeniedKillSwitch"), Text(fixture.View, "OrbitPowerPreviewOutcomeText"));
        Assert.Equal(0, provider.Native.SetActiveCalls);
    });

    [Fact]
    public Task Latest_dashboard_refresh_wins_when_older_kill_switch_off_response_arrives_last() => StaTest.RunTaskAsync(async () =>
    {
        var currentSnapshot = DashboardSnapshot(DateTimeOffset.UtcNow, killSwitch: false);
        var call = 0;
        var olderRefreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newerRefreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var olderResponse = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new DashboardController((_, _) =>
        {
            var request = Interlocked.Increment(ref call);
            return request switch
            {
                1 => ValueTask.FromResult(AdminProtocol.Reply(true, "overview", currentSnapshot)),
                2 => BeginOlderRefresh(),
                3 => BeginNewerRefresh(),
                _ => throw new InvalidOperationException("unexpected_overview_request")
            };

            ValueTask<byte[]> BeginOlderRefresh()
            {
                olderRefreshStarted.TrySetResult();
                return new ValueTask<byte[]>(olderResponse.Task);
            }

            ValueTask<byte[]> BeginNewerRefresh()
            {
                newerRefreshStarted.TrySetResult();
                return ValueTask.FromResult(AdminProtocol.Reply(true, "overview",
                    DashboardSnapshot(DateTimeOffset.UtcNow, killSwitch: true)));
            }
        });
        await controller.RefreshAsync(CancellationToken.None);
        var previousContext = controller.CurrentContext;
        Assert.True(MainWindow.HasCurrentOrbitPowerDashboard(previousContext, DateTimeOffset.UtcNow, closing: false));
        Assert.False(previousContext.Snapshot!.KillSwitch);

        var provider = new GuardedPowerProvider(Native());
        using var fixture = new Harness(provider, () =>
        {
            var context = controller.CurrentContext;
            return MainWindow.HasCurrentOrbitPowerDashboard(context, DateTimeOffset.UtcNow, closing: false) &&
                context.Snapshot?.KillSwitch == false;
        });
        await ReadAsync(fixture.View);
        SelectPlan(fixture.View);
        Harness.AdvanceStatic(TimeSpan.FromSeconds(1));

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.View.PowerDiagnosticsService!.BeforeNativeMutationCheckForTesting = () =>
        {
            reached.TrySetResult();
            if (!release.Task.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("prewrite_barrier_timeout");
        };
        var execution = fixture.View.ConfirmOrbitPowerPreviewAsync();
        try
        {
            var first = await Task.WhenAny(reached.Task, execution, Task.Delay(TimeSpan.FromSeconds(5)));
            if (first == execution)
            {
                await execution;
                Assert.Fail("Power execution completed before the native pre-write barrier: " +
                    Text(fixture.View, "OrbitPowerPreviewOutcomeText"));
            }
            Assert.Same(reached.Task, first);
            var delayedOlderRefresh = controller.RefreshAsync(CancellationToken.None).AsTask();
            await olderRefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var latestRefresh = controller.RefreshAsync(CancellationToken.None).AsTask();
            await newerRefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await latestRefresh;
            Assert.NotSame(previousContext, controller.CurrentContext);
            Assert.Equal("connected", controller.CurrentContext.State);
            Assert.True(controller.CurrentContext.Snapshot!.KillSwitch);

            olderResponse.SetResult(AdminProtocol.Reply(true, "overview",
                DashboardSnapshot(DateTimeOffset.UtcNow, killSwitch: false)));
            await delayedOlderRefresh;
            Assert.Equal("connected", controller.CurrentContext.State);
            Assert.True(controller.CurrentContext.Snapshot!.KillSwitch);
            // A stale local snapshot paired with the newer connected string would be
            // rejected by the context-generation binding, and the actual immutable
            // current context is rejected by its active kill switch.
            var currentContext = controller.CurrentContext;
            var mixed = new DashboardControllerContext(previousContext.Snapshot, currentContext.State,
                previousContext.SnapshotGeneration, currentContext.StateGeneration);
            Assert.False(MainWindow.HasCurrentOrbitPowerDashboard(mixed, DateTimeOffset.UtcNow, closing: false));
            Assert.False(MainWindow.HasCurrentOrbitPowerDashboard(currentContext, DateTimeOffset.UtcNow, closing: false) &&
                currentContext.Snapshot?.KillSwitch == false);
        }
        finally { release.TrySetResult(); }

        await execution;
        Assert.Contains(fixture.Loc.Text("OrbitPowerControlDeniedChangedEvidence"), Text(fixture.View, "OrbitPowerPreviewOutcomeText"));
        Assert.Equal(0, provider.Native.SetActiveCalls);
    });

    [Theory]
    [InlineData("cancel")]
    [InlineData("selection")]
    [InlineData("collapse")]
    [InlineData("disconnect")]
    [InlineData("hidden")]
    public Task Inflight_context_invalidation_keeps_gate_and_never_renders_late_success(string kind) => StaTest.RunTaskAsync(async () =>
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var native = Native();
        native.BeforeSetActive = () =>
        {
            entered.TrySetResult(true);
            gate.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        };
        var provider = new GuardedPowerProvider(native);
        using var fixture = new Harness(provider);
        var view = fixture.View;
        await ReadAsync(view);
        SelectPlan(view);
        Harness.AdvanceStatic(TimeSpan.FromSeconds(1));
        var pending = view.ConfirmOrbitPowerPreviewAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(view.IsOrbitPowerControlInFlight);
            Assert.True(Find<Button>(view, "OrbitPowerPreviewCancelAction").IsEnabled);
            if (kind == "cancel") view.CancelOrbitPowerConfirmation();
            else if (kind == "selection") Find<ComboBox>(view, "OrbitPowerPreviewChoice").SelectedItem = null;
            else if (kind == "collapse") Find<Expander>(view, "OrbitPowerDiagnosticsExpander").IsExpanded = false;
            else if (kind == "disconnect") { fixture.Connected = false; view.Render(null, fixture.Loc, Harness.Clock); }
            else fixture.Host.Hide();
            Drain();
            Assert.True(view.IsOrbitPowerControlInFlight);
            Assert.False(Find<Button>(view, "OrbitPowerDiagnosticsReadAction").IsEnabled);
            await view.ConfirmOrbitPowerPreviewAsync();
            Assert.Equal(1, native.SetActiveCalls);
        }
        finally { gate.TrySetResult(true); }
        await pending;
        Assert.False(view.IsOrbitPowerControlInFlight);
        Assert.Contains(fixture.Loc.Text("OrbitPowerControlUncertain"), Text(view, "OrbitPowerPreviewOutcomeText"));
        Assert.Empty(Text(view, "OrbitPowerPreviewReadbackText"));
        Assert.Equal(1, native.SetActiveCalls);
        Assert.Equal(0, provider.LegacyCalls);
        Assert.Empty(Find<ComboBox>(view, "OrbitPowerPreviewChoice").Items.Cast<object>());
    });

    [Theory]
    [InlineData("en")]
    [InlineData("cs-CZ")]
    [InlineData("de")]
    public void Control_copy_is_localized(string language)
    {
        var localization = TestLocalization.Czech();
        localization.SelectLanguage(language);
        foreach (var key in new[]
        {
            "OrbitPowerPreviewConfirm", "OrbitPowerPreviewCancel", "OrbitPowerPreviewConfirmTarget",
            "OrbitPowerPreviewPlanName", "OrbitPowerPreviewPlanGuid", "OrbitPowerPreviewTargetValue",
            "OrbitPowerPreviewCurrentRequested", "OrbitPowerPreviewReadbackPlan", "OrbitPowerPreviewReadbackTimeout",
            "OrbitPowerPreviewUnavailableDuringOperation", "OrbitPowerControlInFlight", "OrbitPowerControlDenied",
            "OrbitPowerControlDeniedInvalidSelection", "OrbitPowerControlDeniedStale",
            "OrbitPowerControlDeniedUnavailable", "OrbitPowerControlDeniedExpired", "OrbitPowerControlDeniedCancelled",
            "OrbitPowerControlDeniedSuperseded", "OrbitPowerControlDeniedChangedEvidence",
            "OrbitPowerControlDeniedDisconnected", "OrbitPowerControlCanceled", "OrbitPowerControlSucceeded",
            "OrbitPowerControlDeniedKillSwitch",
            "OrbitPowerControlPartial", "OrbitPowerControlUncertain", "OrbitPowerControlFailed",
            "OrbitPowerControlUnsupported", "OrbitPowerControlDeniedSimulated", "OrbitPowerControlDeniedGrant",
            "OrbitPowerControlDeniedClock", "OrbitPowerControlDeniedProvenance", "OrbitPowerControlDeniedTimestamp",
            "OrbitPowerControlDeniedWrongOperation", "OrbitPowerControlCancelPending", "OrbitPowerPreviewActivePlan"
        })
            Assert.NotEqual(key, localization.Text(key));
    }

    private static async Task ConfirmAsync(SituationSubsystemView view)
    {
        Harness.AdvanceStatic(TimeSpan.FromSeconds(1));
        var task = view.ConfirmOrbitPowerPreviewAsync();
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        await task;
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private static async Task ReadAsync(SituationSubsystemView view)
    {
        Find<Button>(view, "OrbitPowerDiagnosticsReadAction").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        await WaitUntil(() => Find<ComboBox>(view, "OrbitPowerPreviewChoice").Items.Count > 0);
    }

    private static void SelectPlan(SituationSubsystemView view)
    {
        var choice = Find<ComboBox>(view, "OrbitPowerPreviewChoice");
        choice.SelectedItem = choice.Items.Cast<OrbitPowerPreviewOption>()
            .Single(o => o.Kind == OrbitPowerPreviewKind.Plan && o.PlanGuid == HighPerformance);
        Drain();
    }

    private static void SelectTimeout(SituationSubsystemView view, PowerSettingTarget target, int minutes)
    {
        var choice = Find<ComboBox>(view, "OrbitPowerPreviewChoice");
        choice.SelectedItem = choice.Items.Cast<OrbitPowerPreviewOption>()
            .Single(o => o.Target == target && o.TimeoutOption?.Minutes == minutes);
        Drain();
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

    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    private static T Find<T>(SituationSubsystemView view, string name) => Assert.IsAssignableFrom<T>(view.FindName(name));
    private static string Text(SituationSubsystemView view, string name) => Find<TextBlock>(view, name).Text;

    private static FakeNative Native()
    {
        var native = new FakeNative();
        foreach (var scheme in new[] { Balanced, HighPerformance, PowerSaver })
        {
            native.SetValue(scheme, PowerNativeMethods.SubSleep, PowerNativeMethods.SleepIdleTimeout, true, 1800);
            native.SetValue(scheme, PowerNativeMethods.SubSleep, PowerNativeMethods.SleepIdleTimeout, false, 900);
            native.SetValue(scheme, PowerNativeMethods.SubVideo, PowerNativeMethods.DisplayIdleTimeout, true, 600);
            native.SetValue(scheme, PowerNativeMethods.SubVideo, PowerNativeMethods.DisplayIdleTimeout, false, 300);
        }
        return native;
    }

    private static DashboardSnapshot DashboardSnapshot(DateTimeOffset generatedAtUtc, bool killSwitch) =>
        new(generatedAtUtc, "Confirmation", false, false, null, null, null, [], [], [], 0, [], [], [], [])
        { KillSwitch = killSwitch };

    private static string PlanId(Guid guid) => $"{Name(guid)} [{guid:D}]";
    private static string Name(Guid guid) => guid == Balanced ? "Balanced" : guid == HighPerformance ? "High performance" : "Power saver";
    private static string Exact(double seconds, string languageCode) =>
        $"{seconds.ToString("0.###", CultureInfo.GetCultureInfo(languageCode))} {PowerDiagnosticsText.Get(languageCode, "UnitSecond")}";

    private sealed class Harness : IDisposable
    {
        public static DateTimeOffset Clock { get; private set; } = Now;
        public DesktopLocalization Loc { get; }
        public SituationSubsystemView View { get; }
        public Window Host { get; }
        public bool Connected { get; set; } = true;
        public bool KillSwitchActive { get; set; }

        public Harness(GuardedPowerProvider provider, Func<bool>? executionContextValid = null)
        {
            Clock = Now;
            Loc = TestLocalization.Czech();
            View = new SituationSubsystemView
            {
                OrbitPowerPreviewClock = () => Clock,
                OrbitPowerControlConnected = () => Connected,
                OrbitPowerKillSwitchActive = () => KillSwitchActive
            };
            View.PowerDiagnosticsService = new PowerDiagnosticsService(provider, () => Clock,
                executionContextValid ?? (() => Connected && !KillSwitchActive));
            View.LoadOrbitPowerDiagnosticsAsync = async () =>
            {
                var snapshot = await View.PowerDiagnosticsService!.RefreshAsync();
                var catalog = await View.PowerDiagnosticsService.ReadPlanCatalogSnapshotAsync();
                return new OrbitPowerDiagnosticsLoad(snapshot, catalog);
            };
            View.Render(null, Loc, Clock);
            Host = new Window { Content = View, Width = 900, Height = 750 };
            Host.Show();
            Find<Expander>(View, "OrbitPowerDiagnosticsExpander").IsExpanded = true;
            Drain();
        }

        public void Dispose() => Host.Close();

        public static void AdvanceStatic(TimeSpan delta) => Clock = Clock.Add(delta);
    }

    private sealed class GuardedPowerProvider : IPowerDataProvider, IPowerGuardedControlProvider
    {

        public GuardedPowerProvider(FakeNative native)
        {
            Native = native;
        }

        public FakeNative Native { get; }
        public int LegacyCalls { get; private set; }
        public int ReadCalls { get; private set; }
        public bool OverrideUncertain { get; init; }
        public bool OverrideFailed { get; init; }
        public Action<PowerControlConfirmedPayload>? BeforeGuarded { get; set; }
        public string SourceDescription => DiagnosticsSource;
        public bool IsSimulated => false;

        public PowerDiagnosticsService BuildService(Func<DateTimeOffset> clock) => new(this, clock);

        public Task<PowerRawData> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadCalls++;
            return Task.FromResult(Native.CreateRaw());
        }

        public Task<PowerPlanCatalog> ReadPlanCatalogAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(WindowsPowerControl.ReadPlanCatalog(Native, cancellationToken));
        }

        public Task<PowerPlanSwitchResult> SetActivePlanAsync(Guid schemeGuid, CancellationToken cancellationToken = default)
        {
            LegacyCalls++;
            throw new InvalidOperationException("legacy_unguarded_plan_path_must_not_be_used");
        }

        public Task<PowerTimeoutUpdateResult> SetTimeoutAsync(Guid expectedActiveSchemeGuid, PowerSettingTarget target,
            PowerTimeout timeout, CancellationToken cancellationToken = default)
        {
            LegacyCalls++;
            throw new InvalidOperationException("legacy_unguarded_timeout_path_must_not_be_used");
        }

        public Task<PowerGuardedExecutionResult> ExecuteGuardedPlanChangeAsync(PowerControlConfirmedPayload confirmedPayload,
            PowerGuardedExecutionContext context, CancellationToken token)
        {
            BeforeGuarded?.Invoke(confirmedPayload);
            if (OverrideUncertain)
                return Task.FromResult(PowerGuardedExecutionResult.FailedResult(PowerGuardedExecutionOutcome.Uncertain,
                    "guarded", "control_uncertain", null, null, null, DateTimeOffset.UtcNow));
            if (OverrideFailed)
                return Task.FromResult(PowerGuardedExecutionResult.FailedResult(PowerGuardedExecutionOutcome.Failed,
                    "guarded", "control_failed", null, null, null, DateTimeOffset.UtcNow));
            return Task.Run(() => WindowsPowerGuardedControl.ExecutePlanChange(
                Native, this, confirmedPayload, context, token));
        }

        public Task<PowerGuardedExecutionResult> ExecuteGuardedTimeoutChangeAsync(PowerControlConfirmedPayload confirmedPayload,
            PowerGuardedExecutionContext context, CancellationToken token)
        {
            BeforeGuarded?.Invoke(confirmedPayload);
            if (OverrideUncertain)
                return Task.FromResult(PowerGuardedExecutionResult.FailedResult(PowerGuardedExecutionOutcome.Uncertain,
                    "guarded", "control_uncertain", null, null, null, DateTimeOffset.UtcNow));
            if (OverrideFailed)
                return Task.FromResult(PowerGuardedExecutionResult.FailedResult(PowerGuardedExecutionOutcome.Failed,
                    "guarded", "control_failed", null, null, null, DateTimeOffset.UtcNow));
            return Task.Run(() => WindowsPowerGuardedControl.ExecuteTimeoutChange(
                Native, this, confirmedPayload, context, token));
        }
    }

    private sealed class FakeNative : IPowerControlNativeApi
    {
        private readonly Dictionary<(Guid Scheme, Guid Group, Guid Setting, bool IsAc), uint> _values = [];

        public Guid? Active { get; set; } = Balanced;
        public IReadOnlyList<Guid> Schemes { get; set; } = [Balanced, HighPerformance, PowerSaver];
        public Guid? ActiveAfterSet { get; set; }
        public int SetActiveCalls { get; private set; }
        public int WriteCalls { get; private set; }
        public Action? BeforeSetActive { get; set; }

        public PowerRawData CreateRaw()
        {
            var active = Active;
            return new PowerRawData(
                new SystemPowerStatusRaw(true, 0, 0, 62, 0, 7200, 21600),
                new ActiveSchemeRaw(active is not null, active, active is { } a ? Name(a) : null),
                new IdleTimeoutsRaw(true,
                    Value(active, PowerNativeMethods.SubSleep, PowerNativeMethods.SleepIdleTimeout, true),
                    Value(active, PowerNativeMethods.SubSleep, PowerNativeMethods.SleepIdleTimeout, false),
                    Value(active, PowerNativeMethods.SubVideo, PowerNativeMethods.DisplayIdleTimeout, true),
                    Value(active, PowerNativeMethods.SubVideo, PowerNativeMethods.DisplayIdleTimeout, false)),
                new SleepCapabilitiesRaw(true, false, false, true, true, true, true, false, true, true, true, true, true, false),
                new BatteryHealthRaw(true, 1, true, "Test battery", "BAT0", 56000, 49000, 214, false),
                null, []);
        }

        public void SetValue(Guid scheme, Guid group, Guid setting, bool isAc, uint value) =>
            _values[(scheme, group, setting, isAc)] = value;

        private uint? Value(Guid? scheme, Guid group, Guid setting, bool ac) =>
            scheme is { } id && _values.TryGetValue((id, group, setting, ac), out var value) ? value : null;

        public uint GetActiveScheme(out Guid? schemeGuid)
        {
            schemeGuid = Active;
            return Active is null ? 2u : 0u;
        }

        public uint EnumerateSchemes(uint index, out Guid schemeGuid)
        {
            if (index >= Schemes.Count)
            {
                schemeGuid = Guid.Empty;
                return PowerControlNativeAdapter.ErrorNoMoreItems;
            }
            schemeGuid = Schemes[(int)index];
            return 0;
        }

        public uint ReadFriendlyName(Guid schemeGuid, out string? friendlyName)
        {
            friendlyName = Name(schemeGuid);
            return 0;
        }

        public uint ReadValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, bool isAc, out uint value)
        {
            value = _values.TryGetValue((schemeGuid, subGroupGuid, settingGuid, isAc), out var stored) ? stored : 0u;
            return 0;
        }

        public uint WriteValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, bool isAc, uint value)
        {
            WriteCalls++;
            _values[(schemeGuid, subGroupGuid, settingGuid, isAc)] = value;
            return 0;
        }

        public uint SetActiveScheme(Guid schemeGuid)
        {
            SetActiveCalls++;
            BeforeSetActive?.Invoke();
            Active = ActiveAfterSet ?? schemeGuid;
            return 0;
        }
    }
}
