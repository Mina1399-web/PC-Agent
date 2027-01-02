using System;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using HostAgent.AutomationCenter;
using HostAgent.Core.Dashboard;
using HostAgent.Desktop;
using HostAgent.Infrastructure.Maintenance;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Dashboard;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed partial class MaintenanceUiTests
{
    [Theory]
    [InlineData("Confirmation", false, true)]
    [InlineData("Confirmation", true, false)]
    [InlineData("Shadow", false, false)]
    public async Task Production_review_callback_constructs_guarded_window_and_requires_confirmed_exact_preview(
        string serviceMode, bool loseFreshEvidence, bool shouldMove)
    {
        var expected = shouldMove ? AutomationMaintenanceStatus.Moved : AutomationMaintenanceStatus.Blocked;
        using var fixture = new Fixture();
        var original = fixture.File("synthetic-route.tmp", "synthetic payload");
        await RunSta(() =>
        {
            var session = new AutomationMaintenanceSession();
            var volume = Path.GetPathRoot(fixture.Source)!.TrimEnd('\\');
            var sourceState = "connected";
            // The UI's cached rule evidence is independent of the fresh service authorization.
            // Exercise the same controller-bound backend used by the production factory.
            var controller = new DashboardController((_, _) => ValueTask.FromResult(
                AdminProtocol.Reply(true, "overview", Snapshot(serviceMode))));
            var maintenance = new UserMaintenance(fixture.Source, fixture.Quarantine, TimeProvider.System,
                _ => throw new InvalidOperationException("Controller-bound method must use the context reader"), controller: controller);
            var now = DateTimeOffset.UtcNow;
            LocalDiskSpaceSource DiskSource()
            {
                var state = new ViewDataState("volumes", now, "available", null);
                return new LocalDiskSpaceSource(new DashboardSnapshot(now, "Confirmation", false, false,
                    null, null, null, [new ViewDisk(volume, 4L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024, now)],
                    [], [], 1, [], [], [], [])
                { DataState = new ViewOverviewData(state, state, state, state, state, state, state) }, sourceState);
            }
            MaintenanceWindow? reviewWindow = null;
            AutomationMaintenanceReview? review = null;
            var automationWindow = new AutomationSimulationWindow(
                new AutomationLocalization(CultureInfo.GetCultureInfo("en")), liveSourceProvider: null,
                utcNow: () => DateTimeOffset.UtcNow, selectedVolume: volume,
                supportedDefaultVolume: MaintenanceWindow.MatchesDefaultVolume, developerModeGate: () => true,
                reviewRoute: null, diskSourceProvider: DiskSource,
                scopedReviewRoute: request =>
                {
                    reviewWindow = MainWindow.TryCreateAutomationMaintenanceWindow(controller, maintenance,
                        TestLocalization.Czech(), session, request, () => true, () => DateTimeOffset.UtcNow, out review);
                    Assert.NotNull(reviewWindow);
                    reviewWindow.Show();
                }, maintenanceSession: session);
            try
            {
                automationWindow.Show();
                var view = Assert.IsType<LocalAutomationDiskSpaceRuleView>(automationWindow.LowFreeSpaceView);
                PumpUntil(() => view.IsLoaded);
                Assert.False(view.IsReviewEnabled);
                view.SetOptInForTest(true);
                PumpUntil(() => view.IsReviewEnabled);
                Assert.Null(reviewWindow);
                Assert.Empty(session.History);
                Assert.True(File.Exists(original));

                view.ClickReviewForTest();
                var window = Assert.IsType<MaintenanceWindow>(reviewWindow);
                var active = Assert.IsType<AutomationMaintenanceReview>(review);
                PumpUntil(() => !window.ActionInProgress && window.CurrentPreview is { Items.Count: 1 });
                var preview = Assert.IsType<MaintenancePreview>(window.CurrentPreview);
                Assert.Equal(fixture.Source, preview.ScopePath);
                Assert.True(preview.ScopeVolumeId.HasValue);
                Assert.False(string.IsNullOrWhiteSpace(preview.ScopeIdentity));
                Assert.Equal("synthetic-route.tmp", Assert.Single(preview.Items).Name);
                Assert.True(File.Exists(original));
                Assert.False(session.CanConfirm(active, preview with { Id = Guid.NewGuid().ToString("D") }, DateTimeOffset.UtcNow));
                Assert.DoesNotContain(session.History, entry => entry.Status == AutomationMaintenanceStatus.ActionStarted);

                if (loseFreshEvidence) sourceState = "stale";
                Click(window, "MaintenanceQuarantineButton");
                Assert.Equal(expected, session.History[^1].Status);
                Assert.Equal(expected != AutomationMaintenanceStatus.Moved, File.Exists(original));
                if (loseFreshEvidence)
                    Assert.DoesNotContain(session.History, entry => entry.Status == AutomationMaintenanceStatus.ActionStarted);
                else
                    Assert.Single(session.History.Where(entry => entry.Status == AutomationMaintenanceStatus.ActionStarted));
                if (expected == AutomationMaintenanceStatus.Moved)
                {
                    Assert.Equal(1, session.History[^1].Moved);
                    Assert.True(File.Exists(Path.Combine(fixture.Quarantine, preview.Items[0].Id + ".payload")));
                    Assert.Equal("synthetic payload", File.ReadAllText(Path.Combine(fixture.Quarantine, preview.Items[0].Id + ".payload")));
                }
                else if (!loseFreshEvidence)
                {
                    Assert.Equal(1, session.History[^1].Blocked);
                    Assert.Equal(0, session.History[^1].Moved);
                }
            }
            finally { reviewWindow?.Close(); automationWindow.Close(); }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Automation_origin_uses_exact_synthetic_preview_and_revalidates_current_rule_before_move(bool gateRemains)
    {
        using var fixture=new Fixture();
        fixture.File("synthetic-rule.tmp","synthetic old payload");
        var original=Path.Combine(fixture.Source,"synthetic-rule.tmp");
        await RunSta(() =>
        {
            var gate=true;var session=new AutomationMaintenanceSession();
            var volume=Path.GetPathRoot(fixture.Source)!.TrimEnd('\\');
            var request=new AutomationMaintenanceReviewRequest(volume,
                RuleConfiguration.Default(RuleId.LowFreeSpaceMaintenancePreview) with {Enabled=true},()=>gate);
            var review=session.TryOpen(request,fixture.Source,DateTimeOffset.UtcNow)!;
            var window=new MaintenanceWindow(Controller(Snapshot("Confirmation")),fixture.Service("Confirmation"),
                TestLocalization.Czech(),targetDrive:volume,developerMode:()=>true,
                automationSession:session,automationReview:review);
            try
            {
                window.Show();
                PumpUntil(()=>!window.ActionInProgress&&window.CurrentPreview is {Items.Count:1});
                Assert.True(File.Exists(original)); // automatic preview may never move.
                Assert.Equal(Visibility.Collapsed,((Button)window.FindName("MaintenanceFolderButton")).Visibility);
                Assert.Equal(Visibility.Collapsed,((Button)window.FindName("MaintenanceRestoreButton")).Visibility);
                Assert.Equal(AutomationMaintenanceStatus.PreviewReady,session.History[^1].Status);
                gate=gateRemains;
                Click(window,"MaintenanceQuarantineButton");
                if(gateRemains)
                {
                    Assert.False(File.Exists(original));
                    Assert.Equal(AutomationMaintenanceStatus.Moved,session.History[^1].Status);
                    Assert.Equal(1,session.History[^1].Moved);
                    Assert.Equal(1,session.History.Count(x=>x.Status==AutomationMaintenanceStatus.ActionStarted));
                }
                else
                {
                    Assert.True(File.Exists(original));
                    Assert.Equal(AutomationMaintenanceStatus.Blocked,session.History[^1].Status);
                    Assert.DoesNotContain(session.History,x=>x.Status==AutomationMaintenanceStatus.ActionStarted);
                }
            }
            finally{window.Close();}
        });
    }

    [Fact]
    public async Task Automation_preview_rejected_after_read_is_not_retained_or_displayed()
    {
        using var fixture=new Fixture();
        fixture.File("synthetic-stale.tmp","synthetic payload");
        await RunSta(() =>
        {
            var checks=0;var session=new AutomationMaintenanceSession();
            var volume=Path.GetPathRoot(fixture.Source)!.TrimEnd('\\');
            var request=new AutomationMaintenanceReviewRequest(volume,
                RuleConfiguration.Default(RuleId.LowFreeSpaceMaintenancePreview) with {Enabled=true},()=>++checks<=2);
            var review=session.TryOpen(request,fixture.Source,DateTimeOffset.UtcNow)!;
            var window=new MaintenanceWindow(Controller(Snapshot("Confirmation")),fixture.Service("Confirmation"),
                TestLocalization.Czech(),targetDrive:volume,developerMode:()=>true,
                automationSession:session,automationReview:review);
            try
            {
                window.Show();
                PumpUntil(()=>!window.ActionInProgress&&session.History.Any(x=>x.Status==AutomationMaintenanceStatus.PreviewUnavailable));
                Assert.Null(window.CurrentPreview);
                Assert.False(((Button)window.FindName("MaintenanceQuarantineButton")).IsEnabled);
                Assert.Equal(string.Empty,((TextBlock)window.FindName("MaintenancePreviewInfo")).Text);
                Assert.True(File.Exists(Path.Combine(fixture.Source,"synthetic-stale.tmp")));
                Assert.DoesNotContain(session.History,x=>x.Status==AutomationMaintenanceStatus.PreviewReady||x.Status==AutomationMaintenanceStatus.ActionStarted);
            }
            finally{window.Close();}
        });
    }
}
