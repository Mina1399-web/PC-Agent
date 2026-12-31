using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using HostAgent.AutomationCenter;
using HostAgent.Desktop;
using HostAgent.Infrastructure.Maintenance;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed partial class MaintenanceUiTests
{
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
