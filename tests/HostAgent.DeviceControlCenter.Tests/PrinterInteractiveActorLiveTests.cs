using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Providers.Live;
using Xunit;

namespace HostAgent.DeviceControlCenter.Tests;

// Explicit opt-in in a normal, active, non-elevated Windows desktop session.
// This regression exercises the actual read-only actor gate, not a printer or job.
public sealed class PrinterInteractiveActorLiveFactAttribute : FactAttribute
{
    public PrinterInteractiveActorLiveFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("HOSTAGENT_TEST_ACTIVE_INTERACTIVE_ACTOR") != "1")
            Skip = "Requires explicit opt-in on a normal active, non-elevated Windows desktop session.";
    }
}

public sealed class PrinterInteractiveActorLiveTests
{
    [PrinterInteractiveActorLiveFact]
    public async Task Current_interactive_actor_is_recognized_without_spooler_access()
    {
        // Match the native contract's worker context. Never report the actor identifier.
        var recognized = await Task.Run(() => !string.IsNullOrWhiteSpace(new WinspoolJobPermissionNative().InteractiveActor()));
        Assert.True(recognized, "Expected the ordinary active interactive Windows actor to be recognized.");
    }

    [PrinterInteractiveActorLiveFact]
    public async Task Private_reservation_reads_owner_group_and_protected_dacl_without_spooler_access()
    {
        // A unique synthetic reservation only. No actual printer/job handle or SetJob.
        await Task.Run(() =>
        {
            var target = new PrinterJobControlTarget(PrinterStableId: "HostAgentSynthetic-" + Guid.NewGuid().ToString("N"), JobId: 1);
            var result = new NamedPrinterJobReservation().TryAcquire(target);
            using var lease = result.Lease;
            Assert.False(result.Busy);
            Assert.NotNull(lease);
        });
    }
}
