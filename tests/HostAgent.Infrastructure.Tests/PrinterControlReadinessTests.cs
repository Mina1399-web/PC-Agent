using System.Text.Json;
using HostAgent.Core.Dashboard;
using HostAgent.Core.Orchestration;
using HostAgent.Infrastructure.Dashboard;
using HostAgent.Infrastructure.Security;
using HostAgent.Infrastructure.Storage;
using HostAgent.Service;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class PrinterControlReadinessTests
{
    private static readonly ServiceConfiguration Confirmation = new()
    { ConfigurationAvailable=true, Mode=OperatingMode.Confirmation, ReadOnly=false, KillSwitch=false };
    private static CollectorCycleResult Healthy(string id) => new(id,CollectorCycleStatus.Succeeded,null,0,null);
    private static CollectorCycleResult Partial(string id,params string[] reasons) =>
        new(id,CollectorCycleStatus.Partial,null,0,null) { WarningCodes=reasons };
    private static CollectorCycleResult[] ObservedCycle() =>
    [
        Healthy("system"),
        Partial("cpu-memory","some_process_metrics_access_denied","process_cpu_time_access_denied","some_process_start_times_unavailable","process_start_time_access_denied"),
        Partial("disk","smart_health_unavailable"),
        Partial("process-services","some_process_metrics_access_denied","process_identity_access_denied","some_executable_paths_unavailable"),
        Partial("network","network_adapter_list_truncated"),
        Healthy("event-log"),
    ];
    private static AgentRuntimeHealth ReadyHealth(TimeProvider? clock=null)
    {
        var health=new AgentRuntimeHealth(clock??TimeProvider.System);
        foreach(var name in new[]{"administration","diagnostics","publication"})health.Set(name,false);
        return health;
    }

    [Fact]
    public void Known_noncontrol_partial_cycle_keeps_public_degraded_but_allows_individual_printer_preflight()
    {
        var health=ReadyHealth();
        health.SetCollectors(ObservedCycle()); health.MarkCollectionCycleCompleted();
        var captured=health.CaptureOverviewHealth(Confirmation);
        Assert.True(captured.Degraded);
        Assert.True(captured.PrinterControlReady);
        Assert.True(captured.AutomationReadOnlyEvidenceReady);
        Assert.Contains(captured.Components,h=>h.Component=="collectors"&&h.Degraded);
        Assert.True(health.Degraded);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("unknown_collector")]
    [InlineData("unknown_raw_warning")]
    [InlineData("wrong_collector_warning")]
    [InlineData("missing_warning")]
    [InlineData("duplicate_warning")]
    [InlineData("warning_when_successful")]
    [InlineData("failed")]
    [InlineData("unavailable")]
    [InlineData("backoff")]
    public void Invalid_new_cycle_clears_previous_readiness_and_fails_closed(string variant)
    {
        var health=ReadyHealth(); health.SetCollectors(ObservedCycle()); health.MarkCollectionCycleCompleted();
        Assert.True(health.IsPrinterControlReady(Confirmation));
        var cycle=ObservedCycle();
        switch(variant)
        {
            case "missing":cycle=cycle[..^1];break;
            case "duplicate":cycle[5]=cycle[0];break;
            case "unknown_collector":cycle[5]=Healthy("unknown");break;
            case "unknown_raw_warning":cycle[1]=Partial("cpu-memory","some_process_metrics_access_denied","hidden_unrecognized_warning");break;
            case "wrong_collector_warning":cycle[1]=Partial("cpu-memory","network_adapter_list_truncated");break;
            case "missing_warning":cycle[1]=Partial("cpu-memory");break;
            case "duplicate_warning":cycle[1]=Partial("cpu-memory","some_process_metrics_access_denied","some_process_metrics_access_denied");break;
            case "warning_when_successful":cycle[0]=Healthy("system") with { WarningCodes=["windows_version_registry_unavailable"] };break;
            case "failed":cycle[1]=cycle[1] with { Status=CollectorCycleStatus.Failed, FailureCode="collector_exception" };break;
            case "unavailable":cycle[1]=cycle[1] with { Status=CollectorCycleStatus.Unavailable };break;
            case "backoff":cycle[1]=cycle[1] with { ConsecutiveFailures=1, RetryAtUtc=DateTimeOffset.UtcNow.AddMinutes(1) };break;
        }
        health.SetCollectors(cycle); health.MarkCollectionCycleCompleted();
        Assert.False(health.IsPrinterControlReady(Confirmation));
    }

    [Fact]
    public void Raw_unknown_warning_cannot_disappear_into_display_projection_and_enable_read_only_evidence()
    {
        var health=ReadyHealth(); var cycle=ObservedCycle();
        cycle[1]=Partial("cpu-memory","some_process_metrics_access_denied","hidden_unrecognized_warning");
        health.SetCollectors(cycle); health.MarkCollectionCycleCompleted();
        var captured=health.CaptureOverviewHealth(Confirmation);
        var projected=Assert.Single(captured.Components,h=>h.Component=="cpu-memory");
        Assert.DoesNotContain("hidden_unrecognized_warning",projected.Reasons);
        Assert.Contains("some_process_metrics_access_denied",projected.Reasons);
        Assert.True(captured.Degraded);
        Assert.False(captured.PrinterControlReady);
        Assert.False(captured.AutomationReadOnlyEvidenceReady);
    }

    [Fact]
    public void Scoped_read_only_readiness_allows_known_shadow_mode_but_never_grants_printer_control()
    {
        var health=ReadyHealth(); health.SetCollectors(ObservedCycle()); health.MarkCollectionCycleCompleted();
        var shadow=Confirmation with { Mode=OperatingMode.Shadow, ReadOnly=true };
        Assert.True(health.CaptureOverviewHealth(shadow).AutomationReadOnlyEvidenceReady);
        Assert.False(health.CaptureOverviewHealth(shadow).PrinterControlReady);
        Assert.False(health.CaptureOverviewHealth(shadow with { KillSwitch=true }).AutomationReadOnlyEvidenceReady);
        Assert.False(health.CaptureOverviewHealth(shadow with { ConfigurationAvailable=false }).AutomationReadOnlyEvidenceReady);
        Assert.False(health.CaptureOverviewHealth(shadow with { Mode=(OperatingMode)99 }).AutomationReadOnlyEvidenceReady);
    }

    [Fact]
    public void Missing_unknown_or_degraded_control_health_and_policy_flags_deny()
    {
        var missing=new AgentRuntimeHealth(); missing.SetCollectors(ObservedCycle()); missing.MarkCollectionCycleCompleted();
        Assert.False(missing.IsPrinterControlReady(Confirmation));
        foreach(var component in new[]{"administration","diagnostics","publication","collection_worker","unexpected"})
        {
            var health=ReadyHealth(); health.SetCollectors(ObservedCycle()); health.MarkCollectionCycleCompleted();
            health.Set(component,component!="unexpected");
            Assert.False(health.IsPrinterControlReady(Confirmation));
        }
        var ready=ReadyHealth(); ready.SetCollectors(ObservedCycle()); ready.MarkCollectionCycleCompleted();
        Assert.False(ready.IsPrinterControlReady(Confirmation with { ConfigurationAvailable=false }));
        Assert.False(ready.IsPrinterControlReady(Confirmation with { ReadOnly=true }));
        Assert.False(ready.IsPrinterControlReady(Confirmation with { KillSwitch=true }));
        Assert.False(ready.IsPrinterControlReady(Confirmation with { Mode=OperatingMode.Shadow }));
    }

    [Fact]
    public void A_cycle_without_worker_completion_or_invalidated_by_timeout_denies()
    {
        var health=ReadyHealth(); health.SetCollectors(ObservedCycle());
        Assert.False(health.IsPrinterControlReady(Confirmation));
        health.MarkCollectionCycleCompleted(); Assert.True(health.IsPrinterControlReady(Confirmation));
        health.SetCollectors(ObservedCycle()); Assert.False(health.IsPrinterControlReady(Confirmation));
        health.InvalidatePrinterCycle(); health.MarkCollectionCycleCompleted();
        Assert.False(health.IsPrinterControlReady(Confirmation));
    }

    [Fact]
    public void Monotonic_cycle_expiration_and_clock_rollback_deny()
    {
        var clock=new ManualClock(); var health=ReadyHealth(clock);
        Assert.False(health.IsPrinterControlReady(Confirmation));
        health.SetCollectors(ObservedCycle()); health.MarkCollectionCycleCompleted();
        Assert.True(health.IsPrinterControlReady(Confirmation));
        clock.Timestamp=TimeSpan.FromMinutes(3).Ticks+1;
        Assert.False(health.IsPrinterControlReady(Confirmation));
        health.SetCollectors(ObservedCycle()); health.MarkCollectionCycleCompleted(); clock.Timestamp--;
        Assert.False(health.IsPrinterControlReady(Confirmation));
    }

    [Fact]
    public async Task Overview_issues_explicit_readiness_without_masking_degraded_or_activating_any_action()
    {
        var path=Path.Combine(Path.GetTempPath(),"printer-readiness-"+Guid.NewGuid()+".db");
        try
        {
            await using var store=new SqliteHostAgentStore(path); await store.InitializeAsync(default);
            var health=ReadyHealth(); health.SetCollectors(ObservedCycle()); health.MarkCollectionCycleCompleted();
            var dispatcher=new DashboardDispatcher(store,Confirmation,health,TimeProvider.System);
            async Task<DashboardSnapshot> Read()
            {
                var bytes=await dispatcher.DispatchAsync(ViewProtocol.Request("overview",new {}),default);
                using var doc=JsonDocument.Parse(bytes);
                return doc.RootElement.GetProperty("data").Deserialize<DashboardSnapshot>()!;
            }
            var initial=await Read(); Assert.True(initial.Degraded); Assert.True(initial.PrinterControlReady); Assert.True(initial.AutomationReadOnlyEvidenceReady);
            health.Set("administration",true);
            var denied=await Read(); Assert.True(denied.Degraded); Assert.False(denied.PrinterControlReady); Assert.False(denied.AutomationReadOnlyEvidenceReady);
        }
        finally { File.Delete(path); File.Delete(path+"-wal"); File.Delete(path+"-shm"); }
    }

    private sealed class ManualClock : TimeProvider
    {
        internal long Timestamp;
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        public override long GetTimestamp()=>Timestamp;
    }
}
