using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using HostAgent.IncidentReportCenter;
using Xunit;

namespace HostAgent.IncidentReportCenter.Tests;

public sealed class IncidentExportWriteCoordinatorTests
{
    [Fact]
    public async Task Exact_fake_write_and_independent_readback_are_consumed_once()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var payload = Approve(clock);
        var writer = new FakeWriteAdapter(clock, createdNew: true);
        var reader = new FakeReadbackAdapter(writer, clock);
        var coordinator = new IncidentExportWriteCoordinator(writer, reader, clock.Read);

        var first = await coordinator.WriteAsync(payload, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportWriteStatus.Succeeded, first.Status);
        Assert.Equal(IncidentExportWriteReason.None, first.Reason);
        Assert.True(first.IsSuccess);
        Assert.False(first.UnderlyingOutcomeUnknown);
        var receipt = Assert.IsType<IncidentExportVerifiedFakeWriteReceipt>(first.Receipt);
        Assert.Equal(payload.PreparationId, receipt.PreparationId);
        Assert.Equal(payload.PayloadSha256, receipt.ContentSha256);
        Assert.Equal(payload.Utf8Bytes.Length, receipt.ContentByteLength);
        Assert.Single(writer.Requests);
        Assert.Single(reader.Requests);

        var replay = await coordinator.WriteAsync(payload, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportWriteStatus.Rejected, replay.Status);
        Assert.Equal(IncidentExportWriteReason.PayloadAlreadyConsumed, replay.Reason);
        Assert.Null(replay.Receipt);
        Assert.Single(writer.Requests);
        Assert.Single(reader.Requests);
    }

    [Fact]
    public async Task Stale_foreign_tampered_and_expired_destination_payloads_are_rejected_without_dispatch()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var payload = Approve(clock);
        var writer = new FakeWriteAdapter(clock, createdNew: true);
        var reader = new FakeReadbackAdapter(writer, clock);
        var coordinator = new IncidentExportWriteCoordinator(writer, reader, clock.Read);

        var stale = await coordinator.WriteAsync(payload, IncidentExportTestData.DestinationB);
        Assert.Equal(IncidentExportWriteStatus.Rejected, stale.Status);
        Assert.Equal(IncidentExportWriteReason.DestinationMismatch, stale.Reason);
        Assert.Empty(writer.Requests);

        var staleDigest = new IncidentExportApprovedPayload(
            PayloadPreparation(payload, destinationDigest: DestB()),
            payload.Utf8Bytes,
            payload.ApprovedAtUtc);
        var foreign = await coordinator.WriteAsync(staleDigest, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportWriteStatus.Rejected, foreign.Status);
        Assert.Equal(IncidentExportWriteReason.DestinationMismatch, foreign.Reason);

        var malformed = new IncidentExportApprovedPayload(
            PayloadPreparation(payload, preparationId: string.Empty),
            payload.Utf8Bytes,
            payload.ApprovedAtUtc);
        var missing = await coordinator.WriteAsync(malformed, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportWriteStatus.Rejected, missing.Status);
        Assert.Equal(IncidentExportWriteReason.MalformedApprovedPayload, missing.Reason);

        var tampered = new IncidentExportApprovedPayload(
            PayloadPreparation(payload),
            ImmutableArray.CreateRange(payload.Utf8Bytes.ToArray().Select((value, index) => index == 0 ? (byte)(value ^ 0xFF) : value)),
            payload.ApprovedAtUtc);
        var mismatch = await coordinator.WriteAsync(tampered, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportWriteStatus.Rejected, mismatch.Status);
        Assert.Equal(IncidentExportWriteReason.MalformedApprovedPayload, mismatch.Reason);

        var forged = new IncidentExportApprovedPayload(PayloadPreparation(payload), payload.Utf8Bytes, payload.ApprovedAtUtc);
        Assert.Equal(IncidentExportWriteReason.MalformedApprovedPayload, (await coordinator.WriteAsync(forged, IncidentExportTestData.DestinationA)).Reason);
        clock.UtcNow = payload.ExpiresAtUtc;
        var expired = await coordinator.WriteAsync(payload, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportWriteStatus.Rejected, expired.Status);
        Assert.Equal(IncidentExportWriteReason.Expired, expired.Reason);
        Assert.Empty(writer.Requests);
    }

    [Fact]
    public async Task Concurrent_delivery_consumes_one_reservation_and_dispatches_once()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var payload = Approve(clock);
        var writer = new FakeWriteAdapter(clock, createdNew: true);
        var reader = new FakeReadbackAdapter(writer, clock);
        var coordinator = new IncidentExportWriteCoordinator(writer, reader, clock.Read);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            return await coordinator.WriteAsync(payload, IncidentExportTestData.DestinationA);
        })).ToArray();

        start.SetResult();
        var results = await Task.WhenAll(tasks);

        Assert.Single(results, result => result.Status == IncidentExportWriteStatus.Succeeded);
        Assert.Equal(15, results.Count(result => result.Reason == IncidentExportWriteReason.PayloadAlreadyConsumed));
        Assert.Single(writer.Requests);
        Assert.Single(reader.Requests);
    }

    [Fact]
    public async Task Alternative_coordinator_instances_cannot_reuse_consumed_payload()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var payload = Approve(clock);
        var firstWriter = new FakeWriteAdapter(clock, createdNew: true);
        var firstReader = new FakeReadbackAdapter(firstWriter, clock);
        var first = new IncidentExportWriteCoordinator(firstWriter, firstReader, clock.Read);
        var secondWriter = new FakeWriteAdapter(clock, createdNew: true);
        var secondReader = new FakeReadbackAdapter(secondWriter, clock);
        var second = new IncidentExportWriteCoordinator(secondWriter, secondReader, clock.Read);

        var approved = await first.WriteAsync(payload, IncidentExportTestData.DestinationA);
        var replay = await second.WriteAsync(payload, IncidentExportTestData.DestinationA);

        Assert.Equal(IncidentExportWriteStatus.Succeeded, approved.Status);
        Assert.Equal(IncidentExportWriteStatus.Rejected, replay.Status);
        Assert.Equal(IncidentExportWriteReason.PayloadAlreadyConsumed, replay.Reason);
        Assert.Empty(secondWriter.Requests);
        Assert.Empty(secondReader.Requests);
    }

    [Fact]
    public async Task Missing_mismatched_or_nonexclusive_write_receipt_is_uncertain_and_not_retried()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var payload = Approve(clock);
        var writer = new FakeWriteAdapter(clock, createdNew:false, receiptOverride: request => null);
        var reader = new FakeReadbackAdapter(writer, clock);
        var coordinator = new IncidentExportWriteCoordinator(writer, reader, clock.Read);

        var result = await coordinator.WriteAsync(payload, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportWriteStatus.Uncertain, result.Status);
        Assert.Equal(IncidentExportWriteReason.WriteReceiptMissing, result.Reason);
        Assert.True(result.UnderlyingOutcomeUnknown);
        Assert.Single(writer.Requests);
        Assert.Empty(reader.Requests);

        var replay = await coordinator.WriteAsync(payload, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportWriteReason.PayloadAlreadyConsumed, replay.Reason);
        Assert.Single(writer.Requests);

        var secondPayload = Approve(clock, sourceOffset: 1);
        var nonExclusiveWriter = new FakeWriteAdapter(clock, createdNew:false);
        var nonExclusiveReader = new FakeReadbackAdapter(nonExclusiveWriter, clock);
        var secondCoordinator = new IncidentExportWriteCoordinator(nonExclusiveWriter, nonExclusiveReader, clock.Read);
        var nonExclusive = await secondCoordinator.WriteAsync(secondPayload, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportWriteStatus.Uncertain, nonExclusive.Status);
        Assert.Equal(IncidentExportWriteReason.WriteNotExclusive, nonExclusive.Reason);
        Assert.Empty(nonExclusiveReader.Requests);

        var thirdPayload = Approve(clock, sourceOffset: 2);
        var mismatchWriter = new FakeWriteAdapter(
            clock, createdNew:true,
            receiptOverride: request => new IncidentExportFakeWriteReceipt(
                request.ReservationId, request.PreparationId, request.DestinationDigest,
                request.ContentDigest, request.ContentByteLength + 1, true, clock.UtcNow));
        var mismatchReader = new FakeReadbackAdapter(mismatchWriter, clock);
        var thirdCoordinator = new IncidentExportWriteCoordinator(mismatchWriter, mismatchReader, clock.Read);
        var mismatch = await thirdCoordinator.WriteAsync(thirdPayload, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportWriteStatus.Uncertain, mismatch.Status);
        Assert.Equal(IncidentExportWriteReason.WriteReceiptMismatch, mismatch.Reason);
        Assert.Empty(mismatchReader.Requests);
    }

    [Fact]
    public async Task Readback_missing_malformed_or_mismatched_is_uncertain()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var payload = Approve(clock);
        var writer = new FakeWriteAdapter(clock, createdNew: true);
        var reader = new FakeReadbackAdapter(
            writer, clock,
            readbackOverride: request => new IncidentExportFakeReadback(
                request.ReservationId, request.PreparationId, request.DestinationDigest,
                request.ContentDigest, request.ContentByteLength,
                ImmutableArray.CreateRange(payload.Utf8Bytes.ToArray().Select((value, index) => index == 0 ? (byte)(value ^ 0xFF) : value)),
                clock.UtcNow));
        var coordinator = new IncidentExportWriteCoordinator(writer, reader, clock.Read);

        var result = await coordinator.WriteAsync(payload, IncidentExportTestData.DestinationA);

        Assert.Equal(IncidentExportWriteStatus.Uncertain, result.Status);
        Assert.Equal(IncidentExportWriteReason.ReadbackMismatch, result.Reason);
        Assert.True(result.UnderlyingOutcomeUnknown);
        Assert.Null(result.Receipt);
        Assert.Single(writer.Requests);
        Assert.Single(reader.Requests);

        var secondPayload = Approve(clock, sourceOffset: 1);
        var secondWriter = new FakeWriteAdapter(clock, createdNew: true);
        var missingReader = new FakeReadbackAdapter(secondWriter, clock, readbackOverride: _ => null);
        var secondCoordinator = new IncidentExportWriteCoordinator(secondWriter, missingReader, clock.Read);
        var missing = await secondCoordinator.WriteAsync(secondPayload, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportWriteStatus.Uncertain, missing.Status);
        Assert.Equal(IncidentExportWriteReason.ReadbackMissing, missing.Reason);
    }

    [Fact]
    public async Task Cancellation_before_write_is_clean_and_after_write_is_uncertain()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var beforePayload = Approve(clock);
        var beforeWriter = new FakeWriteAdapter(clock, createdNew: true);
        var beforeReader = new FakeReadbackAdapter(beforeWriter, clock);
        var beforeCoordinator = new IncidentExportWriteCoordinator(beforeWriter, beforeReader, clock.Read);
        using var beforeSignal = new CancellationTokenSource();
        beforeSignal.Cancel();

        var before = await beforeCoordinator.WriteAsync(beforePayload, IncidentExportTestData.DestinationA, beforeSignal.Token);
        Assert.Equal(IncidentExportWriteStatus.CanceledBeforeWrite, before.Status);
        Assert.Equal(IncidentExportWriteReason.CanceledBeforeWrite, before.Reason);
        Assert.False(before.UnderlyingOutcomeUnknown);
        Assert.Empty(beforeWriter.Requests);

        var afterPayload = Approve(clock, sourceOffset: 1);
        using var afterSignal = new CancellationTokenSource();
        var afterWriter = new FakeWriteAdapter(clock, createdNew: true, afterWrite: () => afterSignal.Cancel());
        var afterReader = new FakeReadbackAdapter(afterWriter, clock);
        var afterCoordinator = new IncidentExportWriteCoordinator(afterWriter, afterReader, clock.Read);

        var after = await afterCoordinator.WriteAsync(afterPayload, IncidentExportTestData.DestinationA, afterSignal.Token);
        Assert.Equal(IncidentExportWriteStatus.Uncertain, after.Status);
        Assert.Equal(IncidentExportWriteReason.WriteCanceled, after.Reason);
        Assert.True(after.UnderlyingOutcomeUnknown);
        Assert.True(after.AdapterStarted);
        Assert.Single(afterWriter.Requests);
        Assert.Empty(afterReader.Requests);
    }

    [Fact]
    public async Task Asynchronous_timeout_returns_uncertain_and_does_not_claim_stopped_work()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var payload = Approve(clock);
        var writer = new FakeWriteAdapter(clock, createdNew:true, delayBeforeReceipt: TimeSpan.FromSeconds(30));
        var reader = new FakeReadbackAdapter(writer, clock);
        var coordinator = new IncidentExportWriteCoordinator(
            writer, reader, clock.Read, TimeSpan.FromMilliseconds(50));

        var result = await coordinator.WriteAsync(payload, IncidentExportTestData.DestinationA);

        Assert.Equal(IncidentExportWriteStatus.Uncertain, result.Status);
        Assert.Equal(IncidentExportWriteReason.WriteTimedOut, result.Reason);
        Assert.True(result.UnderlyingOutcomeUnknown);
        Assert.True(result.AdapterStarted);
        Assert.Single(writer.Requests);
        Assert.Empty(reader.Requests);

        var replay = await coordinator.WriteAsync(payload, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportWriteReason.PayloadAlreadyConsumed, replay.Reason);
        Assert.Single(writer.Requests);
    }

    [Fact]
    public async Task Exceptional_or_nonexclusive_fake_provider_is_uncertain_without_retry()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var payload = Approve(clock);
        var writer = new FakeWriteAdapter(clock, createdNew:true, writeException: new IOException("synthetic"));
        var reader = new FakeReadbackAdapter(writer, clock);
        var coordinator = new IncidentExportWriteCoordinator(writer, reader, clock.Read);

        var result = await coordinator.WriteAsync(payload, IncidentExportTestData.DestinationA);

        Assert.Equal(IncidentExportWriteStatus.Uncertain, result.Status);
        Assert.Equal(IncidentExportWriteReason.WriteFailed, result.Reason);
        Assert.True(result.UnderlyingOutcomeUnknown);
        Assert.Null(result.Receipt);
        Assert.Single(writer.Requests);
        Assert.Empty(reader.Requests);

        var secondPayload = Approve(clock, sourceOffset: 1);
        var secondWriter = new FakeWriteAdapter(clock, createdNew:true);
        var throwingReader = new FakeReadbackAdapter(secondWriter, clock, readException: new IOException("synthetic-read"));
        var secondCoordinator = new IncidentExportWriteCoordinator(secondWriter, throwingReader, clock.Read);
        var readFailure = await secondCoordinator.WriteAsync(secondPayload, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportWriteStatus.Uncertain, readFailure.Status);
        Assert.Equal(IncidentExportWriteReason.ReadbackFailed, readFailure.Reason);
        Assert.Single(secondWriter.Requests);
        Assert.Single(throwingReader.Requests);
    }

    [Fact]
    public async Task No_extra_dispatch_after_canceled_or_malformed_evidence()
    {
        var clock = new TestClock(IncidentExportTestData.Now);
        var firstPayload = Approve(clock);
        var firstWriter = new FakeWriteAdapter(clock, createdNew: true);
        var firstReader = new FakeReadbackAdapter(firstWriter, clock);
        var coordinator = new IncidentExportWriteCoordinator(firstWriter, firstReader, clock.Read);

        var malformed = await coordinator.WriteAsync(null, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportWriteStatus.Rejected, malformed.Status);
        Assert.Equal(IncidentExportWriteReason.MalformedRequest, malformed.Reason);

        var success = await coordinator.WriteAsync(firstPayload, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportWriteStatus.Succeeded, success.Status);
        var replay = await coordinator.WriteAsync(firstPayload, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportWriteReason.PayloadAlreadyConsumed, replay.Reason);
        Assert.Single(firstWriter.Requests);
        Assert.Single(firstReader.Requests);
    }

    private static IncidentExportApprovedPayload Approve(
        TestClock clock,
        int sourceOffset = 0)
    {
        var consentCoordinator = new IncidentExportConsentCoordinator(clock.Read);
        var source = sourceOffset == 0
            ? IncidentExportTestData.CreateSource()
            : IncidentExportTestData.CreateSource() with
            {
                Evidence =
                [
                    IncidentExportTestData.CreateEvidence(
                        EvidenceKind.DiskFreeSpace, EvidenceCoverage.Complete,
                        IncidentExportTestData.Now.AddMinutes(-1), sourceOffset + 10)
                ]
            };
        var preparation = consentCoordinator.Prepare(
            source, ReportLanguage.English, IncidentExportTestData.DestinationA);
        var consent = consentCoordinator.GrantConsent(preparation, IncidentExportTestData.DestinationA);
        var result = consentCoordinator.Confirm(preparation, consent, IncidentExportTestData.DestinationA);
        Assert.Equal(IncidentExportConfirmationStatus.Approved, result.Status);
        return Assert.IsType<IncidentExportApprovedPayload>(result.Payload);
    }

    private static IncidentExportPreparation PayloadPreparation(
        IncidentExportApprovedPayload payload,
        string? preparationId = null,
        ImmutableArray<byte>? destinationDigest = null)
        => new(
            Guid.NewGuid(),
            preparationId ?? payload.PreparationId,
            payload.PayloadDigest,
            destinationDigest ?? payload.DestinationDigest,
            payload.Display,
            payload.PreparedAtUtc,
            payload.ExpiresAtUtc);

    private static ImmutableArray<byte> DestB()
        => ImmutableArray.CreateRange(SHA256.HashData(Encoding.UTF8.GetBytes(IncidentExportTestData.DestinationBToken)));

    private sealed class FakeWriteAdapter : IIncidentExportFakeDestinationAdapter
    {
        private readonly TestClock _clock;
        private readonly bool _createdNew;
        private readonly Func<IncidentExportFakeWriteRequest, IncidentExportFakeWriteReceipt?>? _receiptOverride;
        private readonly TimeSpan _delayBeforeReceipt;
        private readonly Action? _afterWrite;
        private readonly Exception? _writeException;

        internal FakeWriteAdapter(
            TestClock clock,
            bool createdNew,
            Func<IncidentExportFakeWriteRequest, IncidentExportFakeWriteReceipt?>? receiptOverride = null,
            TimeSpan delayBeforeReceipt = default,
            Action? afterWrite = null,
            Exception? writeException = null)
        {
            _clock = clock;
            _createdNew = createdNew;
            _receiptOverride = receiptOverride;
            _delayBeforeReceipt = delayBeforeReceipt;
            _afterWrite = afterWrite;
            _writeException = writeException;
        }

        internal List<IncidentExportFakeWriteRequest> Requests { get; } = [];
        internal IncidentExportFakeWriteRequest? LastRequest => Requests.Count == 0 ? null : Requests[^1];

        public Task<IncidentExportFakeReadback?> ReadbackAsync(IncidentExportFakeReadbackRequest request, CancellationToken cancellationToken) => throw new InvalidOperationException("The write adapter must not read back.");

        public async Task<IncidentExportFakeWriteReceipt?> CreateNewAsync(
            IncidentExportFakeWriteRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (_writeException is not null)
                throw _writeException;
            if (_delayBeforeReceipt > TimeSpan.Zero)
                await Task.Delay(_delayBeforeReceipt, cancellationToken);
            if (_receiptOverride is not null)
                return _receiptOverride(request);
            var receipt = new IncidentExportFakeWriteReceipt(
                request.ReservationId, request.PreparationId, request.DestinationDigest,
                request.ContentDigest, request.ContentByteLength, _createdNew, _clock.UtcNow);
            if (_afterWrite is not null)
                _afterWrite();
            return receipt;
        }
    }

    private sealed class FakeReadbackAdapter : IIncidentExportFakeDestinationAdapter
    {
        private readonly FakeWriteAdapter _writer;
        private readonly TestClock _clock;
        private readonly Func<IncidentExportFakeReadbackRequest, IncidentExportFakeReadback?>? _readbackOverride;
        private readonly Exception? _readException;

        internal FakeReadbackAdapter(
            FakeWriteAdapter writer,
            TestClock clock,
            Func<IncidentExportFakeReadbackRequest, IncidentExportFakeReadback?>? readbackOverride = null,
            Exception? readException = null)
        {
            _writer = writer;
            _clock = clock;
            _readbackOverride = readbackOverride;
            _readException = readException;
        }

        internal List<IncidentExportFakeReadbackRequest> Requests { get; } = [];

        public Task<IncidentExportFakeWriteReceipt?> CreateNewAsync(
            IncidentExportFakeWriteRequest request,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("The readback adapter must not write.");

        public Task<IncidentExportFakeReadback?> ReadbackAsync(
            IncidentExportFakeReadbackRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (_readException is not null)
                throw _readException;
            if (_readbackOverride is not null)
                return Task.FromResult(_readbackOverride(request));
            var write = _writer.LastRequest;
            if (write is null)
                return Task.FromResult<IncidentExportFakeReadback?>(null);
            return Task.FromResult<IncidentExportFakeReadback?>(new IncidentExportFakeReadback(
                request.ReservationId, request.PreparationId, request.DestinationDigest,
                request.ContentDigest, request.ContentByteLength, write.ContentBytes, _clock.UtcNow));
        }
    }
}
