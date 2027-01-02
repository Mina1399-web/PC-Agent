using System.Security.Principal;
using Microsoft.Extensions.DependencyInjection;
using HostAgent.Core.Contracts;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Security;
using HostAgent.Infrastructure.Storage;
using Microsoft.Extensions.Logging;
using HostAgent.Infrastructure.Dashboard;
namespace HostAgent.Service;
public static class ServiceAdministration
{
    public static void Add(IServiceCollection services,SecurityIdentifier serviceSid,string pipeName="HostAgent.Admin.v1",SecurityIdentifier? operatorRole=null)
    {
        services.AddSingleton(sp=>
        {
            var logger=sp.GetRequiredService<ILogger<DashboardDispatcher>>();
            return new DashboardDispatcher(sp.GetRequiredService<IHostAgentStore>(),
                sp.GetRequiredService<ServiceConfiguration>(),sp.GetRequiredService<AgentRuntimeHealth>(),TimeProvider.System,
                value=>
                {
                    if(value.Kind!="completed")
                        logger.LogWarning(ServiceWarningEvents.ViewDispatchFailure, "View dispatch stage {Stage} failed ({Kind}) after {ElapsedMilliseconds} ms.",
                            value.Stage,value.Kind,value.ElapsedMilliseconds);
                    else if(value.ElapsedMilliseconds>=500)
                        logger.LogWarning(ServiceWarningEvents.ViewDispatchSlow, "View dispatch stage {Stage} took {ElapsedMilliseconds} ms.",
                            value.Stage,value.ElapsedMilliseconds);
                }, sp.GetService<HardwareInventoryCache>(), sp.GetService<DeviceHealthCache>(), sp.GetService<DefenderStatusCache>(),
                sp.GetService<FirewallPostureCache>(), sp.GetService<SecureBootStatusCache>(),
                tpmBitLockerStatus: sp.GetService<TpmBitLockerStatusCache>(),
                gpuEngineStatus: sp.GetService<GpuEngineStatusCache>(),
                notificationHistory: sp.GetService<INotificationHistoryReader>());
        });
        services.AddHostedService(sp=>
        {
            var logger=sp.GetRequiredService<ILogger<DashboardWorker>>();
            var server=new AdminPipeServer("HostAgent.View.v1",serviceSid,
                new(WellKnownSidType.InteractiveSid,null),sp.GetRequiredService<DashboardDispatcher>().DispatchAsync,
                TimeSpan.FromSeconds(10),reportDiagnostic:value=>logger.LogWarning(ServiceWarningEvents.ViewPipeFailure,
                    "View pipe failed at {Stage} ({Kind}) after {ElapsedMilliseconds} ms.",
                    value.Stage,value.Kind,value.ElapsedMilliseconds));
            return new DashboardWorker(server.ServeOnceAsync,value=>logger.LogWarning(ServiceWarningEvents.ViewWorkerFailure,
                "View worker failed at {Stage} ({Kind}); retrying after {RetryDelayMilliseconds} ms.",
                value.Stage,value.Kind,value.RetryDelayMilliseconds));
        });
        services.AddSingleton(sp=>
        {
            var store=sp.GetRequiredService<IHostAgentStore>() as SqliteHostAgentStore
                ??throw new InvalidOperationException("secret_audit_store_unavailable");
            var secrets=sp.GetRequiredService<ProtectedSecretStore>();
            var gate=new ObservedSecretCommandActivationGate(store,serviceSid,token=>
            {
                token.ThrowIfCancellationRequested();
                return ValueTask.FromResult(SecretWriterCommitWitness.Observe(serviceSid));
            });
            return new SecretCommandDispatcher(new SecretCommandChallengeBook(()=>DateTimeOffset.UtcNow),
                store,store,serviceSid,gate,secrets.WriteAsync,secrets.VerifyExistingValue,()=>DateTimeOffset.UtcNow);
        });
        services.AddSingleton(sp=>
        {
            var store=sp.GetRequiredService<IHostAgentStore>();
            var remediation=sp.GetRequiredService<RemediationCoordinator>();
            var configuration=sp.GetRequiredService<ServiceConfiguration>();
            var health=sp.GetRequiredService<AgentRuntimeHealth>();
            // Non-production injected stores cannot activate a credential writer.
            return store is SqliteHostAgentStore sqlite&&sp.GetService<ProtectedSecretStore>() is not null
                ?new AdminDispatcher(store,remediation,configuration,health,
                    new SecretCommandWireAdapter(sp.GetRequiredService<SecretCommandDispatcher>()),
                    token=>sqlite.TryActivateWitnessedInstallation(serviceSid,token))
                :new AdminDispatcher(store,remediation,configuration,health);
        });
        services.AddHostedService(sp=>new AdminWorker(new AdminPipeServer(pipeName,serviceSid,
            operatorRole??new(WellKnownSidType.BuiltinAdministratorsSid,null),sp.GetRequiredService<AdminDispatcher>().DispatchAuthenticatedAsync,
            TimeSpan.FromSeconds(30),code=>sp.GetRequiredService<ILogger<AdminWorker>>().LogWarning(ServiceWarningEvents.AdminConnectionRejected, "Administrative connection rejected: {Code}.",code)).ServeOnceAsync,sp.GetRequiredService<AgentRuntimeHealth>()));
    }
}
