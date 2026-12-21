using HostAgent.Infrastructure.Security;

namespace HostAgent.Infrastructure.Tests;

internal sealed class TestHelperPolicyGenerationGate(
    Func<HelperPolicyGenerationSnapshot> snapshot) : IHelperPolicyGenerationGate
{
    public HelperPolicyGenerationGateAcquireResult Acquire() =>
        new(HelperPolicyGenerationGateStatus.Authorized, "test_active_policy",
            new HelperPolicyGenerationDispatchLease(new TestLease(), snapshot()));

    private sealed class TestLease : IDisposable
    {
        public void Dispose() { }
    }
}
