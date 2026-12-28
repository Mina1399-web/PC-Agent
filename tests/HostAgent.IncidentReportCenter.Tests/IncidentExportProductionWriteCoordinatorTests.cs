using System.Collections.Immutable;
using System.Security.AccessControl;
using System.Security.Principal;
using HostAgent.IncidentReportCenter;
using Xunit;

namespace HostAgent.IncidentReportCenter.Tests;

public sealed class IncidentExportProductionWriteCoordinatorTests
{
    private const string DirectoryPath = @"C:\HostAgentTest\Directory";
    private const string LeafName = "incident-synthetic.json";

    [Fact]
    public void Exact_payload_is_dispatched_once_and_verified_without_retry()
    {
        var f = new Fixture();
        var result = f.Write();
        Assert.True(result.IsSuccess);
        var receipt = Assert.IsType<IncidentExportVerifiedLocalWriteReceipt>(result.Receipt);
        Assert.Equal(f.Payload.PayloadSha256, receipt.ContentSha256);
        Assert.Equal(f.Payload.Utf8Bytes.Length, receipt.ContentByteLength);
        Assert.Equal(f.Payload.Utf8Bytes.ToArray(), f.Backend.File.Bytes.ToArray());
        Assert.Equal(1, f.Backend.CreateCalls);
        Assert.Equal(1, f.Backend.File.WriteCalls);
        Assert.Equal(1, f.Backend.File.ReadCalls);
        Assert.Equal(IncidentExportWriteReason.PayloadAlreadyConsumed, f.Write().Reason);
        Assert.Equal(1, f.Backend.CreateCalls);
    }

    [Fact]
    public void Null_mismatched_forged_and_foreign_requests_are_denied_before_pin()
    {
        var f = new Fixture();
        Assert.Equal(IncidentExportWriteReason.MalformedRequest, f.Writer.Write(null, f.Ticket).Reason);
        Assert.Equal(IncidentExportWriteReason.DestinationMismatch,
            f.Writer.Write(Approve(f.Clock, IncidentExportTestData.DestinationA), f.Ticket).Reason);
        var other = new IncidentExportProductionWriteCoordinator(
            new IncidentExportLocalDestinationResolver(f.Source, f.Clock.Read), f.Backend, f.Clock.Read);
        Assert.Equal(IncidentExportWriteReason.DestinationMismatch, other.Write(f.Payload, f.Ticket).Reason);
        var copied = new IncidentExportLocalDestinationTicket(f.Ticket.IssuerId, f.Ticket.CanonicalDirectoryPath,
            f.Ticket.FileName, f.Ticket.DirectoryVolumeSerialNumber, f.Ticket.DirectoryFileId,
            f.Ticket.ObservedAtUtc, f.Ticket.DestinationIdentity, f.Ticket.IssuedAtUtc, f.Ticket.ExpiresAtUtc);
        Assert.Equal(IncidentExportWriteReason.DestinationMismatch, f.Writer.Write(f.Payload, copied).Reason);
        Assert.Equal(0, f.Backend.PinCalls);
        Assert.True(f.Write().IsSuccess); // Invalid attempts do not consume the valid approval.
    }

    [Fact]
    public void Changed_evidence_and_untrusted_native_directory_are_rejected_without_create()
    {
        var f = new Fixture();
        f.Source.Changed = true;
        Assert.Equal(IncidentExportWriteReason.DestinationMismatch, f.Write().Reason);
        Assert.Equal(0, f.Backend.PinCalls);
        f.Source.Changed = false;
        f.Backend.DirectoryValid = false;
        Assert.Equal(IncidentExportWriteReason.DestinationMismatch, f.Write().Reason);
        Assert.Equal(0, f.Backend.CreateCalls);
    }

    [Fact]
    public void Stale_evidence_preceding_read_start_cannot_revalidate_ticket()
    {
        var f = new Fixture();
        f.Clock.UtcNow += TimeSpan.FromSeconds(1);
        f.Source.ObservedAt = f.Ticket.ObservedAtUtc;
        Assert.Equal(IncidentExportWriteReason.DestinationMismatch, f.Write().Reason);
        Assert.Equal(0, f.Backend.PinCalls);
    }

    [Fact]
    public void Ticket_expiry_while_revalidating_is_denied_before_pin()
    {
        var f = new Fixture(ticketLifetime: TimeSpan.FromSeconds(2));
        f.Source.DuringRead = () => f.Clock.UtcNow = f.Ticket.ExpiresAtUtc;
        Assert.Equal(IncidentExportWriteStatus.Rejected, f.Write().Status);
        Assert.Equal(0, f.Backend.PinCalls);
    }

    [Fact]
    public void Expiry_and_cancellation_immediately_before_create_do_not_mutate()
    {
        var f = new Fixture(ticketLifetime: TimeSpan.FromSeconds(2));
        f.Backend.BeforeCreate = () => f.Clock.UtcNow = f.Ticket.ExpiresAtUtc;
        Assert.Equal(IncidentExportWriteReason.Expired, f.Write().Reason);
        Assert.Equal(0, f.Backend.CreateCalls);
        var g = new Fixture();
        using var cts = new CancellationTokenSource();
        g.Backend.BeforeCreate = cts.Cancel;
        Assert.Equal(IncidentExportWriteStatus.CanceledBeforeWrite, g.Write(cts.Token).Status);
        Assert.Equal(0, g.Backend.CreateCalls);
        Assert.Equal(0, g.Backend.File.WriteCalls);
    }

    [Fact]
    public void Cancellation_before_pin_does_not_consume_valid_approval()
    {
        var f = new Fixture();
        Assert.Equal(IncidentExportWriteStatus.CanceledBeforeWrite, f.Write(new CancellationToken(true)).Status);
        Assert.Equal(0, f.Backend.PinCalls);
        Assert.True(f.Write().IsSuccess);
    }

    [Fact]
    public void Collision_is_rejected_without_write_or_retry()
    {
        var f = new Fixture();
        f.Backend.CreateStatus = IncidentLocalCreateStatus.AlreadyExists;
        var outcome = f.Write();
        Assert.Equal(IncidentExportWriteStatus.Rejected, outcome.Status);
        Assert.Equal(IncidentExportWriteReason.WriteNotExclusive, outcome.Reason);
        Assert.Equal(0, f.Backend.File.WriteCalls);
        Assert.Equal(IncidentExportWriteReason.PayloadAlreadyConsumed, f.Write().Reason);
        Assert.Equal(1, f.Backend.CreateCalls);
    }

    [Fact]
    public void Uncertain_create_or_untrusted_file_never_writes_bytes()
    {
        var f = new Fixture();
        f.Backend.CreateStatus = IncidentLocalCreateStatus.Uncertain;
        Assert.True(f.Write().UnderlyingOutcomeUnknown);
        Assert.Equal(0, f.Backend.File.WriteCalls);
        var g = new Fixture();
        g.Backend.File.Valid = false;
        Assert.True(g.Write().UnderlyingOutcomeUnknown);
        Assert.Equal(0, g.Backend.File.WriteCalls);
    }

    [Fact]
    public void Clock_rollback_or_expiry_after_create_is_uncertain_and_no_bytes_are_written()
    {
        var f = new Fixture();
        f.Backend.AfterCreate = () => f.Clock.UtcNow -= TimeSpan.FromSeconds(1);
        var rolledBack = f.Write();
        Assert.True(rolledBack.UnderlyingOutcomeUnknown);
        Assert.Equal(IncidentExportWriteReason.ClockInvalid, rolledBack.Reason);
        Assert.Equal(0, f.Backend.File.WriteCalls);
        var g = new Fixture(ticketLifetime: TimeSpan.FromSeconds(2));
        g.Backend.File.BeforeWrite = () => g.Clock.UtcNow = g.Ticket.ExpiresAtUtc;
        var expired = g.Write();
        Assert.True(expired.UnderlyingOutcomeUnknown);
        Assert.Equal(IncidentExportWriteReason.ExpiredBeforeVerification, expired.Reason);
        Assert.Equal(0, g.Backend.File.WriteCalls);
    }

    [Fact]
    public void Partial_write_readback_mismatch_and_post_write_cancel_are_uncertain()
    {
        var f = new Fixture();
        f.Backend.File.WriteSucceeds = false;
        Assert.True(f.Write().UnderlyingOutcomeUnknown);
        Assert.Equal(0, f.Backend.File.ReadCalls);
        var g = new Fixture();
        g.Backend.File.ReadSucceeds = false;
        var mismatch = g.Write();
        Assert.True(mismatch.UnderlyingOutcomeUnknown);
        Assert.Equal(IncidentExportWriteReason.ReadbackMismatch, mismatch.Reason);
        var h = new Fixture();
        using var cts = new CancellationTokenSource();
        h.Backend.File.AfterWrite = cts.Cancel;
        var canceled = h.Write(cts.Token);
        Assert.True(canceled.UnderlyingOutcomeUnknown);
        Assert.Equal(IncidentExportWriteReason.WriteCanceled, canceled.Reason);
        Assert.Equal(0, h.Backend.File.ReadCalls);
    }

    [Fact]
    public async Task Approval_reservation_is_shared_with_fake_only_writer_in_both_directions()
    {
        var f = new Fixture();
        Assert.True(f.Write().IsSuccess);
        var fake = new FailIfCalledFake();
        var fakeWriter = new IncidentExportWriteCoordinator(fake, new FailIfCalledFake(), f.Clock.Read);
        Assert.Equal(IncidentExportWriteReason.PayloadAlreadyConsumed,
            (await fakeWriter.WriteAsync(f.Payload, f.Ticket.DestinationIdentity)).Reason);
        Assert.Equal(0, fake.Calls);
        var g = new Fixture();
        var attempted = await fakeWriter.WriteAsync(g.Payload, g.Ticket.DestinationIdentity);
        Assert.True(attempted.UnderlyingOutcomeUnknown);
        Assert.Equal(IncidentExportWriteReason.PayloadAlreadyConsumed, g.Write().Reason);
        Assert.Equal(0, g.Backend.CreateCalls);
    }

    [Fact]
    public async Task Async_deadline_returns_uncertain_while_native_create_is_in_flight_and_worker_never_writes_late_bytes()
    {
        var f = new Fixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        f.Backend.AfterCreate = () => { entered.TrySetResult(); release.Wait(TimeSpan.FromSeconds(10)); };
        f.Backend.File.OnDispose = () => disposed.TrySetResult();
        var writer = new IncidentExportProductionWriteCoordinator(f.Resolver, f.Backend, f.Clock.Read, TimeSpan.FromSeconds(2));
        try
        {
            var operation = writer.WriteAsync(f.Payload, f.Ticket);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(8));
            var timeout = await operation.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(IncidentExportWriteReason.WriteTimedOut, timeout.Reason);
            Assert.True(timeout.UnderlyingOutcomeUnknown);
            Assert.Equal(IncidentExportWriteReason.WriteInFlight, f.Write().Reason);
            var second = new Fixture();
            Assert.True(IncidentExportProductionWriteCoordinator.IsWriteInFlight);
            var busy = await second.Writer.WriteAsync(second.Payload, second.Ticket);
            Assert.Equal(IncidentExportWriteReason.WriteInFlight, busy.Reason);
            Assert.Equal(0, second.Backend.PinCalls);
            Assert.Equal(0, second.Backend.CreateCalls);
        }
        finally { release.Set(); }
        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.True(SpinWait.SpinUntil(() => !IncidentExportProductionWriteCoordinator.IsWriteInFlight, TimeSpan.FromSeconds(8)));
        Assert.Equal(IncidentExportWriteReason.PayloadAlreadyConsumed, f.Write().Reason);
        var fresh = new Fixture();
        Assert.True((await fresh.Writer.WriteAsync(fresh.Payload, fresh.Ticket)).IsSuccess);
        Assert.Equal(1, fresh.Backend.CreateCalls);
        Assert.Equal(1, f.Backend.CreateCalls);
        Assert.Equal(0, f.Backend.File.WriteCalls);
        Assert.Equal(0, f.Backend.File.ReadCalls);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Authoritative_epoch_invalidation_at_exact_native_gates_prevents_create_or_bytes(bool afterCreate)
    {
        var f = new Fixture();
        long epoch = 1;
        bool AuthorityCurrent() => Interlocked.Read(ref epoch) == 1;
        void DisconnectAndReconnect() => Interlocked.Add(ref epoch, 2);
        if (afterCreate) f.Backend.File.BeforeWrite = DisconnectAndReconnect;
        else f.Backend.BeforeCreate = DisconnectAndReconnect;
        var result = await f.Writer.WriteAsync(f.Payload, f.Ticket, contextCurrent: AuthorityCurrent);
        Assert.False(result.IsSuccess);
        Assert.Equal(afterCreate ? IncidentExportWriteStatus.Uncertain : IncidentExportWriteStatus.CanceledBeforeWrite, result.Status);
        Assert.Equal(afterCreate, result.UnderlyingOutcomeUnknown);
        Assert.Equal(afterCreate ? 1 : 0, f.Backend.CreateCalls);
        Assert.Equal(0, f.Backend.File.WriteCalls);
        Assert.Equal(0, f.Backend.File.ReadCalls);
    }

    [Fact]
    public void Windows_private_test_owned_fixture_creates_only_exact_new_leaf_and_reads_back()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(Path.GetTempPath(), "HostAgent.IncidentExportWriter." + Guid.NewGuid().ToString("N"));
        var info = Directory.CreateDirectory(directory);
        var leaf = Path.Combine(directory, LeafName);
        try
        {
            using var user = WindowsIdentity.GetCurrent();
            var security = new DirectorySecurity();
            security.SetOwner(user.User!);
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            info.SetAccessControl(security);
            var resolver = new IncidentExportLocalDestinationResolver();
            var resolution = resolver.Resolve(directory, LeafName);
            Assert.True(resolution.IsResolved, resolution.DenialReason.ToString());
            var ticket = Assert.IsType<IncidentExportLocalDestinationTicket>(resolution.Ticket);
            var clock = new TestClock(DateTimeOffset.UtcNow);
            var payload = Approve(clock, ticket.DestinationIdentity);
            var writer = new IncidentExportProductionWriteCoordinator(resolver);
            var result = writer.Write(payload, ticket);
            Assert.True(result.IsSuccess, result.Reason.ToString());
            Assert.Equal(payload.Utf8Bytes.ToArray(), File.ReadAllBytes(leaf));
            Assert.Equal(IncidentExportWriteStatus.Rejected, writer.Write(payload, ticket).Status);
            Assert.Equal(payload.Utf8Bytes.ToArray(), File.ReadAllBytes(leaf));
            var read = new FileInfo(leaf).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            Assert.True(read.AreAccessRulesProtected);
            Assert.Equal(user.User, read.GetOwner(typeof(SecurityIdentifier)));
        }
        finally
        {
            if (File.Exists(leaf)) File.Delete(leaf);
            Directory.Delete(directory, recursive: false);
        }
    }

    private static IncidentExportApprovedPayload Approve(TestClock clock, IncidentExportDestinationIdentity destination)
    {
        var consent = new IncidentExportConsentCoordinator(clock.Read);
        var preparation = consent.Prepare(IncidentExportTestData.CreateSource(), ReportLanguage.English, destination);
        var grant = consent.GrantConsent(preparation, destination);
        return Assert.IsType<IncidentExportApprovedPayload>(consent.Confirm(preparation, grant, destination).Payload);
    }

    private sealed class Fixture
    {
        internal readonly TestClock Clock = new(IncidentExportTestData.Now);
        internal readonly FakeBackend Backend = new();
        internal readonly FakeEvidenceSource Source;
        internal readonly IncidentExportLocalDestinationResolver Resolver;
        internal readonly IncidentExportLocalDestinationTicket Ticket;
        internal readonly IncidentExportApprovedPayload Payload;
        internal readonly IncidentExportProductionWriteCoordinator Writer;
        internal Fixture(TimeSpan? ticketLifetime = null)
        {
            Source = new(Clock);
            Resolver = new(Source, Clock.Read);
            Ticket = Assert.IsType<IncidentExportLocalDestinationTicket>(Resolver.Resolve(DirectoryPath, LeafName, ticketLifetime).Ticket);
            Payload = Approve(Clock, Ticket.DestinationIdentity);
            Writer = new(Resolver, Backend, Clock.Read);
        }
        internal IncidentExportProductionWriteResult Write(CancellationToken token = default) => Writer.Write(Payload, Ticket, token);
    }

    private sealed class FakeEvidenceSource(TestClock clock) : IIncidentExportLocalDestinationEvidenceSource
    {
        internal bool Changed;
        internal DateTimeOffset? ObservedAt;
        internal Action? DuringRead;
        public IncidentExportLocalDestinationEvidence? ReadEvidence(string canonicalDirectoryPath, string fileName)
        {
            var observedAt = ObservedAt ?? clock.UtcNow;
            DuringRead?.Invoke();
            return new(canonicalDirectoryPath, fileName, true, true, false, false, true, true, false,
                0x11223344, Changed ? 9UL : 8UL, observedAt, true);
        }
    }
    private sealed class FakeBackend : IIncidentLocalWriteBackend, IIncidentPinnedDirectory
    {
        internal readonly FakeFile File = new();
        internal int PinCalls, CreateCalls;
        internal bool DirectoryValid = true;
        internal Action? BeforeCreate, AfterCreate;
        internal IncidentLocalCreateStatus CreateStatus = IncidentLocalCreateStatus.CreatedNew;
        public IIncidentPinnedDirectory Pin(IncidentExportLocalDestinationTicket ticket) { PinCalls++; return this; }
        public bool Validate() => DirectoryValid;
        public IncidentLocalCreateStatus CreateNew(Func<bool> mayDispatch, out IIncidentPinnedFile? file)
        {
            file = null;
            BeforeCreate?.Invoke();
            if (!mayDispatch()) return IncidentLocalCreateStatus.NotDispatched;
            CreateCalls++;
            AfterCreate?.Invoke();
            if (CreateStatus == IncidentLocalCreateStatus.CreatedNew) file = File;
            return CreateStatus;
        }
        public void Dispose() { }
    }
    private sealed class FakeFile : IIncidentPinnedFile
    {
        internal int WriteCalls, ReadCalls;
        internal bool Valid = true, WriteSucceeds = true, ReadSucceeds = true;
        internal Action? BeforeWrite, AfterWrite, OnDispose;
        internal ImmutableArray<byte> Bytes = [];
        public bool Validate(bool empty) => Valid && (!empty || Bytes.IsEmpty);
        public bool WriteAndFlush(ImmutableArray<byte> bytes, Func<bool> mayWrite)
        {
            BeforeWrite?.Invoke();
            if (!mayWrite()) return false;
            WriteCalls++;
            Bytes = WriteSucceeds ? bytes : bytes.Take(1).ToImmutableArray();
            AfterWrite?.Invoke();
            return WriteSucceeds;
        }
        public bool ReadBack(ImmutableArray<byte> expectedBytes)
        { ReadCalls++; return ReadSucceeds && Bytes.SequenceEqual(expectedBytes); }
        public void Dispose() => OnDispose?.Invoke();
    }
    private sealed class FailIfCalledFake : IIncidentExportFakeDestinationAdapter
    {
        internal int Calls;
        public Task<IncidentExportFakeWriteReceipt?> CreateNewAsync(IncidentExportFakeWriteRequest request, CancellationToken cancellationToken)
        { Calls++; throw new IOException(); }
        public Task<IncidentExportFakeReadback?> ReadbackAsync(IncidentExportFakeReadbackRequest request, CancellationToken cancellationToken)
        { Calls++; throw new IOException(); }
    }
}