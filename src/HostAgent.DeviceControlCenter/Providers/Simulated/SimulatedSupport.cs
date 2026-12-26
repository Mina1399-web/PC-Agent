using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Providers.Simulated;

internal static class SimulatedSupport
{
    public static OperationResult Blocked(TimeProvider clock, string actionCode, string? targetId) =>
        new(OperationOutcome.SimulationBlocked, actionCode, targetId, clock.GetUtcNow(), "ErrSimulationBlocked");
}
