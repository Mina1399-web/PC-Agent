using System;
using System.Threading;
using System.Threading.Tasks;

namespace HostAgent.IncidentReportCenter;

public sealed class IncidentExportLocalUiAdapter
{
    private readonly IncidentExportLocalDestinationResolver _destinationResolver;
    private readonly IncidentExportConsentCoordinator _consentCoordinator;
    private readonly IncidentExportProductionWriteCoordinator _writeCoordinator;

    public IncidentExportLocalUiAdapter(Func<DateTimeOffset>? utcNow = null)
    {
        _destinationResolver = new IncidentExportLocalDestinationResolver(utcNow: utcNow);
        _consentCoordinator = new IncidentExportConsentCoordinator(utcNow);
        _writeCoordinator = new IncidentExportProductionWriteCoordinator(_destinationResolver, utcNow);
    }

    internal IncidentExportLocalUiAdapter(
        IncidentExportLocalDestinationResolver destinationResolver,
        IncidentExportConsentCoordinator consentCoordinator,
        IncidentExportProductionWriteCoordinator writeCoordinator,
        Func<DateTimeOffset>? utcNow = null)
    {
        _destinationResolver = destinationResolver;
        _consentCoordinator = consentCoordinator;
        _writeCoordinator = writeCoordinator;

    }



    public IncidentExportPreparation Prepare(
        IncidentReportSource source,
        ReportLanguage language,
        IncidentExportDestinationIdentity destinationIdentity,
        TimeSpan? pendingLifetime = null) =>
        _consentCoordinator.Prepare(source, language, destinationIdentity, pendingLifetime);

    public IncidentExportConsentGrant GrantConsent(
        IncidentExportPreparation preparation,
        IncidentExportDestinationIdentity destinationIdentity) =>
        _consentCoordinator.GrantConsent(preparation, destinationIdentity);

    public IncidentExportConfirmationResult Confirm(
        IncidentExportPreparation? preparation,
        IncidentExportConsentGrant? consent,
        IncidentExportDestinationIdentity? destinationIdentity) =>
        _consentCoordinator.Confirm(preparation, consent, destinationIdentity);

    public bool IsWriteInFlight => IncidentExportProductionWriteCoordinator.IsWriteInFlight;

    public bool CancelPending() => _consentCoordinator.CancelPending();

    public async Task<IncidentExportLocalWriteResult> WriteAsync(
        IncidentExportApprovedPayload? payload,
        IncidentExportLocalDestinationHandle? destination,
        CancellationToken cancellationToken = default,
        Func<bool>? contextCurrent = null)
    {
        if (destination is not { Ticket: { } ticket })
            return IncidentExportLocalWriteResult.Rejected(IncidentExportLocalWriteDenialReason.MalformedRequest);

        if (payload is null || contextCurrent is null ||
            !ReferenceEquals(destination.Resolver, _destinationResolver))
            return IncidentExportLocalWriteResult.Rejected(IncidentExportLocalWriteDenialReason.MalformedRequest);

        var result = await _writeCoordinator.WriteAsync(payload, ticket, cancellationToken, contextCurrent).ConfigureAwait(false);
        var receipt = result.Receipt;
        if (result.IsSuccess && (receipt is null || receipt.ReservationId == Guid.Empty ||
            !string.Equals(receipt.DestinationSha256, destination.DestinationSha256, StringComparison.Ordinal) ||
            !string.Equals(receipt.PreparationId, payload.PreparationId, StringComparison.Ordinal) ||
            !string.Equals(receipt.ContentSha256, payload.PayloadSha256, StringComparison.Ordinal) ||
            receipt.ContentByteLength != payload.Utf8Bytes.Length || receipt.VerifiedAtUtc < payload.ApprovedAtUtc ||
            receipt.VerifiedAtUtc >= payload.ExpiresAtUtc || receipt.VerifiedAtUtc >= ticket.ExpiresAtUtc))
            return new(IncidentExportLocalWriteStatus.Uncertain, IncidentExportLocalWriteDenialReason.ReadbackMismatch, null, true);

        return new IncidentExportLocalWriteResult(
            (IncidentExportLocalWriteStatus)result.Status,
            (IncidentExportLocalWriteDenialReason)result.Reason,
            result.IsSuccess && receipt is not null
                ? new IncidentExportLocalWriteReceipt(receipt.ReservationId, receipt.PreparationId,
                    receipt.DestinationSha256, receipt.ContentSha256, receipt.ContentByteLength, receipt.VerifiedAtUtc)
                : null,
            result.UnderlyingOutcomeUnknown);
    }
    public IncidentExportLocalDestinationSelection Resolve(string? directoryPath, string? fileName)
    {
        var resolution = _destinationResolver.Resolve(directoryPath, fileName);
        if (!resolution.IsResolved || resolution.Ticket is not { } ticket)
            return IncidentExportLocalDestinationSelection.Denied(
                (IncidentExportUiDestinationDenialReason)resolution.DenialReason);

        return IncidentExportLocalDestinationSelection.Resolved(
            new IncidentExportLocalDestinationHandle(_destinationResolver, ticket));
    }
}

public sealed class IncidentExportLocalDestinationHandle
{
    internal IncidentExportLocalDestinationHandle(
        IncidentExportLocalDestinationResolver resolver,
        IncidentExportLocalDestinationTicket ticket)
    {
        Resolver = resolver;
        Ticket = ticket;
    }

    internal IncidentExportLocalDestinationResolver Resolver { get; }
    internal IncidentExportLocalDestinationTicket Ticket { get; }
    public string DestinationDisplay => Ticket.CanonicalDirectoryPath + "\\" + Ticket.FileName;
    public IncidentExportDestinationIdentity Identity => Ticket.DestinationIdentity;
    public string DestinationSha256 => Convert.ToHexString(Ticket.DestinationIdentity.Digest.AsSpan());
    public DateTimeOffset IssuedAtUtc => Ticket.IssuedAtUtc;
    public DateTimeOffset ExpiresAtUtc => Ticket.ExpiresAtUtc;
}

public sealed class IncidentExportLocalDestinationSelection
{
    private IncidentExportLocalDestinationSelection(
        IncidentExportLocalDestinationHandle? destination,
        IncidentExportUiDestinationDenialReason denialReason)
    {
        Destination = destination;
        DenialReason = denialReason;
    }

    public IncidentExportLocalDestinationHandle? Destination { get; }
    public IncidentExportUiDestinationDenialReason DenialReason { get; }
    public bool IsResolved => Destination is not null;

    internal static IncidentExportLocalDestinationSelection Resolved(
        IncidentExportLocalDestinationHandle destination) =>
        new(destination, IncidentExportUiDestinationDenialReason.None);
    internal static IncidentExportLocalDestinationSelection Denied(
        IncidentExportUiDestinationDenialReason reason) => new(null, reason);
}

public enum IncidentExportUiDestinationDenialReason
{
    None,
    MissingRequest,
    DirectoryPathTooLong,
    DirectoryPathNotAbsolute,
    DirectoryPathNotLocalFixed,
    DirectoryPathNotCanonical,
    FileNameInvalid,
    FileNameTooLong,
    FileNameReserved,
    FileNameHasAds,
    FileNameNotCanonical,
    FileNameNotJson,
    LifetimeInvalid,
    EvidenceMissing,
    EvidenceIncomplete,
    EvidenceChanged,
    DirectoryMissing,
    DirectoryNotTrusted,
    ReparsePointLeaf,
    ReparsePointAncestor,
    LeafAlreadyExists,
    EvidenceFromFuture,
    EvidenceStale
}

public enum IncidentExportLocalWriteStatus
{
    Succeeded = 0,
    Rejected = 1,
    CanceledBeforeWrite = 2,
    Uncertain = 3
}

public enum IncidentExportLocalWriteDenialReason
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

public sealed class IncidentExportLocalWriteResult
{
    internal IncidentExportLocalWriteResult(
        IncidentExportLocalWriteStatus status,
        IncidentExportLocalWriteDenialReason reason,
        IncidentExportLocalWriteReceipt? receipt,
        bool underlyingOutcomeUnknown)
    {
        Status = status;
        Reason = reason;
        Receipt = receipt;
        UnderlyingOutcomeUnknown = underlyingOutcomeUnknown;
    }

    public IncidentExportLocalWriteStatus Status { get; }
    public IncidentExportLocalWriteDenialReason Reason { get; }
    public IncidentExportLocalWriteReceipt? Receipt { get; }
    public bool UnderlyingOutcomeUnknown { get; }
    public bool IsSuccess => Status == IncidentExportLocalWriteStatus.Succeeded;

    internal static IncidentExportLocalWriteResult Rejected(IncidentExportLocalWriteDenialReason reason) =>
        new(IncidentExportLocalWriteStatus.Rejected, reason, null, false);
}

public sealed class IncidentExportLocalWriteReceipt
{
    internal IncidentExportLocalWriteReceipt(
        Guid reservationId,
        string preparationId,
        string destinationSha256,
        string contentSha256,
        int contentByteLength,
        DateTimeOffset verifiedAtUtc)
    {
        ReservationId = reservationId;
        PreparationId = preparationId;
        DestinationSha256 = destinationSha256;
        ContentSha256 = contentSha256;
        ContentByteLength = contentByteLength;
        VerifiedAtUtc = verifiedAtUtc;
    }

    public Guid ReservationId { get; }
    public string PreparationId { get; }
    public string DestinationSha256 { get; }
    public string ContentSha256 { get; }
    public int ContentByteLength { get; }
    public DateTimeOffset VerifiedAtUtc { get; }
}
