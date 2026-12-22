using System.ServiceProcess;
using HostAgent.Cli;
using Xunit;
namespace HostAgent.Infrastructure.Tests;

public sealed class ProductServiceLifecycleTests
{
    [Fact]
    public async Task Product_stop_is_non_cascading_and_start_uses_reverse_order()
    {
        var calls=new List<string>();var lifecycle=new ProductServiceLifecycle(name=>new Fake(name,calls));
        await lifecycle.RunAsync(false,default);Assert.Equal(new[]{"stop:HostAgent:False","stop:HostAgent.Helper:False"},calls);
        calls.Clear();lifecycle=new(name=>new Fake(name,calls,ServiceControllerStatus.Stopped));
        await lifecycle.RunAsync(true,default);Assert.Equal(new[]{"start:HostAgent.Helper","start:HostAgent"},calls);
    }
    [Fact]
    public async Task Running_unrelated_dependent_blocks_before_any_product_stop()
    {
        var calls=new List<string>();var lifecycle=new ProductServiceLifecycle(name=>new Fake(name,calls){Dependents=name=="HostAgent.Helper"?["UnrelatedService"]:[]});
        await Assert.ThrowsAsync<InvalidOperationException>(()=>lifecycle.StopRunningAsync(_=>calls.Add("accepted"),_=>calls.Add("stopped"),default));Assert.Empty(calls);
    }

    [Fact]
    public void State_summary_reads_each_product_service_without_mutating_it()
    {
        var calls=new List<string>();
        var lifecycle=new ProductServiceLifecycle(name=>new Fake(name,calls,
            name=="HostAgent"?ServiceControllerStatus.Stopped:ServiceControllerStatus.Running));

        Assert.Equal("HostAgent=Stopped;HostAgent.Helper=Running",lifecycle.DescribeStates());
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Retry_start_only_starts_missing_services_in_helper_before_service_order()
    {
        var calls=new List<string>();
        var statuses=new Dictionary<string,ServiceControllerStatus>(StringComparer.OrdinalIgnoreCase)
        {
            ["HostAgent.Helper"]=ServiceControllerStatus.Stopped,
            ["HostAgent"]=ServiceControllerStatus.Running
        };
        var lifecycle=new ProductServiceLifecycle(name=>new MutableFake(name,calls,statuses));

        await lifecycle.StartMissingAsync(default);

        Assert.Equal(new[]{"start:HostAgent.Helper"},calls);
        Assert.Equal(ServiceControllerStatus.Running,statuses["HostAgent.Helper"]);
        Assert.Equal(ServiceControllerStatus.Running,statuses["HostAgent"]);
    }

    [Fact]
    public async Task Old_policy_recovery_does_not_start_a_service_that_was_initially_stopped()
    {
        var calls=new List<string>();
        var statuses=new Dictionary<string,ServiceControllerStatus>(StringComparer.OrdinalIgnoreCase)
        {
            ["HostAgent.Helper"]=ServiceControllerStatus.Stopped,
            ["HostAgent"]=ServiceControllerStatus.Stopped
        };
        var lifecycle=new ProductServiceLifecycle(name=>new MutableFake(name,calls,statuses));

        await lifecycle.RestorePreviouslyRunningAsync(new HashSet<string>(["HostAgent.Helper"],StringComparer.OrdinalIgnoreCase),default);

        Assert.Equal(new[]{"start:HostAgent.Helper"},calls);
        Assert.Equal(ServiceControllerStatus.Stopped,statuses["HostAgent"]);
    }

    [Fact]
    public async Task Stop_wait_timeout_reports_accepted_stop_without_confirming_completion()
    {
        var calls=new List<string>();
        var accepted=new List<string>();
        var confirmed=new List<string>();
        var lifecycle=new ProductServiceLifecycle(name=>new StopWaitTimeoutFake(name,calls));

        await Assert.ThrowsAsync<System.TimeoutException>(()=>lifecycle.StopRunningAsync(accepted.Add,confirmed.Add,default));

        Assert.Equal(new[]{"HostAgent"},accepted);
        Assert.Empty(confirmed);
        Assert.Equal(new[]{"stop:HostAgent:False"},calls);
    }
    private sealed class Fake(string name,List<string> calls,ServiceControllerStatus status=ServiceControllerStatus.Running):IProductServiceHandle
    {
        public string[] Dependents {get;init;}=[];
        public ServiceControllerStatus Status=>status;
        public IReadOnlyList<string> RunningDependents=>Dependents;
        public void Start()=>calls.Add("start:"+name);
        public void Stop(bool includeDependents)=>calls.Add($"stop:{name}:{includeDependents}");
        public Task WaitAsync(ServiceControllerStatus expected,TimeSpan timeout,CancellationToken token)=>Task.CompletedTask;
        public void Dispose(){}
    }
    private sealed class MutableFake(string name,List<string> calls,Dictionary<string,ServiceControllerStatus> statuses):IProductServiceHandle
    {
        public ServiceControllerStatus Status=>statuses[name];
        public IReadOnlyList<string> RunningDependents=>[];
        public void Start(){calls.Add("start:"+name);statuses[name]=ServiceControllerStatus.Running;}
        public void Stop(bool includeDependents){calls.Add($"stop:{name}:{includeDependents}");statuses[name]=ServiceControllerStatus.Stopped;}
        public Task WaitAsync(ServiceControllerStatus expected,TimeSpan timeout,CancellationToken token)
        {Assert.Equal(expected,statuses[name]);return Task.CompletedTask;}
        public void Dispose(){}
    }
    private sealed class StopWaitTimeoutFake(string name,List<string> calls):IProductServiceHandle
    {
        public ServiceControllerStatus Status=>ServiceControllerStatus.Running;
        public IReadOnlyList<string> RunningDependents=>[];
        public void Start()=>throw new Xunit.Sdk.XunitException("start must not run");
        public void Stop(bool includeDependents)=>calls.Add($"stop:{name}:{includeDependents}");
        public Task WaitAsync(ServiceControllerStatus expected,TimeSpan timeout,CancellationToken token)=>throw new System.TimeoutException("stop_wait_timeout");
        public void Dispose(){}
    }
}
