using System.ServiceProcess;
namespace HostAgent.Cli;

public interface IProductServiceHandle:IDisposable
{
    ServiceControllerStatus Status {get;}
    IReadOnlyList<string> RunningDependents {get;}
    void Start();
    void Stop(bool includeDependents);
    Task WaitAsync(ServiceControllerStatus expected,TimeSpan timeout,CancellationToken token);
}
public sealed class ProductServiceLifecycle(Func<string,IProductServiceHandle> open)
{
    private static readonly string[] ProductNames=["HostAgent","HostAgent.Helper"];
    public static ProductServiceLifecycle Native()=>new(name=>new NativeHandle(name));
    public IReadOnlySet<string> CaptureRunningServices()
    {
        var running=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var name in ProductNames)
        {
            using var service=open(name);
            switch(service.Status)
            {
                case ServiceControllerStatus.Running: running.Add(name); break;
                case ServiceControllerStatus.Stopped: break;
                default: throw new InvalidOperationException("product_service_state_unstable");
            }
        }
        return running;
    }

    public string DescribeStates()
    {
        static string Read(Func<string,IProductServiceHandle> open, string name)
        {
            try { using var service = open(name); return service.Status.ToString(); }
            catch { return "Unavailable"; }
        }
        return $"HostAgent={Read(open, "HostAgent")};HostAgent.Helper={Read(open, "HostAgent.Helper")}";
    }

    public async Task RunAsync(bool start,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(start)
        {
            await StartServicesAsync(null,token);
            return;
        }
        await StopRunningAsync(_=>{},_=>{},token);
    }

    public async Task StopRunningAsync(Action<string> stopAccepted,Action<string> stopped,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(stopAccepted);
        ArgumentNullException.ThrowIfNull(stopped);
        foreach(var name in ProductNames)
        {
            using var service=open(name);
            if(service.RunningDependents.Any(x=>!ProductNames.Contains(x,StringComparer.OrdinalIgnoreCase)))
                throw new InvalidOperationException("unrelated_dependent_service");
        }
        foreach(var name in ProductNames)
        {
            token.ThrowIfCancellationRequested();using var service=open(name);
            if(service.Status==ServiceControllerStatus.Stopped)continue;
            if(service.Status!=ServiceControllerStatus.Running)throw new InvalidOperationException("product_service_state_unstable");
            service.Stop(false);
            stopAccepted(name);
            await service.WaitAsync(ServiceControllerStatus.Stopped,TimeSpan.FromSeconds(30),token);
            stopped(name);
        }
    }

    public Task StartMissingAsync(CancellationToken token)=>StartServicesAsync(null,token);

    public Task RestorePreviouslyRunningAsync(IReadOnlySet<string> previouslyRunning,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(previouslyRunning);
        return StartServicesAsync(previouslyRunning,token);
    }

    private async Task StartServicesAsync(IReadOnlySet<string>? allowedServices,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        foreach(var name in ProductNames.Reverse())
        {
            if(allowedServices is not null&&!allowedServices.Contains(name))continue;
            token.ThrowIfCancellationRequested();using var service=open(name);
            var status=service.Status;
            if(status==ServiceControllerStatus.Running)continue;
            if(status!=ServiceControllerStatus.Stopped)throw new InvalidOperationException("product_service_state_unstable");
            service.Start();
            await service.WaitAsync(ServiceControllerStatus.Running,TimeSpan.FromSeconds(30),token);
        }
    }
    private sealed class NativeHandle(string name):IProductServiceHandle
    {
        private readonly ServiceController _service=new(name);
        public ServiceControllerStatus Status {get{_service.Refresh();return _service.Status;}}
        public IReadOnlyList<string> RunningDependents
        {
            get
            {
                var names=new List<string>();
                foreach(var dependent in _service.DependentServices)
                    using(dependent){if(dependent.Status!=ServiceControllerStatus.Stopped)names.Add(dependent.ServiceName);}
                return names;
            }
        }
        public void Start()=>_service.Start();
        public void Stop(bool includeDependents)=>_service.Stop(includeDependents);
        public async Task WaitAsync(ServiceControllerStatus expected,TimeSpan timeout,CancellationToken token)
        {
            var watch=System.Diagnostics.Stopwatch.StartNew();
            while(Status!=expected)
            {
                if(watch.Elapsed>=timeout)throw new System.TimeoutException("product_service_timeout");
                await Task.Delay(100,token);
            }
        }
        public void Dispose()=>_service.Dispose();
    }
}
