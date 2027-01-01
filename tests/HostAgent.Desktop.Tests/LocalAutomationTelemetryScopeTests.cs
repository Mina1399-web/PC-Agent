using HostAgent.AutomationCenter;
using HostAgent.Core.Dashboard;
using HostAgent.Desktop;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class LocalAutomationTelemetryScopeTests
{
    private static readonly DateTimeOffset Now=new(2027,1,1,10,0,0,TimeSpan.Zero);
    internal static ViewHealth[] ObservedHealth() =>
    [
        new("administration","healthy",false,[]), new("diagnostics","healthy",false,[]), new("publication","healthy",false,[]),
        new("collectors","collectors_partial",true,["collectors_partial"]),
        new("system","collector_healthy",false,[]), new("event-log","collector_healthy",false,[]),
        new("cpu-memory","collector_partial",true,["some_process_metrics_access_denied","process_cpu_time_access_denied","some_process_start_times_unavailable","process_start_time_access_denied"]),
        new("network","collector_partial",true,["network_adapter_list_truncated"]),
        new("process-services","collector_partial",true,["some_process_metrics_access_denied","process_identity_access_denied","some_executable_paths_unavailable"]),
        new("disk","optional_smart_unavailable",false,["smart_health_unavailable"]),
    ];
    private static DashboardSnapshot Snapshot(long free=50)
    {
        var cpu=new ViewMetric(Now,90);
        var cpuState=new ViewDataState("GetSystemTimes",Now,"available",null);
        var diskState=new ViewDataState("volumes",Now,"available",null);
        return new DashboardSnapshot(Now,"Confirmation",false,true,cpu,null,null,[new("C:",free,100,Now)],[],[],1,[],ObservedHealth(),[new(Now.AddMinutes(-2),90),new(Now.AddMinutes(-1),90),cpu],[])
        { DataState=new(cpuState,cpuState,cpuState,diskState,cpuState,cpuState,cpuState), AutomationReadOnlyEvidenceReady=true };
    }
    private static LocalCpuGuidanceResult Cpu(DashboardSnapshot value,string connected="connected") =>
        LocalAutomationCpuGuidanceEvaluator.Evaluate(value,[RuleConfiguration.Default(RuleId.SustainedCpuLoadGuidance) with { Enabled=true, PrimaryThreshold=80, SecondaryThreshold=120 }],connected,Now);
    private static LocalDiskSpaceRuleResult Disk(DashboardSnapshot value,string connected="connected") =>
        LocalAutomationDiskSpaceRuleEvaluator.Evaluate(value,[RuleConfiguration.Default(RuleId.LowFreeSpaceMaintenancePreview) with { Enabled=true, PrimaryThreshold=10 }],connected,Now,"C:",true,true);

    [Fact]
    public void Complete_exact_source_can_show_read_only_guidance_under_known_unrelated_partial_without_review()
    {
        var snapshot=Snapshot();
        Assert.True(snapshot.Degraded);
        Assert.True(LocalAutomationTelemetryScope.CanShowReadOnlyEvidence(snapshot));
        Assert.False(LocalAutomationTelemetryScope.IsGloballyHealthy(snapshot));
        Assert.Equal(LocalCpuGuidanceStatus.EligibleGuidance,Cpu(snapshot).Status);
        Assert.Equal(LocalDiskSpaceRuleStatus.NotTriggered,Disk(snapshot).Status);
        var low=Disk(Snapshot(4));
        Assert.Equal(LocalDiskSpaceRuleStatus.LowSpaceEvidence,low.Status);
        Assert.Equal("low_free_space_review_policy_restricted",low.Reason);
        Assert.False(low.RouteReviewAllowed);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unknown")]
    [InlineData("unknown_reason")]
    [InlineData("duplicate")]
    [InlineData("admin_degraded")]
    [InlineData("inconsistent")]
    [InlineData("missing_server_proof")]
    [InlineData("denied_server_proof")]
    public void Unknown_or_inconsistent_partial_does_not_show_evidence_or_review(string variant)
    {
        var snapshot=Snapshot(); var health=ObservedHealth();
        switch(variant)
        {
            case "missing":health=health[..^1];break;
            case "unknown":health[9]=new("runtime","healthy",false,[]);break;
            case "unknown_reason":health[7]=health[7] with { Reasons=["unknown"] };break;
            case "duplicate":health[9]=health[0];break;
            case "admin_degraded":health[0]=new("administration","administration_unavailable",true,["administration_unavailable"]);break;
            case "inconsistent":health[3]=new("collectors","healthy",false,[]);break;
            case "missing_server_proof":snapshot=snapshot with { AutomationReadOnlyEvidenceReady=null };break;
            case "denied_server_proof":snapshot=snapshot with { AutomationReadOnlyEvidenceReady=false };break;
        }
        snapshot=snapshot with { Health=health };
        Assert.Equal(LocalCpuGuidanceStatus.Blocked,Cpu(snapshot).Status);
        Assert.Equal(LocalDiskSpaceRuleStatus.Blocked,Disk(snapshot).Status);
        Assert.False(Disk(snapshot).RouteReviewAllowed);
    }

    [Fact]
    public void Missing_target_data_stale_or_global_runtime_gate_still_denies()
    {
        var snapshot=Snapshot(4);
        var noCpu=snapshot with { DataState=snapshot.DataState! with { Cpu=snapshot.DataState!.Cpu with { Status="partial" } } };
        var noDisk=snapshot with { DataState=snapshot.DataState! with { Disks=snapshot.DataState!.Disks with { Status="partial" } } };
        Assert.Equal(LocalCpuGuidanceStatus.Insufficient,Cpu(noCpu).Status);
        Assert.Equal(LocalDiskSpaceRuleStatus.Insufficient,Disk(noDisk).Status);
        Assert.False(Disk(noDisk).RouteReviewAllowed);
        foreach(var blocked in new[]{snapshot with { KillSwitch=true },snapshot with { Mode="unknown" }})
        {
            Assert.Equal(LocalCpuGuidanceStatus.Blocked,Cpu(blocked).Status);
            Assert.Equal(LocalDiskSpaceRuleStatus.Blocked,Disk(blocked).Status);
        }
        Assert.Equal(LocalCpuGuidanceStatus.Blocked,Cpu(snapshot,"stale").Status);
        Assert.Equal(LocalDiskSpaceRuleStatus.Blocked,Disk(snapshot,"stale").Status);
        var stale=snapshot with { GeneratedAtUtc=Now.AddMinutes(-4) };
        Assert.Equal(LocalCpuGuidanceStatus.Insufficient,Cpu(stale).Status);
        Assert.Equal(LocalDiskSpaceRuleStatus.Insufficient,Disk(stale).Status);
    }
}
