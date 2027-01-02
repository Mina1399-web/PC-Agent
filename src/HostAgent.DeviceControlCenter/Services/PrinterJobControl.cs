using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Providers.Live;

namespace HostAgent.DeviceControlCenter.Services;

// A consent lease is an exact, opaque reference, not a serializable permission.
// Closing or declining the confirmation consumes it without issuing SetJob.
public sealed class PreparedPrinterJob : IAsyncDisposable
{
    private readonly PrinterJobPermissionContract _contract;
    private readonly PrinterJobPermissionTicket _ticket;
    private readonly CancellationTokenRegistration _lifetimeRegistration;
    private readonly CancellationToken _lifetime;
    private int _consumed;
    internal PreparedPrinterJob(PrinterJobPermissionContract contract, PrinterJobPermissionTicket ticket, CancellationToken lifetime)
    { _contract = contract; _ticket = ticket; _lifetime = lifetime; _lifetimeRegistration = lifetime.Register(() => _contract.Abandon(_ticket)); }
    public PrinterJobControlTarget Target => _ticket.Target;
    public PrinterJobControlAction Action => _ticket.Action;
    public DateTimeOffset ExpiresAtUtc => _ticket.ExpiresAtUtc;
    public async Task<OperationResult> CompleteAsync(bool confirmed, CancellationToken token)
    {
        if (Interlocked.Exchange(ref _consumed, 1) != 0)
            return PrinterJobControl.Map(new(PrintJobPermissionStatus.Denied), Target, Action);
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime, token);
            var result = await _contract.ExecuteAsync(_ticket, confirmed, linked.Token).ConfigureAwait(false);
            return PrinterJobControl.Map(result, Target, Action);
        }
        finally { _lifetimeRegistration.Dispose(); }
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _consumed, 1) != 0) return;
        try { await _contract.ExecuteAsync(_ticket, false, CancellationToken.None).ConfigureAwait(false); }
        finally { _lifetimeRegistration.Dispose(); }
    }
}

public sealed record PrinterJobPreparation(OperationResult Result, PreparedPrinterJob? Prepared);

public sealed class PrinterJobControl
{
    private readonly PrinterJobPermissionContract _contract;
    internal PrinterJobControl(PrinterJobPermissionContract contract) => _contract = contract;

    // Production composition supplies the authenticated service's fresh policy
    // read, not a boolean from a job, preview or UI selection.
    public static PrinterJobControl CreateWindows(Func<bool> freshPolicyReader) => new(
        new PrinterJobPermissionContract(new WinspoolJobPermissionNative(), freshPolicyReader,
            new NamedPrinterJobReservation(), nativeTimeout: TimeSpan.FromSeconds(20)));

    // Control-specific projection. Null/incomplete native evidence cannot fall back
    // to WPF display identities. The original snapshot stays unchanged for legacy cancel.
    internal static PrinterSnapshot ControlSnapshot(PrinterSnapshot snapshot) => snapshot with
    {
        Printers = snapshot.Printers is null ? null! : snapshot.Printers.Select(printer => printer is null ? null! : printer with
        {
            Jobs = printer.NativeControlJobs ?? [],
            JobsComplete = printer.JobsComplete && printer.NativeControlJobs is not null &&
                printer.JobCount == printer.NativeControlJobs.Count
        }).ToArray()
    };

    // Eligibility is UI display only. Windows permission is checked on Prepare.
    public static bool CanRequest(PrinterSnapshot? snapshot, PrinterJobControlTarget? target,
        PrinterJobControlAction action, DateTimeOffset now) =>
        PrinterJobControlPreview.CreateForWindowsPermissionCandidate(snapshot is null ? null : ControlSnapshot(snapshot), target, action, now, TimeSpan.FromSeconds(30)).Status
        == PrinterJobControlPreviewStatus.Ready;

    public async Task<PrinterJobPreparation> PrepareAsync(PrinterSnapshot snapshot, PrinterJobControlTarget target,
        PrinterJobControlAction action, CancellationToken token)
    {
        var result = await _contract.PrepareAsync(ControlSnapshot(snapshot), target, action, token).ConfigureAwait(false);
        return new(Map(result, target, action), result is { Status: PrintJobPermissionStatus.ReadyForConfirmation, Ticket: { } ticket }
            ? new PreparedPrinterJob(_contract, ticket, token) : null);
    }

    internal static OperationResult Map(PrinterJobPermissionResult result, PrinterJobControlTarget target, PrinterJobControlAction action)
    {
        var (outcome, message) = result.Status switch
        {
            PrintJobPermissionStatus.ReadyForConfirmation or PrintJobPermissionStatus.ConfirmationRequired => (OperationOutcome.ConfirmationRequired, "ErrConfirmationRequired"),
            PrintJobPermissionStatus.Denied => (OperationOutcome.Rejected, result.PreparationDenial switch
            {
                PrintJobPreparationDenial.PolicyUnavailableOrRestricted => "ErrPrinterPolicyRestricted",
                PrintJobPreparationDenial.InteractiveActorUnavailable => "ErrPrinterInteractiveActorUnavailable",
                PrintJobPreparationDenial.NativeJobPermissionDenied => "ErrPrinterWindowsJobPermissionDenied",
                PrintJobPreparationDenial.PreparationContextChanged => "ErrPrinterPreparationChanged",
                _ => "ErrAccessDenied",
            }),
            PrintJobPermissionStatus.StaleIdentity => (OperationOutcome.StaleIdentity, "ErrIdentityMismatch"),
            PrintJobPermissionStatus.Cancelled => (OperationOutcome.Cancelled, "OpCancelled"),
            PrintJobPermissionStatus.NoChange => (OperationOutcome.Accepted, "OpNoOp"),
            PrintJobPermissionStatus.Busy => (OperationOutcome.Rejected, "ErrOperationPending"),
            PrintJobPermissionStatus.Uncertain => (OperationOutcome.ReadbackFailed, "ErrReadbackUnverified"),
            PrintJobPermissionStatus.Verified => (OperationOutcome.Confirmed, "OpConfirmed"),
            _ => (OperationOutcome.Failed, "ErrProviderUnavailable"),
        };
        return new OperationResult(outcome, action == PrinterJobControlAction.Pause ? "ActionPrinterJobPaused" : "ActionPrinterJobResumed",
            $"{target.PrinterStableId}#{target.JobId}", DateTimeOffset.UtcNow, message)
        { SystemMayHaveChanged = result.SystemMayHaveChanged };
    }
}
