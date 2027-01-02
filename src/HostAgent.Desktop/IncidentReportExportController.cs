using System;
using System.Threading;
using System.Threading.Tasks;
using HostAgent.IncidentReportCenter;

namespace HostAgent.Desktop;

internal interface IIncidentExportDestinationDialog
{
    IncidentExportDestinationRequest? ChooseDestination();
}

internal sealed record IncidentExportDestinationRequest(string DirectoryPath, string FileName);

// The native ticket stays opaque and is only accepted by the exact production adapter
// that issued it. The Desktop test seam does not expose or inject native writer internals.
internal sealed record IncidentExportDestination(
    string Display, IncidentExportDestinationIdentity Identity, string DestinationSha256,
    DateTimeOffset IssuedAtUtc, DateTimeOffset ExpiresAtUtc,
    IncidentExportLocalDestinationHandle? NativeHandle = null);

internal sealed record IncidentExportDestinationResult(IncidentExportDestination? Destination, IncidentExportUiDestinationDenialReason DenialReason);

internal sealed record IncidentExportUiReceipt(Guid ReservationId, string PreparationId,
    string DestinationSha256, string ContentSha256, int ContentByteLength, DateTimeOffset VerifiedAtUtc);

internal sealed record IncidentExportUiWriteResult(IncidentExportLocalWriteStatus Status,
    IncidentExportLocalWriteDenialReason Reason, IncidentExportUiReceipt? Receipt, bool UnderlyingOutcomeUnknown);

internal interface IIncidentExportController
{
    Task<IncidentExportDestinationResult> ResolveAsync(string directoryPath, string fileName, CancellationToken token);
    IncidentExportPreparation Prepare(IncidentReportSource source, ReportLanguage language, IncidentExportDestination destination);
    IncidentExportConsentGrant GrantConsent(IncidentExportPreparation preparation, IncidentExportDestination destination);
    IncidentExportConfirmationResult Confirm(IncidentExportPreparation preparation, IncidentExportConsentGrant consent, IncidentExportDestination destination);
    Task<IncidentExportUiWriteResult> WriteAsync(IncidentExportApprovedPayload payload, IncidentExportDestination destination, CancellationToken token, Func<bool> contextCurrent);
    bool IsWriteInFlight { get; }
    bool CancelPending();
}

internal sealed class IncidentExportController(IncidentExportLocalUiAdapter adapter) : IIncidentExportController
{
    public async Task<IncidentExportDestinationResult> ResolveAsync(string directoryPath, string fileName, CancellationToken token)
    {
        // Metadata-only resolver, bounded caller wait. A late native metadata read cannot
        // write anything and its ticket is never accepted into the canceled UI context.
        var selection = await Task.Run(() => adapter.Resolve(directoryPath, fileName), token)
            .WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
        var handle = selection.Destination;
        return selection.IsResolved && handle is not null && selection.DenialReason == IncidentExportUiDestinationDenialReason.None
            ? new(new(handle.DestinationDisplay, handle.Identity, handle.DestinationSha256, handle.IssuedAtUtc, handle.ExpiresAtUtc, handle),
                IncidentExportUiDestinationDenialReason.None)
            : new(null, selection.DenialReason);
    }

    public IncidentExportPreparation Prepare(IncidentReportSource source, ReportLanguage language, IncidentExportDestination destination)
        => adapter.Prepare(source, language, destination.Identity);

    public IncidentExportConsentGrant GrantConsent(IncidentExportPreparation preparation, IncidentExportDestination destination)
        => adapter.GrantConsent(preparation, destination.Identity);

    public IncidentExportConfirmationResult Confirm(IncidentExportPreparation preparation, IncidentExportConsentGrant consent, IncidentExportDestination destination)
        => adapter.Confirm(preparation, consent, destination.Identity);

    public async Task<IncidentExportUiWriteResult> WriteAsync(IncidentExportApprovedPayload payload, IncidentExportDestination destination, CancellationToken token, Func<bool> contextCurrent)
    {
        var r = await adapter.WriteAsync(payload, destination.NativeHandle, token, contextCurrent).ConfigureAwait(false);
        return new(r.Status, r.Reason, r.Receipt is { } receipt
            ? new(receipt.ReservationId, receipt.PreparationId, receipt.DestinationSha256, receipt.ContentSha256,
                receipt.ContentByteLength, receipt.VerifiedAtUtc)
            : null, r.UnderlyingOutcomeUnknown);
    }

    public bool IsWriteInFlight => adapter.IsWriteInFlight;
    public bool CancelPending() => adapter.CancelPending();
}