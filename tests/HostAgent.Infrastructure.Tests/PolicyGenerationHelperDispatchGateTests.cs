using HostAgent.Cli;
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

    // This is a source-level refusal harness: the existing workflow, journal decoder, Helper gate,
    // and apply coordinator are real, but projections, journal I/O, and lifecycle callbacks are synthetic.
    // Presenting a Pending or torn chain here is not evidence that an installed second process encountered it.
    [Theory]
    [InlineData("missing", HelperPolicyGenerationGateStatus.Unavailable, "journal_unavailable", "Rejected", "transition_unavailable")]
    [InlineData("invalid", HelperPolicyGenerationGateStatus.Unavailable, "journal_unavailable", "Rejected", "transition_unavailable")]
    [InlineData("stale", HelperPolicyGenerationGateStatus.Rejected, "projection_pair_mismatch", "Rejected", "projection_pair_mismatch")]
    [InlineData("pending", HelperPolicyGenerationGateStatus.RecoveryRequired, "journal_pending", "RecoveryRequired", "journal_pending")]
    [InlineData("torn", HelperPolicyGenerationGateStatus.Unavailable, "journal_unavailable", "Rejected", "transition_unavailable")]
    [InlineData("legacy-v1", HelperPolicyGenerationGateStatus.Unavailable, "journal_unavailable", "Rejected", "journal_chain_unavailable")]
    public void Configure_refusal_preserves_presented_journal_generation_and_both_projections(
        string state, HelperPolicyGenerationGateStatus gateStatus, string gateReason,
        string coordinatorStatus, string coordinatorReason)
    {
        using var harness = new SyntheticConfigureHarness();
        harness.Present(state);
        var before = harness.Capture();
        harness.AssertPresentedGeneration(state);
        var workflow = harness.CreateWorkflow();

        // The workflow must decline before even attempting to stop Service or Helper or invoking apply.
        Assert.Equal(ConfigurationWorkflowStatus.ActivePolicyUnverified,
            workflow.Run(["configure", "Shadow", "on", "off"]));
        Assert.Null(workflow.LastPolicyGeneration);
        var refusal = Assert.Single(harness.GateResults);
        Assert.Equal(gateStatus, refusal.Status);
        Assert.Equal(gateReason, refusal.Reason);
        Assert.Null(refusal.Lease);
        Assert.Equal(0, harness.ApplyCalls);
        Assert.Empty(harness.LifecycleCalls);
        harness.AssertUnchanged(before);
        harness.AssertPresentedGeneration(state);

        // Independently exercise the existing coordinator's guard, not just the workflow's front gate.
        // Both independently reject the same presented journal/projections without any writer call.
        var directRefusal = harness.ApplyCoordinator();
        Assert.Equal(Enum.Parse<PolicyGenerationApplyStatus>(coordinatorStatus), directRefusal.Status);
        Assert.Equal(coordinatorReason, directRefusal.Reason);
        Assert.Null(directRefusal.EffectiveGeneration);
        Assert.Empty(harness.LifecycleCalls);
        harness.AssertUnchanged(before);
        harness.AssertPresentedGeneration(state);
    }

    [Theory]
    [InlineData("missing-service")]
    [InlineData("missing-helper")]
    [InlineData("invalid-service")]
    [InlineData("invalid-helper")]
    public void Configure_refuses_unreadable_or_malformed_projection_before_any_lifecycle_or_writer_call(string state)
    {
        using var harness = new SyntheticConfigureHarness();
        harness.Present(state);
        var before = harness.Capture();
        var workflow = harness.CreateWorkflow();

        Assert.Equal(ConfigurationWorkflowStatus.ActivePolicyUnverified,
            workflow.Run(["configure", "Shadow", "on", "off"]));
        var refusal = Assert.Single(harness.GateResults);
        Assert.Equal(HelperPolicyGenerationGateStatus.Unavailable, refusal.Status);
        Assert.Equal("policy_validation_failed", refusal.Reason);
        Assert.Null(refusal.Lease);
        Assert.Equal(0, harness.ApplyCalls);
        Assert.Empty(harness.LifecycleCalls);
        harness.AssertUnchanged(before);
        Assert.Equal(1UL, harness.Store.Read().Version2Chain!.EffectivePolicyGeneration);
    }

    [Fact]
    public void Configure_retry_start_rejects_stale_generation_against_verified_active_pair_without_restart()
    {
        using var harness = new SyntheticConfigureHarness();
        // A genuine synthetic transaction creates generation 2 and its matching pair. The retry request
        // explicitly references the previous generation through the existing RetryStart entry point.
        harness.CommitSyntheticChange();
        var before = harness.Capture();
        var workflow = harness.CreateWorkflow();

        Assert.Equal(ConfigurationWorkflowStatus.RecoveryRequired,
            workflow.RetryStart(["configure", "retry-start", "1"], 1));
        Assert.Equal(2UL, workflow.LastPolicyGeneration);
        Assert.Equal(HelperPolicyGenerationGateStatus.Authorized, Assert.Single(harness.GateResults).Status);
        Assert.Equal(0, harness.ApplyCalls);
        Assert.Empty(harness.LifecycleCalls);
        harness.AssertUnchanged(before);
        Assert.Equal(2UL, harness.Store.Read().Version2Chain!.EffectivePolicyGeneration);
    }

    [Fact]
    public void Configure_matching_active_control_commits_using_synthetic_writers_and_lifecycle_only()
    {
        using var harness = new SyntheticConfigureHarness();
        var before = harness.Capture();
        var workflow = harness.CreateWorkflow();

        Assert.Equal(ConfigurationWorkflowStatus.Applied,
            workflow.Run(["configure", "Shadow", "on", "off"]));
        Assert.Equal(2UL, workflow.LastPolicyGeneration);
        Assert.Equal(1, harness.ApplyCalls);
        Assert.Equal(new[] { "capture", "stop-service", "stop-helper", "start-helper", "start-service" }, harness.LifecycleCalls);
        Assert.Collection(harness.GateResults,
            initial => Assert.Equal(HelperPolicyGenerationGateStatus.Authorized, initial.Status),
            committed => Assert.Equal(HelperPolicyGenerationGateStatus.Authorized, committed.Status));
        Assert.Equal(2, harness.JournalAppendCalls);
        Assert.Equal(new[] { InstallerProjectionKind.Service }, harness.ProjectionWrites);
        Assert.Equal(before.Helper, harness.Capture().Helper);
        Assert.True(ServiceConfiguration.Parse(harness.Capture().Service!).EnablePushover);
        var chain = Assert.IsType<PolicyGenerationJournalV2Chain>(harness.Store.Read().Version2Chain);
        Assert.Equal(2UL, chain.EffectivePolicyGeneration);
        Assert.Equal(4, chain.Records.Count);
        Assert.False(chain.RecoveryRequired);
    }

    private sealed class SyntheticConfigureHarness : IDisposable
    {
        private readonly ProtectedPolicyDirectory directory = new();
        private readonly SyntheticJournalIo journalIo = new();
        private byte[]? service = FlatService();
        private byte[]? helper = FlatHelper();
        internal PolicyGenerationJournalV2FileStore Store { get; }
        internal List<HelperPolicyGenerationGateAcquireResult> GateResults { get; } = [];
        internal List<string> LifecycleCalls { get; } = [];
        internal List<InstallerProjectionKind> ProjectionWrites { get; } = [];
        internal int ApplyCalls { get; private set; }
        internal int JournalAppendCalls => journalIo.AppendCalls;

        internal SyntheticConfigureHarness()
        {
            journalIo.Bytes = FreshInstallSuccess().SelectMany(static frame => frame).ToArray();
            // The protected temporary directory provides only a real mutex identity for the Helper gate.
            // No installed-policy path, registry identity reader, or Windows service lifecycle is used.
            Store = new PolicyGenerationJournalV2FileStore(Path.Combine(directory.Path, "synthetic-journal"), journalIo);
        }

        internal void Present(string state)
        {
            switch (state)
            {
                case "missing": journalIo.Bytes = null; break;
                case "invalid": journalIo.Bytes![^1] ^= 0x80; break;
                case "stale":
                    CommitSyntheticChange();
                    // Restore the exact previous Service bytes in the fixture, not through the writer.
                    // The committed generation 2 journal now authenticates different bytes.
                    service = FlatService();
                    break;
                case "pending":
                    var pending = FreshInstallSuccess();
                    AddOrdinaryPair(pending, appendActive: false);
                    journalIo.Bytes = pending.SelectMany(static frame => frame).ToArray();
                    break;
                case "torn":
                    var frames = FreshInstallSuccess();
                    AddOrdinaryPair(frames);
                    journalIo.Bytes = frames.SelectMany(static frame => frame).ToArray()[..^1];
                    break;
                case "legacy-v1":
                    journalIo.Bytes = PolicyGenerationJournalCodec.Encode(new PolicyGenerationJournalRecord(
                        1, 1, ZeroHash, PolicyGenerationRecordType.Active, Guid.NewGuid(), InitialPayload));
                    break;
                case "missing-service": service = null; break;
                case "missing-helper": helper = null; break;
                case "invalid-service": service = [(byte)'{']; break;
                case "invalid-helper": helper = [(byte)'{']; break;
                default: throw new ArgumentOutOfRangeException(nameof(state));
            }
        }

        internal void CommitSyntheticChange()
        {
            var committed = ApplyCoordinator();
            Assert.Equal(PolicyGenerationApplyStatus.Applied, committed.Status);
            Assert.Equal(2UL, committed.EffectiveGeneration);
            ProjectionWrites.Clear();
            journalIo.ResetAppendCalls();
        }

        internal void AssertPresentedGeneration(string state)
        {
            switch (state)
            {
                case "missing": Assert.Throws<FileNotFoundException>(() => Store.Read()); break;
                case "invalid":
                case "torn": Assert.Throws<InvalidDataException>(() => Store.Read()); break;
                case "legacy-v1":
                    var legacy = Store.Read();
                    Assert.Equal(1, legacy.FormatVersion);
                    Assert.True(legacy.LegacyV1ReadOnly);
                    Assert.Null(legacy.Version2Chain);
                    Assert.Equal(1UL, Assert.Single(legacy.LegacyV1Chain!.Records).Generation);
                    break;
                case "stale":
                    var active = Assert.IsType<PolicyGenerationJournalV2Chain>(Store.Read().Version2Chain);
                    Assert.Equal(2UL, active.EffectivePolicyGeneration);
                    Assert.NotNull(active.ActivePolicy);
                    Assert.False(active.RecoveryRequired);
                    break;
                case "pending":
                    var pending = Assert.IsType<PolicyGenerationJournalV2Chain>(Store.Read().Version2Chain);
                    Assert.Equal(1UL, pending.EffectivePolicyGeneration);
                    Assert.Equal(2UL, pending.PolicyGenerationHighWater);
                    Assert.NotNull(pending.PendingRecord);
                    Assert.Null(pending.ActivePolicy);
                    Assert.True(pending.RecoveryRequired);
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(state));
            }
        }

        internal SyntheticPolicyBytes Capture() => new(journalIo.Bytes?.ToArray(), service?.ToArray(), helper?.ToArray());

        internal void AssertUnchanged(SyntheticPolicyBytes before)
        {
            Assert.Equal(0, JournalAppendCalls);
            Assert.Empty(ProjectionWrites);
            var after = Capture();
            Assert.Equal(before.Journal, after.Journal);
            Assert.Equal(before.Service, after.Service);
            Assert.Equal(before.Helper, after.Helper);
        }

        internal PolicyGenerationApplyResult ApplyCoordinator()
        {
            var coordinator = new PolicyGenerationApplyCoordinator(Store, ReadProjection,
                (kind, bytes) =>
                {
                    ProjectionWrites.Add(kind);
                    if (kind == InstallerProjectionKind.Service) service = bytes.ToArray();
                    else helper = bytes.ToArray();
                }, CreateTestTransactionLock());
            return coordinator.Apply(OperatingMode.Shadow, true, false, "S-1-5-18");
        }

        internal ConfigurationWorkflow CreateWorkflow() => new(
            _ => true,
            () => new SyntheticWorkflowLease(),
            (acceptedStop, confirmedStop) =>
            {
                LifecycleCalls.Add("stop-service");
                acceptedStop("HostAgent"); confirmedStop("HostAgent");
                LifecycleCalls.Add("stop-helper");
                acceptedStop("HostAgent.Helper"); confirmedStop("HostAgent.Helper");
            },
            _ =>
            {
                ApplyCalls++;
                var result = ApplyCoordinator();
                // The only intended invocation is the positive control. A negative case entering apply
                // fails the independent call-count and lifecycle assertions regardless of this mapping.
                Assert.Equal(PolicyGenerationApplyStatus.Applied, result.Status);
                return new(OperatorConfigurationApplyStatus.Applied, result.Reason, result.EffectiveGeneration);
            },
            ReadVerifiedGeneration,
            () => { LifecycleCalls.Add("start-helper"); LifecycleCalls.Add("start-service"); },
            () => "synthetic:both-serving",
            () =>
            {
                LifecycleCalls.Add("capture");
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "HostAgent", "HostAgent.Helper" };
            },
            _ => LifecycleCalls.Add("restore"),
            () => LifecycleCalls.Add("retry-start"));

        private ulong? ReadVerifiedGeneration()
        {
            var gate = new PolicyGenerationHelperDispatchGate(directory.Path, directory.ServiceSid, Store,
                () => TargetIdentity, () => ReadProjection(InstallerProjectionKind.Service),
                () => ReadProjection(InstallerProjectionKind.Helper), () => false);
            var result = gate.Acquire();
            GateResults.Add(result);
            using (result.Lease)
                return result.Status == HelperPolicyGenerationGateStatus.Authorized
                    ? result.Lease?.Snapshot.EffectiveGeneration : null;
        }

        private byte[] ReadProjection(InstallerProjectionKind kind) =>
            ((kind == InstallerProjectionKind.Service ? service : helper) ?? throw new FileNotFoundException()).ToArray();

        public void Dispose() => directory.Dispose();
    }

    private sealed record SyntheticPolicyBytes(byte[]? Journal, byte[]? Service, byte[]? Helper);
    private sealed class SyntheticWorkflowLease : IDisposable { public void Dispose() { } }

    private sealed class SyntheticJournalIo : IPolicyGenerationJournalV2FileStoreIo
    {
        internal byte[]? Bytes { get; set; }
        internal int AppendCalls { get; private set; }
        internal void ResetAppendCalls() => AppendCalls = 0;
        public byte[] ReadAllBytes(string path) => (Bytes ?? throw new FileNotFoundException()).ToArray();
        public void AppendAndFlush(string path, byte[] frame)
        {
            AppendCalls++;
            Bytes = (Bytes ?? throw new FileNotFoundException()).Concat(frame).ToArray();
        }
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
