using HostAgent.PowerDiagnostics.Models;

namespace HostAgent.PowerDiagnostics.Providers;

public interface IPowerDataProvider
{
    string SourceDescription { get; }

    bool IsSimulated { get; }

    Task<PowerRawData> ReadAsync(CancellationToken cancellationToken = default);

    Task<PowerPlanCatalog> ReadPlanCatalogAsync(CancellationToken cancellationToken = default);

    Task<PowerPlanSwitchResult> SetActivePlanAsync(Guid schemeGuid, CancellationToken cancellationToken = default);

    Task<PowerTimeoutUpdateResult> SetTimeoutAsync(
        Guid expectedActiveSchemeGuid,
        PowerSettingTarget target,
        PowerTimeout timeout,
        CancellationToken cancellationToken = default);
}
