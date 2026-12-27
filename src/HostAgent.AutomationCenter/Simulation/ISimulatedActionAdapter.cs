namespace HostAgent.AutomationCenter;

public interface ISimulatedActionAdapter
{
    Task<SimulatedActionResult> ExecuteAsync(SimulatedActionRequest request, CancellationToken cancellationToken);

    Task<SimulatedReadbackResult> ReadBackAsync(SimulatedActionRequest request, CancellationToken cancellationToken);
}
