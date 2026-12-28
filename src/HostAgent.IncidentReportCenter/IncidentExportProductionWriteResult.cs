using System.Collections.Immutable;

namespace HostAgent.IncidentReportCenter;

internal sealed class IncidentExportProductionWriteResult
{
    private IncidentExportProductionWriteResult(
        IncidentExportWriteStatus status,
        IncidentExportWriteReason reason,
        IncidentExportVerifiedLocalWriteReceipt? receipt,
        bool underlyingOutcomeUnknown)
    {
        Status = status;
        Reason = reason;
        Receipt = receipt;
        UnderlyingOutcomeUnknown = underlyingOutcomeUnknown;
    }

    internal IncidentExportWriteStatus Status { get; }
    internal IncidentExportWriteReason Reason { get; }
    internal IncidentExportVerifiedLocalWriteReceipt? Receipt { get; }
    internal bool UnderlyingOutcomeUnknown { get; }
    internal bool IsSuccess => Status == IncidentExportWriteStatus.Succeeded;

    internal static IncidentExportProductionWriteResult Succeeded(
        IncidentExportVerifiedLocalWriteReceipt receipt) =>
        new(IncidentExportWriteStatus.Succeeded, IncidentExportWriteReason.None, receipt, false);

    internal static IncidentExportProductionWriteResult Rejected(
        IncidentExportWriteReason reason) =>
        new(IncidentExportWriteStatus.Rejected, reason, null, false);

    internal static IncidentExportProductionWriteResult CanceledBeforeWrite() =>
        new(
            IncidentExportWriteStatus.CanceledBeforeWrite,
            IncidentExportWriteReason.CanceledBeforeWrite,
            null,
            false);

    internal static IncidentExportProductionWriteResult Uncertain(
        IncidentExportWriteReason reason) =>
        new(IncidentExportWriteStatus.Uncertain, reason, null, true);
}

internal sealed class IncidentExportVerifiedLocalWriteReceipt
{
    internal IncidentExportVerifiedLocalWriteReceipt(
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
