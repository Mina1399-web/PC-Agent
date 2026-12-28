using System.Collections.Immutable;
using System.Security.Cryptography;

namespace HostAgent.IncidentReportCenter;

/// <summary>
/// Fake-only in-memory destination contract for deterministic tests. This is not a production writer,
/// accepts no path or raw authorization, and must not be bound directly to the OS or an external provider.
/// A real destination requires a separately reviewed trusted resolver and exclusive create-new writer binding.
/// </summary>
internal interface IIncidentExportFakeDestinationAdapter
{
    Task<IncidentExportFakeWriteReceipt?> CreateNewAsync(
        IncidentExportFakeWriteRequest request,
        CancellationToken cancellationToken);

    Task<IncidentExportFakeReadback?> ReadbackAsync(
        IncidentExportFakeReadbackRequest request,
        CancellationToken cancellationToken);
}

internal sealed class IncidentExportWriteCoordinator
{
    internal static TimeSpan DefaultOperationTimeout => TimeSpan.FromSeconds(5);
    internal static TimeSpan MaximumOperationTimeout => TimeSpan.FromMinutes(1);

    private readonly IIncidentExportFakeDestinationAdapter _writeAdapter;
    private readonly IIncidentExportFakeDestinationAdapter _readbackAdapter;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _operationTimeout;

    internal IncidentExportWriteCoordinator(
        IIncidentExportFakeDestinationAdapter writeAdapter,
        IIncidentExportFakeDestinationAdapter readbackAdapter,
        Func<DateTimeOffset>? utcNow = null,
        TimeSpan? operationTimeout = null)
    {
        _writeAdapter = writeAdapter ?? throw new ArgumentNullException(nameof(writeAdapter));
        _readbackAdapter = readbackAdapter ?? throw new ArgumentNullException(nameof(readbackAdapter));
        if (ReferenceEquals(writeAdapter, readbackAdapter))
            throw new ArgumentException("The fake write and readback adapters must be independent.", nameof(readbackAdapter));
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
        _operationTimeout = operationTimeout ?? DefaultOperationTimeout;
        if (_operationTimeout <= TimeSpan.Zero || _operationTimeout > MaximumOperationTimeout)
            throw new ArgumentOutOfRangeException(nameof(operationTimeout));
    }

    internal async Task<IncidentExportWriteResult> WriteAsync(
        IncidentExportApprovedPayload? payload,
        IncidentExportDestinationIdentity? destinationIdentity,
        CancellationToken cancellationToken = default(CancellationToken))
    {
        if (payload is null || destinationIdentity is null)
            return IncidentExportWriteResult.Rejected(IncidentExportWriteReason.MalformedRequest);

        if (!TryValidateApprovedPayload(
                payload, destinationIdentity, UtcNow(), out var contentBytes, out var contentDigest, out var reason))
            return IncidentExportWriteResult.Rejected(reason);

        if (cancellationToken.IsCancellationRequested)
            return IncidentExportWriteResult.CanceledBeforeWrite();

        using var timeout = new CancellationTokenSource(_operationTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        if (!IncidentExportConsentCoordinator.IsIssuedPayload(payload))
            return IncidentExportWriteResult.Rejected(IncidentExportWriteReason.MalformedApprovedPayload);

        if (!IncidentExportApprovedPayloadReservation.TryReserve(payload))
            return IncidentExportWriteResult.Rejected(IncidentExportWriteReason.PayloadAlreadyConsumed);

        var writeRequest = new IncidentExportFakeWriteRequest(
            Guid.NewGuid(), payload.PreparationId, payload.DestinationDigest, contentDigest,
            contentBytes.Length, contentBytes, payload.ExpiresAtUtc);

        IncidentExportFakeWriteReceipt? writeReceipt;
        Task<IncidentExportFakeWriteReceipt?>? writeTask = null;
        try
        {
            writeTask = _writeAdapter.CreateNewAsync(writeRequest, linked.Token);
            writeReceipt = await writeTask.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (writeTask is { IsCompletedSuccessfully: true })
                writeReceipt = await writeTask.ConfigureAwait(false);
            else
                return IncidentExportWriteResult.Uncertain(IncidentExportWriteReason.WriteCanceled);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            if (writeTask is { IsCompletedSuccessfully: true })
                writeReceipt = await writeTask.ConfigureAwait(false);
            else
                return IncidentExportWriteResult.Uncertain(IncidentExportWriteReason.WriteTimedOut);
        }
        catch (OperationCanceledException)
        {
            if (writeTask is { IsCompletedSuccessfully: true })
                writeReceipt = await writeTask.ConfigureAwait(false);
            else
                return IncidentExportWriteResult.Uncertain(IncidentExportWriteReason.WriteCanceled);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return IncidentExportWriteResult.Uncertain(IncidentExportWriteReason.WriteFailed);
        }

        if (cancellationToken.IsCancellationRequested)
            return IncidentExportWriteResult.Uncertain(IncidentExportWriteReason.WriteCanceled);
        if (timeout.IsCancellationRequested)
            return IncidentExportWriteResult.Uncertain(IncidentExportWriteReason.WriteTimedOut);

        var nowUtc = UtcNow();
        if (!TryRevalidate(payload, destinationIdentity, nowUtc, out reason))
            return IncidentExportWriteResult.Uncertain(reason);
        if (!TryValidateWriteReceipt(payload, writeRequest, writeReceipt, nowUtc, out reason))
            return IncidentExportWriteResult.Uncertain(reason);

        if (cancellationToken.IsCancellationRequested)
            return IncidentExportWriteResult.Uncertain(IncidentExportWriteReason.ReadbackCanceled);
        if (timeout.IsCancellationRequested)
            return IncidentExportWriteResult.Uncertain(IncidentExportWriteReason.ReadbackTimedOut);

        var readbackRequest = new IncidentExportFakeReadbackRequest(
            writeRequest.ReservationId, writeRequest.PreparationId, writeRequest.DestinationDigest,
            writeRequest.ContentDigest, writeRequest.ContentByteLength);

        IncidentExportFakeReadback? readback;
        try
        {
            var readbackTask = _readbackAdapter.ReadbackAsync(readbackRequest, linked.Token);
            readback = await readbackTask.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return IncidentExportWriteResult.Uncertain(IncidentExportWriteReason.ReadbackCanceled);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return IncidentExportWriteResult.Uncertain(IncidentExportWriteReason.ReadbackTimedOut);
        }
        catch (OperationCanceledException)
        {
            return IncidentExportWriteResult.Uncertain(IncidentExportWriteReason.ReadbackCanceled);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return IncidentExportWriteResult.Uncertain(IncidentExportWriteReason.ReadbackFailed);
        }

        if (cancellationToken.IsCancellationRequested)
            return IncidentExportWriteResult.Uncertain(IncidentExportWriteReason.ReadbackCanceled);
        if (timeout.IsCancellationRequested)
            return IncidentExportWriteResult.Uncertain(IncidentExportWriteReason.ReadbackTimedOut);

        nowUtc = UtcNow();
        if (!TryRevalidate(payload, destinationIdentity, nowUtc, out reason))
            return IncidentExportWriteResult.Uncertain(reason);
        if (!TryValidateReadback(payload, writeRequest, readback, nowUtc, out reason))
            return IncidentExportWriteResult.Uncertain(reason);

        return IncidentExportWriteResult.Succeeded(
            new IncidentExportVerifiedFakeWriteReceipt(
                writeRequest.ReservationId, payload.PreparationId, writeRequest.DestinationDigest,
                writeRequest.ContentDigest, writeRequest.ContentByteLength, nowUtc));
    }

    internal static IncidentExportWriteReason ValidateApprovedPayload(
        IncidentExportApprovedPayload payload,
        IncidentExportDestinationIdentity destinationIdentity,
        DateTimeOffset nowUtc,
        out ImmutableArray<byte> contentBytes,
        out ImmutableArray<byte> contentDigest)
        => TryValidateApprovedPayload(
            payload, destinationIdentity, nowUtc, out contentBytes, out contentDigest, out var reason)
            ? IncidentExportWriteReason.None
            : reason;
    private static bool TryValidateApprovedPayload(
        IncidentExportApprovedPayload payload,
        IncidentExportDestinationIdentity destinationIdentity,
        DateTimeOffset nowUtc,
        out ImmutableArray<byte> contentBytes,
        out ImmutableArray<byte> contentDigest,
        out IncidentExportWriteReason reason)
    {
        contentBytes = default;
        contentDigest = default;

        if (!HasPreparationId(payload.PreparationId)
            || !IsSha256(payload.PayloadDigest)
            || !IsSha256(payload.DestinationDigest)
            || payload.PreparedAtUtc == default
            || payload.ApprovedAtUtc == default
            || payload.ExpiresAtUtc == default
            || payload.ApprovedAtUtc < payload.PreparedAtUtc
            || payload.ExpiresAtUtc <= payload.ApprovedAtUtc
            || payload.Utf8Bytes.IsDefault
            || payload.Utf8Bytes.Length <= 0
            || payload.Utf8Bytes.Length > IncidentExportConsentCoordinator.MaxPayloadBytes)
        {
            reason = IncidentExportWriteReason.MalformedApprovedPayload;
            return false;
        }

        if (!IsSha256(destinationIdentity.Digest))
        {
            reason = IncidentExportWriteReason.MalformedApprovedPayload;
            return false;
        }

        if (!FixedEquals(payload.DestinationDigest, destinationIdentity.Digest))
        {
            reason = IncidentExportWriteReason.DestinationMismatch;
            return false;
        }

        if (nowUtc < payload.ApprovedAtUtc)
        {
            reason = IncidentExportWriteReason.ClockInvalid;
            return false;
        }

        if (nowUtc >= payload.ExpiresAtUtc)
        {
            reason = IncidentExportWriteReason.Expired;
            return false;
        }

        var bytes = ImmutableArray.CreateRange(payload.Utf8Bytes.ToArray());
        var digest = ImmutableArray.CreateRange(SHA256.HashData(bytes.AsSpan()));
        if (!FixedEquals(digest, payload.PayloadDigest)
            || !string.Equals(payload.PayloadSha256, Convert.ToHexString(digest.AsSpan()), StringComparison.Ordinal))
        {
            reason = IncidentExportWriteReason.MalformedApprovedPayload;
            return false;
        }

        contentBytes = bytes;
        contentDigest = digest;
        reason = IncidentExportWriteReason.None;
        return true;
    }
    private bool TryRevalidate(
        IncidentExportApprovedPayload payload,
        IncidentExportDestinationIdentity destinationIdentity,
        DateTimeOffset nowUtc,
        out IncidentExportWriteReason reason)
    {
        if (!FixedEquals(payload.DestinationDigest, destinationIdentity.Digest))
        {
            reason = IncidentExportWriteReason.DestinationMismatch;
            return false;
        }

        if (nowUtc < payload.ApprovedAtUtc)
        {
            reason = IncidentExportWriteReason.ClockInvalid;
            return false;
        }

        if (nowUtc >= payload.ExpiresAtUtc)
        {
            reason = IncidentExportWriteReason.ExpiredBeforeVerification;
            return false;
        }

        reason = IncidentExportWriteReason.None;
        return true;
    }

    private static bool TryValidateWriteReceipt(
        IncidentExportApprovedPayload payload,
        IncidentExportFakeWriteRequest request,
        IncidentExportFakeWriteReceipt? receipt,
        DateTimeOffset nowUtc,
        out IncidentExportWriteReason reason)
    {
        if (receipt is null)
        {
            reason = IncidentExportWriteReason.WriteReceiptMissing;
            return false;
        }

        if (!receipt.CreatedNew)
        {
            reason = IncidentExportWriteReason.WriteNotExclusive;
            return false;
        }

        if (receipt.ReservationId != request.ReservationId
            || !string.Equals(receipt.PreparationId, request.PreparationId, StringComparison.Ordinal))
        {
            reason = IncidentExportWriteReason.WriteReceiptMismatch;
            return false;
        }

        if (!IsSha256(receipt.DestinationDigest) || !IsSha256(receipt.ContentDigest))
        {
            reason = IncidentExportWriteReason.WriteReceiptMalformed;
            return false;
        }

        if (receipt.ContentByteLength <= 0
            || receipt.ContentByteLength > IncidentExportConsentCoordinator.MaxPayloadBytes)
        {
            reason = IncidentExportWriteReason.WriteReceiptMalformed;
            return false;
        }

        if (receipt.CompletedAtUtc == default
            || receipt.CompletedAtUtc < payload.ApprovedAtUtc
            || receipt.CompletedAtUtc >= payload.ExpiresAtUtc
            || receipt.CompletedAtUtc > nowUtc)
        {
            reason = IncidentExportWriteReason.WriteReceiptMismatch;
            return false;
        }

        if (!FixedEquals(receipt.DestinationDigest, request.DestinationDigest)
            || !FixedEquals(receipt.ContentDigest, request.ContentDigest)
            || receipt.ContentByteLength != request.ContentByteLength)
        {
            reason = IncidentExportWriteReason.WriteReceiptMismatch;
            return false;
        }

        reason = IncidentExportWriteReason.None;
        return true;
    }
    private static bool TryValidateReadback(
        IncidentExportApprovedPayload payload,
        IncidentExportFakeWriteRequest request,
        IncidentExportFakeReadback? readback,
        DateTimeOffset nowUtc,
        out IncidentExportWriteReason reason)
    {
        if (readback is null)
        {
            reason = IncidentExportWriteReason.ReadbackMissing;
            return false;
        }

        if (readback.ReservationId != request.ReservationId
            || !string.Equals(readback.PreparationId, request.PreparationId, StringComparison.Ordinal))
        {
            reason = IncidentExportWriteReason.ReadbackMismatch;
            return false;
        }

        if (!IsSha256(readback.DestinationDigest) || !IsSha256(readback.ContentDigest))
        {
            reason = IncidentExportWriteReason.ReadbackMalformed;
            return false;
        }

        if (readback.ContentBytes.IsDefault
            || readback.ContentBytes.Length <= 0
            || readback.ContentBytes.Length > IncidentExportConsentCoordinator.MaxPayloadBytes)
        {
            reason = IncidentExportWriteReason.ReadbackMalformed;
            return false;
        }

        if (readback.ContentByteLength != readback.ContentBytes.Length)
        {
            reason = IncidentExportWriteReason.ReadbackMismatch;
            return false;
        }

        if (readback.CompletedAtUtc == default
            || readback.CompletedAtUtc < payload.ApprovedAtUtc
            || readback.CompletedAtUtc >= payload.ExpiresAtUtc
            || readback.CompletedAtUtc > nowUtc)
        {
            reason = IncidentExportWriteReason.ReadbackMismatch;
            return false;
        }

        var actualDigest = ImmutableArray.CreateRange(SHA256.HashData(readback.ContentBytes.AsSpan()));
        if (!FixedEquals(readback.ContentDigest, actualDigest)
            || !FixedEquals(readback.DestinationDigest, request.DestinationDigest)
            || !FixedEquals(actualDigest, request.ContentDigest)
            || readback.ContentByteLength != request.ContentByteLength)
        {
            reason = IncidentExportWriteReason.ReadbackMismatch;
            return false;
        }

        reason = IncidentExportWriteReason.None;
        return true;
    }

    private DateTimeOffset UtcNow() => _utcNow().ToUniversalTime();

    private static bool HasPreparationId(string? preparationId)
    {
        if (string.IsNullOrWhiteSpace(preparationId) || preparationId.Length > 128)
            return false;
        foreach (var character in preparationId)
            if (char.IsControl(character))
                return false;
        return true;
    }

    private static bool IsSha256(ImmutableArray<byte> digest)
        => !digest.IsDefault && digest.Length == SHA256.HashSizeInBytes;

    private static bool FixedEquals(ImmutableArray<byte> left, ImmutableArray<byte> right)
        => !left.IsDefault && !right.IsDefault && left.Length == right.Length
            && CryptographicOperations.FixedTimeEquals(left.AsSpan(), right.AsSpan());
}
internal sealed class IncidentExportFakeWriteRequest
{
    internal IncidentExportFakeWriteRequest(
        Guid reservationId,
        string preparationId,
        ImmutableArray<byte> destinationDigest,
        ImmutableArray<byte> contentDigest,
        int contentByteLength,
        ImmutableArray<byte> contentBytes,
        DateTimeOffset expiresAtUtc)
    {
        ReservationId = reservationId;
        PreparationId = preparationId;
        DestinationDigest = destinationDigest;
        ContentDigest = contentDigest;
        ContentByteLength = contentByteLength;
        ContentBytes = contentBytes;
        ExpiresAtUtc = expiresAtUtc;
    }

    internal Guid ReservationId { get; }
    internal string PreparationId { get; }
    internal ImmutableArray<byte> DestinationDigest { get; }
    internal ImmutableArray<byte> ContentDigest { get; }
    internal int ContentByteLength { get; }
    internal ImmutableArray<byte> ContentBytes { get; }
    internal DateTimeOffset ExpiresAtUtc { get; }
}

internal sealed class IncidentExportFakeWriteReceipt
{
    internal IncidentExportFakeWriteReceipt(
        Guid reservationId,
        string preparationId,
        ImmutableArray<byte> destinationDigest,
        ImmutableArray<byte> contentDigest,
        int contentByteLength,
        bool createdNew,
        DateTimeOffset completedAtUtc)
    {
        ReservationId = reservationId;
        PreparationId = preparationId;
        DestinationDigest = destinationDigest;
        ContentDigest = contentDigest;
        ContentByteLength = contentByteLength;
        CreatedNew = createdNew;
        CompletedAtUtc = completedAtUtc;
    }

    internal Guid ReservationId { get; }
    internal string PreparationId { get; }
    internal ImmutableArray<byte> DestinationDigest { get; }
    internal ImmutableArray<byte> ContentDigest { get; }
    internal int ContentByteLength { get; }
    internal bool CreatedNew { get; }
    internal DateTimeOffset CompletedAtUtc { get; }
}
internal sealed class IncidentExportFakeReadbackRequest
{
    internal IncidentExportFakeReadbackRequest(
        Guid reservationId,
        string preparationId,
        ImmutableArray<byte> destinationDigest,
        ImmutableArray<byte> contentDigest,
        int contentByteLength)
    {
        ReservationId = reservationId;
        PreparationId = preparationId;
        DestinationDigest = destinationDigest;
        ContentDigest = contentDigest;
        ContentByteLength = contentByteLength;
    }

    internal Guid ReservationId { get; }
    internal string PreparationId { get; }
    internal ImmutableArray<byte> DestinationDigest { get; }
    internal ImmutableArray<byte> ContentDigest { get; }
    internal int ContentByteLength { get; }
}

internal sealed class IncidentExportFakeReadback
{
    internal IncidentExportFakeReadback(
        Guid reservationId,
        string preparationId,
        ImmutableArray<byte> destinationDigest,
        ImmutableArray<byte> contentDigest,
        int contentByteLength,
        ImmutableArray<byte> contentBytes,
        DateTimeOffset completedAtUtc)
    {
        ReservationId = reservationId;
        PreparationId = preparationId;
        DestinationDigest = destinationDigest;
        ContentDigest = contentDigest;
        ContentByteLength = contentByteLength;
        ContentBytes = contentBytes;
        CompletedAtUtc = completedAtUtc;
    }

    internal Guid ReservationId { get; }
    internal string PreparationId { get; }
    internal ImmutableArray<byte> DestinationDigest { get; }
    internal ImmutableArray<byte> ContentDigest { get; }
    internal int ContentByteLength { get; }
    internal ImmutableArray<byte> ContentBytes { get; }
    internal DateTimeOffset CompletedAtUtc { get; }
}
internal enum IncidentExportWriteStatus
{
    Succeeded,
    Rejected,
    CanceledBeforeWrite,
    Uncertain
}

internal enum IncidentExportWriteReason
{
    None,
    MalformedRequest,
    MalformedApprovedPayload,
    DestinationMismatch,
    Expired,
    ClockInvalid,
    PayloadAlreadyConsumed,
    CanceledBeforeWrite,
    WriteCanceled,
    WriteTimedOut,
    WriteFailed,
    WriteReceiptMissing,
    WriteReceiptMalformed,
    WriteReceiptMismatch,
    WriteNotExclusive,
    ReadbackCanceled,
    ReadbackTimedOut,
    ReadbackFailed,
    ReadbackMissing,
    ReadbackMalformed,
    ReadbackMismatch,
    ExpiredBeforeVerification,
    WriteInFlight
}

internal sealed class IncidentExportWriteResult
{
    private IncidentExportWriteResult(
        IncidentExportWriteStatus status,
        IncidentExportWriteReason reason,
        IncidentExportVerifiedFakeWriteReceipt? receipt,
        bool adapterStarted,
        bool underlyingOutcomeUnknown)
    {
        Status = status;
        Reason = reason;
        Receipt = receipt;
        AdapterStarted = adapterStarted;
        UnderlyingOutcomeUnknown = underlyingOutcomeUnknown;
    }

    internal IncidentExportWriteStatus Status { get; }
    internal IncidentExportWriteReason Reason { get; }
    internal IncidentExportVerifiedFakeWriteReceipt? Receipt { get; }
    internal bool AdapterStarted { get; }
    internal bool UnderlyingOutcomeUnknown { get; }
    internal bool IsSuccess => Status == IncidentExportWriteStatus.Succeeded;

    internal static IncidentExportWriteResult Succeeded(IncidentExportVerifiedFakeWriteReceipt receipt)
        => new(IncidentExportWriteStatus.Succeeded, IncidentExportWriteReason.None, receipt, true, false);

    internal static IncidentExportWriteResult Rejected(IncidentExportWriteReason reason)
        => new(IncidentExportWriteStatus.Rejected, reason, null, false, false);

    internal static IncidentExportWriteResult CanceledBeforeWrite()
        => new(IncidentExportWriteStatus.CanceledBeforeWrite, IncidentExportWriteReason.CanceledBeforeWrite, null, false, false);

    internal static IncidentExportWriteResult Uncertain(IncidentExportWriteReason reason)
        => new(IncidentExportWriteStatus.Uncertain, reason, null, true, true);
}

internal sealed class IncidentExportVerifiedFakeWriteReceipt
{
    internal IncidentExportVerifiedFakeWriteReceipt(
        Guid reservationId,
        string preparationId,
        ImmutableArray<byte> destinationDigest,
        ImmutableArray<byte> contentDigest,
        int contentByteLength,
        DateTimeOffset verifiedAtUtc)
    {
        ReservationId = reservationId;
        PreparationId = preparationId;
        DestinationDigest = destinationDigest;
        ContentDigest = contentDigest;
        DestinationSha256 = Convert.ToHexString(destinationDigest.AsSpan());
        ContentSha256 = Convert.ToHexString(contentDigest.AsSpan());
        ContentByteLength = contentByteLength;
        VerifiedAtUtc = verifiedAtUtc;
    }

    internal Guid ReservationId { get; }
    internal string PreparationId { get; }
    internal ImmutableArray<byte> DestinationDigest { get; }
    internal ImmutableArray<byte> ContentDigest { get; }
    internal string DestinationSha256 { get; }
    internal string ContentSha256 { get; }
    internal int ContentByteLength { get; }
    internal DateTimeOffset VerifiedAtUtc { get; }
}
