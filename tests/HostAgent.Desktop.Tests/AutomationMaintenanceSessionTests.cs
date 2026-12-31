using System;
using System.Globalization;
using System.Linq;
using HostAgent.AutomationCenter;
using HostAgent.Desktop;
using HostAgent.Infrastructure.Maintenance;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class AutomationMaintenanceSessionTests
{
    private static readonly DateTimeOffset Now=new(2026,12,31,12,0,0,TimeSpan.Zero);
    private const string Scope=@"C:\Users\fixture\AppData\Local\Temp";
    private static AutomationMaintenanceReviewRequest Request(Func<bool> gate,string volume="C:")=>
        new(volume,RuleConfiguration.Default(RuleId.LowFreeSpaceMaintenancePreview) with {Enabled=true},gate);
    private static MaintenancePreview Preview(DateTimeOffset now)=>new(Guid.NewGuid().ToString("D"),now.AddMinutes(10),
        [new MaintenanceItem("fixture","synthetic.tmp",100,now.AddDays(-10),"fixture")],0,false)
        {ScopePath=Scope,ScopeIdentity="fixture-root",ScopeVolumeId=42};
    private static MaintenanceResult Moved(DateTimeOffset now)=>new("quarantine_complete",1,0,100)
    {
        Items=[new("fixture","synthetic.tmp",100,@"C:\fixture\source",@"C:\fixture\destination",MaintenanceActionStates.Moved,"")],
        FreeSpace=new(2345,now)
    };

    [Fact]
    public void Scoped_review_requires_live_gate_exact_volume_preview_and_fresh_click()
    {
        var gate=true;var session=new AutomationMaintenanceSession();
        Assert.Null(session.TryOpen(Request(()=>false),Scope,Now));
        Assert.Null(session.TryOpen(Request(()=>true,"D:"),Scope,Now));
        var review=Assert.IsType<AutomationMaintenanceReview>(session.TryOpen(Request(()=>gate),Scope,Now));
        var preview=Preview(Now);
        Assert.False(session.RecordPreview(review,preview with {ScopePath=@"D:\Temp"},Now));
        Assert.False(session.RecordPreview(review,preview with {ScopeVolumeId=null},Now));
        Assert.False(session.RecordPreview(review,preview with {Truncated=true},Now));
        Assert.True(session.RecordPreview(review,preview,Now));
        Assert.False(session.CanConfirm(review,preview with {ScopeIdentity="different-root"},Now));
        gate=false;
        Assert.False(session.TryBegin(review,preview,Now));
        Assert.False(session.CanConfirm(review,preview,Now));
        Assert.Equal(AutomationMaintenanceStatus.Blocked,session.History[^1].Status);
        gate=true;
        Assert.True(session.RecordPreview(review,Preview(Now),Now));
    }

    [Fact]
    public void Scoped_review_records_verified_move_and_observed_free_space_not_space_freed()
    {
        var session=new AutomationMaintenanceSession();
        var review=session.TryOpen(Request(()=>true),Scope,Now)!;var preview=Preview(Now);
        Assert.True(session.RecordPreview(review,preview,Now));
        Assert.True(session.TryBegin(review,preview,Now));
        session.Complete(review,Moved(Now.AddSeconds(1)),Now.AddSeconds(2));
        var receipt=session.History[^1];
        Assert.Equal(AutomationMaintenanceStatus.Moved,receipt.Status);
        Assert.Equal(preview.Id,receipt.PreviewId);Assert.Equal(1,receipt.Moved);
        Assert.Equal(2345L,receipt.ObservedFreeBytes);
        Assert.False(session.TryBegin(review,preview,Now.AddSeconds(3)));
        session.Close(review,Now.AddSeconds(3));
        Assert.False(session.CanOpen(Now.AddMinutes(15)));
        Assert.True(session.CanOpen(Now.AddHours(1)));
        var text=AutomationMaintenanceHistoryText.Format(session,new AutomationLocalization(CultureInfo.GetCultureInfo("en")));
        Assert.Contains("not space freed",text,StringComparison.Ordinal);
        Assert.DoesNotContain(Scope,text,StringComparison.Ordinal);
    }

    [Fact]
    public void Scoped_review_uncertain_or_closed_after_start_stops_rule_for_session()
    {
        var session=new AutomationMaintenanceSession();
        var review=session.TryOpen(Request(()=>true),Scope,Now)!;var preview=Preview(Now);
        session.RecordPreview(review,preview,Now);Assert.True(session.TryBegin(review,preview,Now));
        session.Close(review,Now.AddSeconds(1));
        Assert.True(session.NeedsReview);
        Assert.Equal(AutomationMaintenanceStatus.NeedsReview,session.History[^1].Status);
        Assert.False(session.CanOpen(Now.AddHours(2)));
        session.Complete(review,Moved(Now.AddSeconds(2)),Now.AddSeconds(2));
        Assert.Equal(AutomationMaintenanceStatus.NeedsReview,session.History[^1].Status);
    }

    [Fact]
    public void Scoped_review_bounds_session_history_attempts_and_clock()
    {
        var session=new AutomationMaintenanceSession();
        for(int hour=0;hour<5;hour++)
        {
            var now=Now.AddHours(hour+1);
            for(int i=0;i<3;i++)
            {
                var review=session.TryOpen(Request(()=>true),Scope,now);
                Assert.NotNull(review);
                session.Close(review,now);
            }
            Assert.False(session.CanOpen(now));
        }
        Assert.Equal(16,session.History.Count);
        Assert.False(session.CanOpen(Now));
    }
}
