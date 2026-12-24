using System.Security.Principal;
using HostAgent.Core.Models.Remediation;
using HostAgent.Core.Policy;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Security;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class PolicyGenerationJournalV2Tests
{
    [Fact]
    public async Task Helper_dispatch_denies_pending_policy_chain_before_audit_or_executor()
    {
        using var policyDirectory = new ProtectedPolicyDirectory();
        var frames = FreshInstallSuccess();
        AddOrdinaryPair(frames, appendActive: false);
        var gate = CreateHelperGate(policyDirectory, frames, FlatService(), FlatHelper());
        await using var helperJournal = new Task3Fixture();
        var dispatcher = new HelperDispatcher(helperJournal.Journal, helperJournal.Executor, new PolicyEngine(), gate);

        var response = await dispatcher.ExecuteAsync(Task3Fixture.Request(), Task3Fixture.CallerSid, default);

        Assert.Equal(HelperResult.Denied, response.Result);
        Assert.Equal("policy_generation_journal_pending", response.Code);
        Assert.Equal(0, helperJournal.Executor.Calls);
    }

    [Fact]
    public async Task Helper_dispatch_denies_projection_mismatch_before_audit_or_executor()
    {
        using var policyDirectory = new ProtectedPolicyDirectory();
        var frames = FreshInstallSuccess();
        var helperBytes = FlatHelper(executionTimeout: 14);
        var gate = CreateHelperGate(policyDirectory, frames, FlatService(), helperBytes);
        await using var helperJournal = new Task3Fixture();
        var dispatcher = new HelperDispatcher(helperJournal.Journal, helperJournal.Executor, new PolicyEngine(), gate);

        var response = await dispatcher.ExecuteAsync(Task3Fixture.Request(), Task3Fixture.CallerSid, default);

        Assert.Equal(HelperResult.Denied, response.Result);
        Assert.Equal("policy_generation_projection_pair_mismatch", response.Code);
        Assert.Equal(0, helperJournal.Executor.Calls);
    }

    [Fact]
    public async Task Helper_dispatch_denies_installed_identity_mismatch_before_audit_or_executor()
    {
        using var policyDirectory = new ProtectedPolicyDirectory();
        var frames = FreshInstallSuccess();
        var gate = CreateHelperGate(policyDirectory, frames, FlatService(), FlatHelper(), SourceIdentity);
        await using var helperJournal = new Task3Fixture();
        var dispatcher = new HelperDispatcher(helperJournal.Journal, helperJournal.Executor, new PolicyEngine(), gate);

        var response = await dispatcher.ExecuteAsync(Task3Fixture.Request(), Task3Fixture.CallerSid, default);

        Assert.Equal(HelperResult.Denied, response.Result);
        Assert.Equal("policy_generation_installed_identity_mismatch", response.Code);
        Assert.Equal(0, helperJournal.Executor.Calls);
    }

    [Fact]
    public void Helper_gate_returns_a_lease_only_for_matching_active_identity_and_projection_pair()
    {
        using var policyDirectory = new ProtectedPolicyDirectory();
        var gate = CreateHelperGate(policyDirectory, FreshInstallSuccess(), FlatService(), FlatHelper());

        var result = gate.Acquire();

        Assert.Equal(HelperPolicyGenerationGateStatus.Authorized, result.Status);
        var lease = Assert.IsType<HelperPolicyGenerationDispatchLease>(result.Lease);
        Assert.True(lease.Snapshot.Settings.ReadOnly);
        Assert.True(lease.Snapshot.Settings.Shadow);
        lease.Dispose();
    }

    [Fact]
    public void Configuration_apply_waits_for_helper_dispatch_lease_then_commits_on_the_same_mutex()
    {
        using var policyDirectory = new ProtectedPolicyDirectory();
        var servicePath = Path.Combine(policyDirectory.Path, "service.json");
        var helperPath = Path.Combine(policyDirectory.Path, "helper.json");
        var helperBytes = FlatHelper();
        var gate = CreateHelperGate(policyDirectory, FreshInstallSuccess(), FlatService(), helperBytes);
        var gateResult = gate.Acquire();
        Assert.Equal(HelperPolicyGenerationGateStatus.Authorized, gateResult.Status);
        using var dispatchLease = Assert.IsType<HelperPolicyGenerationDispatchLease>(gateResult.Lease);

        var coordinator = new PolicyGenerationApplyCoordinator(
            new PolicyGenerationJournalV2FileStore(Path.Combine(policyDirectory.Path, "policy-generation.journal")),
            kind => File.ReadAllBytes(kind == InstallerProjectionKind.Service ? servicePath : helperPath),
            (kind, bytes) => File.WriteAllBytes(kind == InstallerProjectionKind.Service ? servicePath : helperPath, bytes),
            () => PolicyGenerationTransactionMutex.TryAcquire(policyDirectory.Path, policyDirectory.ServiceSid,
                TimeSpan.FromSeconds(5)));

        PolicyGenerationApplyResult? apply = null;
        using var started = new ManualResetEventSlim();
        var configure = new Thread(() =>
        {
            started.Set();
            apply = coordinator.Apply(OperatingMode.Shadow, true, false, policyDirectory.ServiceSid.Value);
        });
        configure.Start();
        Assert.True(started.Wait(TimeSpan.FromSeconds(2)));
        Assert.False(configure.Join(TimeSpan.FromMilliseconds(200)), "Configure entered while Helper still owned the dispatch lease.");
        dispatchLease.Dispose();
        Assert.True(configure.Join(TimeSpan.FromSeconds(5)));

        Assert.NotNull(apply);
        Assert.Equal(PolicyGenerationApplyStatus.Applied, apply.Status);
        Assert.Equal(helperBytes, File.ReadAllBytes(helperPath));
        var chain = Assert.IsType<PolicyGenerationJournalV2Chain>(
            new PolicyGenerationJournalV2FileStore(Path.Combine(policyDirectory.Path, "policy-generation.journal"),
                policyDirectory.ServiceSid).Read().Version2Chain);
        Assert.Equal(2UL, chain.EffectivePolicyGeneration);
    }

    [Fact]
    public async Task Installed_helper_gate_denies_when_bootstrap_journal_or_identity_is_absent()
    {
        using var policyDirectory = new ProtectedPolicyDirectory();
        await using var helperJournal = new Task3Fixture();
        var gate = HelperPolicyGenerationGateFactory.CreateInstalled(policyDirectory.Path, policyDirectory.Path,
            policyDirectory.ServiceSid);
        var dispatcher = new HelperDispatcher(helperJournal.Journal, helperJournal.Executor, new PolicyEngine(), gate);

        var response = await dispatcher.ExecuteAsync(Task3Fixture.Request(), Task3Fixture.CallerSid, default);

        Assert.Equal(HelperResult.Denied, response.Result);
        Assert.Equal("policy_generation_journal_unavailable", response.Code);
        Assert.Equal(0, helperJournal.Executor.Calls);
    }

    private static PolicyGenerationHelperDispatchGate CreateHelperGate(
        ProtectedPolicyDirectory fixture, IReadOnlyList<byte[]> frames, byte[] serviceBytes, byte[] helperBytes,
        InstallerBinaryIdentity? currentIdentity = null)
    {
        File.WriteAllBytes(Path.Combine(fixture.Path, "policy-generation.journal"), frames.SelectMany(static frame => frame).ToArray());
        File.WriteAllBytes(Path.Combine(fixture.Path, "service.json"), serviceBytes);
        File.WriteAllBytes(Path.Combine(fixture.Path, "helper.json"), helperBytes);
        return new PolicyGenerationHelperDispatchGate(fixture.Path, fixture.ServiceSid,
            new PolicyGenerationJournalV2FileStore(Path.Combine(fixture.Path, "policy-generation.journal"), fixture.ServiceSid),
            () => currentIdentity ?? TargetIdentity,
            () => File.ReadAllBytes(Path.Combine(fixture.Path, "service.json")),
            () => File.ReadAllBytes(Path.Combine(fixture.Path, "helper.json")),
            () => false);
    }

    private sealed class ProtectedPolicyDirectory : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "host-agent-dispatch-gate-" + Guid.NewGuid().ToString("N"));
        internal SecurityIdentifier ServiceSid { get; }
        internal ProtectedPolicyDirectory()
        {
            using var identity = WindowsIdentity.GetCurrent();
            ServiceSid = Assert.IsType<SecurityIdentifier>(identity.User);
            HostAgentDataDirectory.EnsureSecure(Path, ServiceSid);
        }
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
