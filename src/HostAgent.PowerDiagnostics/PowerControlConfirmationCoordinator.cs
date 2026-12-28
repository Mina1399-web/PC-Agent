using System.Runtime.CompilerServices;
using HostAgent.PowerDiagnostics.Models;

namespace HostAgent.PowerDiagnostics;

public enum PowerControlConfirmedOperation
{
    PlanChange,
    TimeoutChange
}

public enum PowerControlConfirmationStatus
{
    Confirmed,
    Denied
}

public enum PowerControlConfirmationDenialReason
{
    None,
    MalformedRequest,
    GrantRequired,
    PreviewNotIssued,
    GrantNotIssued,
    GrantAlreadyIssued,
    GrantMismatch,
    ReplacedPreview,
    AlreadyConsumed,
    Canceled,
    Expired,
    ClockInvalid,
    MissingProvenance,
    ConflictingProvenance,
    EvidenceStale,
    EvidenceTimestampInvalid,
    SimulatedEvidence,
    PreviewDenied,
    EvidenceChanged,
    WrongOperation
}

public sealed class PowerControlConfirmationGrant
{
    internal PowerControlConfirmationGrant(
        Guid coordinatorId,
        Guid previewReference,
        Guid nonce,
        DateTimeOffset grantedAtUtc,
        DateTimeOffset expiresAtUtc)
    {
        CoordinatorId = coordinatorId;
        PreviewReference = previewReference;
        Nonce = nonce;
        GrantedAtUtc = grantedAtUtc;
        ExpiresAtUtc = expiresAtUtc;
    }

    internal Guid CoordinatorId { get; }
    internal Guid PreviewReference { get; }
    internal Guid Nonce { get; }
    public DateTimeOffset GrantedAtUtc { get; }
    public DateTimeOffset ExpiresAtUtc { get; }
}

public sealed class PowerControlConfirmedPayload
{
    internal PowerControlConfirmedPayload(
        PowerControlConfirmedOperation operation,
        PowerPlanChangePreview? planChange,
        PowerTimeoutChangePreview? timeoutChange,
        Guid? selectedSchemeGuid,
        PowerSettingTarget? target,
        PowerTimeout? currentTimeout,
        PowerTimeout? requestedTimeout,
        PowerTimeoutOption? requestedChoice,
        DateTimeOffset confirmedAtUtc,
        DateTimeOffset expiresAtUtc)
    {
        Operation = operation;
        PlanChange = planChange;
        TimeoutChange = timeoutChange;
        SelectedSchemeGuid = selectedSchemeGuid;
        Target = target;
        CurrentTimeout = currentTimeout;
        RequestedTimeout = requestedTimeout;
        RequestedChoice = requestedChoice;
        ConfirmedAtUtc = confirmedAtUtc;
        ExpiresAtUtc = expiresAtUtc;
    }

    public PowerControlConfirmedOperation Operation { get; }
    public PowerPlanChangePreview? PlanChange { get; }
    public PowerTimeoutChangePreview? TimeoutChange { get; }
    public Guid? SelectedSchemeGuid { get; }
    public PowerSettingTarget? Target { get; }
    public PowerTimeout? CurrentTimeout { get; }
    public PowerTimeout? RequestedTimeout { get; }
    public PowerTimeoutOption? RequestedChoice { get; }
    public DateTimeOffset ConfirmedAtUtc { get; }
    public DateTimeOffset ExpiresAtUtc { get; }
    public bool ExecutionAttempted => false;
    public bool Succeeded => false;
}

public sealed class PowerControlConfirmationResult
{
    private PowerControlConfirmationResult(
        PowerControlConfirmationStatus status,
        PowerControlConfirmationDenialReason denialReason,
        PowerControlConfirmedPayload? payload,
        PowerControlPreviewDenialReason? previewDenialReason)
    {
        Status = status;
        DenialReason = denialReason;
        Payload = payload;
        PreviewDenialReason = previewDenialReason;
    }

    public PowerControlConfirmationStatus Status { get; }
    public PowerControlConfirmationDenialReason DenialReason { get; }
    public PowerControlConfirmedPayload? Payload { get; }
    public PowerControlPreviewDenialReason? PreviewDenialReason { get; }
    public bool IsConfirmed =>
        Status == PowerControlConfirmationStatus.Confirmed
        && DenialReason == PowerControlConfirmationDenialReason.None
        && Payload is not null;

    internal static PowerControlConfirmationResult Confirmed(PowerControlConfirmedPayload payload) =>
        new(PowerControlConfirmationStatus.Confirmed, PowerControlConfirmationDenialReason.None, payload, null);

    internal static PowerControlConfirmationResult Denied(
        PowerControlConfirmationDenialReason reason,
        PowerControlPreviewDenialReason? previewDenialReason = null) =>
        new(PowerControlConfirmationStatus.Denied, reason, null, previewDenialReason);
}

public sealed class PowerControlConfirmationPreparation<T>
    where T : class
{
    private PowerControlConfirmationPreparation(
        T? preview,
        PowerControlConfirmationGrant? grant,
        DateTimeOffset preparedAtUtc,
        DateTimeOffset expiresAtUtc,
        PowerControlConfirmationDenialReason denialReason,
        PowerControlPreviewDenialReason? previewDenialReason)
    {
        Preview = preview;
        Grant = grant;
        PreparedAtUtc = preparedAtUtc;
        ExpiresAtUtc = expiresAtUtc;
        DenialReason = denialReason;
        PreviewDenialReason = previewDenialReason;
    }

    public T? Preview { get; }
    public PowerControlConfirmationGrant? Grant { get; }
    public DateTimeOffset PreparedAtUtc { get; }
    public DateTimeOffset ExpiresAtUtc { get; }
    public PowerControlConfirmationDenialReason DenialReason { get; }
    public PowerControlPreviewDenialReason? PreviewDenialReason { get; }
    public bool IsReady =>
        Preview is not null
        && Grant is not null
        && DenialReason == PowerControlConfirmationDenialReason.None;

    internal static PowerControlConfirmationPreparation<T> Ready(
        T preview,
        PowerControlConfirmationGrant grant,
        DateTimeOffset preparedAtUtc,
        DateTimeOffset expiresAtUtc) =>
        new(preview, grant, preparedAtUtc, expiresAtUtc, PowerControlConfirmationDenialReason.None, null);

    internal static PowerControlConfirmationPreparation<T> Denied(
        PowerControlConfirmationDenialReason reason,
        PowerControlPreviewDenialReason? previewDenialReason = null) =>
        new(null, null, default, default, reason, previewDenialReason);
}

/// <summary>
/// Pure in-memory confirmation contract for read-only power previews. It validates initial and
/// fresh evidence through the existing preview builder and returns only an eligible confirmed
/// typed payload; it never calls a provider, executes a power operation, or claims success.
/// </summary>
public sealed class PowerControlConfirmationCoordinator
{
    private static readonly object RegistryGate = new();
    private static readonly ConditionalWeakTable<object, PreviewBinding> Bindings = new();

    private readonly object _lifecycleGate = new();
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Guid _coordinatorId = Guid.NewGuid();
    private object? _pendingPreview;

    public PowerControlConfirmationCoordinator(Func<DateTimeOffset>? utcNow = null)
    {
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
    }

    public PowerControlConfirmationPreparation<PowerPlanChangePreview> PreparePlanChange(
        PowerDiagnosticsSnapshot? diagnostics,
        PowerPlanCatalogRead? catalogRead,
        Guid selectedSchemeGuid)
    {
        lock (_lifecycleGate)
        {
            ReplacePendingLocked();
            var nowUtc = CurrentTimeUtc();
            if (nowUtc == default)
                return PowerControlConfirmationPreparation<PowerPlanChangePreview>.Denied(
                    PowerControlConfirmationDenialReason.ClockInvalid);

            var built = PowerControlPreviewBuilder.PreparePlanChange(
                diagnostics, catalogRead, selectedSchemeGuid, nowUtc);
            if (!built.IsReady || built.Preview is null)
                return PowerControlConfirmationPreparation<PowerPlanChangePreview>.Denied(
                    MapPreviewDenial(built.DenialReason, revalidating: false), built.DenialReason);

            var preparation = IssuePlan(built.Preview, nowUtc);
            if (preparation.IsReady)
                _pendingPreview = built.Preview;
            return preparation;
        }
    }

    public PowerControlConfirmationPreparation<PowerTimeoutChangePreview> PrepareTimeoutChange(
        PowerDiagnosticsSnapshot? diagnostics,
        PowerPlanCatalogRead? catalogRead,
        PowerSettingTarget target,
        PowerTimeout requestedTimeout)
    {
        lock (_lifecycleGate)
        {
            ReplacePendingLocked();
            var nowUtc = CurrentTimeUtc();
            if (nowUtc == default)
                return PowerControlConfirmationPreparation<PowerTimeoutChangePreview>.Denied(
                    PowerControlConfirmationDenialReason.ClockInvalid);

            var built = PowerControlPreviewBuilder.PrepareTimeoutChange(
                diagnostics, catalogRead, target, requestedTimeout, nowUtc);
            if (!built.IsReady || built.Preview is null)
                return PowerControlConfirmationPreparation<PowerTimeoutChangePreview>.Denied(
                    MapPreviewDenial(built.DenialReason, revalidating: false), built.DenialReason);

            var preparation = IssueTimeout(built.Preview, nowUtc);
            if (preparation.IsReady)
                _pendingPreview = built.Preview;
            return preparation;
        }
    }

    public PowerControlConfirmationPreparation<PowerPlanChangePreview> PreparePlanChange(
        PowerPlanChangePreview? preview)
    {
        lock (_lifecycleGate)
        {
            if (preview is null)
            {
                ReplacePendingLocked();
                return PowerControlConfirmationPreparation<PowerPlanChangePreview>.Denied(
                    PowerControlConfirmationDenialReason.MalformedRequest);
            }
            if (TryGetBinding(preview, out var existing) && existing is not null)
                return ExistingPreparation<PowerPlanChangePreview>(existing);

            ReplacePendingLocked();
            var nowUtc = CurrentTimeUtc();
            if (nowUtc == default)
                return PowerControlConfirmationPreparation<PowerPlanChangePreview>.Denied(
                    PowerControlConfirmationDenialReason.ClockInvalid);

            var preparation = IssuePlan(preview, nowUtc);
            if (preparation.IsReady)
                _pendingPreview = preview;
            return preparation;
        }
    }

    public PowerControlConfirmationPreparation<PowerTimeoutChangePreview> PrepareTimeoutChange(
        PowerTimeoutChangePreview? preview)
    {
        lock (_lifecycleGate)
        {
            if (preview is null)
            {
                ReplacePendingLocked();
                return PowerControlConfirmationPreparation<PowerTimeoutChangePreview>.Denied(
                    PowerControlConfirmationDenialReason.MalformedRequest);
            }
            if (TryGetBinding(preview, out var existing) && existing is not null)
                return ExistingPreparation<PowerTimeoutChangePreview>(existing);

            ReplacePendingLocked();
            var nowUtc = CurrentTimeUtc();
            if (nowUtc == default)
                return PowerControlConfirmationPreparation<PowerTimeoutChangePreview>.Denied(
                    PowerControlConfirmationDenialReason.ClockInvalid);

            var preparation = IssueTimeout(preview, nowUtc);
            if (preparation.IsReady)
                _pendingPreview = preview;
            return preparation;
        }
    }

    public PowerControlConfirmationResult ConfirmPlanChange(
        PowerControlConfirmationPreparation<PowerPlanChangePreview>? preparation,
        PowerDiagnosticsSnapshot? freshDiagnostics,
        PowerPlanCatalogRead? freshCatalogRead,
        Guid selectedSchemeGuid)
    {
        if (preparation is null)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.MalformedRequest);
        if (preparation.Preview is null || preparation.Grant is null)
            return PowerControlConfirmationResult.Denied(
                preparation.DenialReason == PowerControlConfirmationDenialReason.None
                    ? PowerControlConfirmationDenialReason.MalformedRequest
                    : preparation.DenialReason,
                preparation.PreviewDenialReason);
        return ConfirmPlanChange(
            preparation.Preview, preparation.Grant, freshDiagnostics, freshCatalogRead, selectedSchemeGuid);
    }

    public PowerControlConfirmationResult ConfirmPlanChange(
        PowerPlanChangePreview? preview,
        PowerControlConfirmationGrant? grant,
        PowerDiagnosticsSnapshot? freshDiagnostics,
        PowerPlanCatalogRead? freshCatalogRead,
        Guid selectedSchemeGuid)
    {
        lock (_lifecycleGate)
            return ConfirmPlanChangeCore(preview, grant, freshDiagnostics, freshCatalogRead, selectedSchemeGuid);
    }

    private PowerControlConfirmationResult ConfirmPlanChangeCore(
        PowerPlanChangePreview? preview,
        PowerControlConfirmationGrant? grant,
        PowerDiagnosticsSnapshot? freshDiagnostics,
        PowerPlanCatalogRead? freshCatalogRead,
        Guid selectedSchemeGuid)
    {
        var attempt = BeginAttempt(preview, grant, out var binding, out var nowUtc);
        if (attempt is not null)
            return attempt;
        if (selectedSchemeGuid != preview!.SelectedSchemeGuid)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.WrongOperation);

        var fresh = ValidateFreshEvidence(binding!, freshDiagnostics, freshCatalogRead);
        if (fresh is not null)
            return fresh;

        var built = PowerControlPreviewBuilder.PreparePlanChange(
            freshDiagnostics, freshCatalogRead, selectedSchemeGuid, nowUtc);
        if (!built.IsReady || built.Preview is null)
            return DeniedFromPreview(built.DenialReason, revalidating: true);

        var revalidated = built.Preview;
        var provenance = PowerControlPreviewIssuance.GetOrigin(revalidated)?.Provenance;
        if (provenance is null)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.PreviewDenied);
        if (provenance.IsSimulated)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.SimulatedEvidence);
        if (provenance.ServiceId != binding!.ServiceId)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.ConflictingProvenance);
        if (!EvidenceMatches(binding.Evidence, revalidated.Evidence)
            || preview.SelectedSchemeGuid != revalidated.SelectedSchemeGuid
            || preview.SelectedPlanName != revalidated.SelectedPlanName
            || preview.SelectedPlanKind != revalidated.SelectedPlanKind)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.EvidenceChanged);

        return ConfirmedPayload(binding, nowUtc, preview, null, revalidated.Evidence.ExpiresAtUtc);
    }

    public PowerControlConfirmationResult ConfirmTimeoutChange(
        PowerControlConfirmationPreparation<PowerTimeoutChangePreview>? preparation,
        PowerDiagnosticsSnapshot? freshDiagnostics,
        PowerPlanCatalogRead? freshCatalogRead,
        PowerSettingTarget target,
        PowerTimeout requestedTimeout) =>
        ConfirmTimeoutChange(
            preparation,
            freshDiagnostics,
            freshCatalogRead,
            target,
            preparation?.Preview?.CurrentTimeout ?? PowerTimeout.Unknown,
            requestedTimeout);

    public PowerControlConfirmationResult ConfirmTimeoutChange(
        PowerControlConfirmationPreparation<PowerTimeoutChangePreview>? preparation,
        PowerDiagnosticsSnapshot? freshDiagnostics,
        PowerPlanCatalogRead? freshCatalogRead,
        PowerSettingTarget target,
        PowerTimeout currentTimeout,
        PowerTimeout requestedTimeout)
    {
        if (preparation is null)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.MalformedRequest);
        if (preparation.Preview is null || preparation.Grant is null)
            return PowerControlConfirmationResult.Denied(
                preparation.DenialReason == PowerControlConfirmationDenialReason.None
                    ? PowerControlConfirmationDenialReason.MalformedRequest
                    : preparation.DenialReason,
                preparation.PreviewDenialReason);
        return ConfirmTimeoutChange(
            preparation.Preview,
            preparation.Grant,
            freshDiagnostics,
            freshCatalogRead,
            target,
            currentTimeout,
            requestedTimeout);
    }

    public PowerControlConfirmationResult ConfirmTimeoutChange(
        PowerTimeoutChangePreview? preview,
        PowerControlConfirmationGrant? grant,
        PowerDiagnosticsSnapshot? freshDiagnostics,
        PowerPlanCatalogRead? freshCatalogRead,
        PowerSettingTarget target,
        PowerTimeout requestedTimeout) =>
        ConfirmTimeoutChange(
            preview,
            grant,
            freshDiagnostics,
            freshCatalogRead,
            target,
            preview?.CurrentTimeout ?? PowerTimeout.Unknown,
            requestedTimeout);

    public PowerControlConfirmationResult ConfirmTimeoutChange(
        PowerTimeoutChangePreview? preview,
        PowerControlConfirmationGrant? grant,
        PowerDiagnosticsSnapshot? freshDiagnostics,
        PowerPlanCatalogRead? freshCatalogRead,
        PowerSettingTarget target,
        PowerTimeout currentTimeout,
        PowerTimeout requestedTimeout)
    {
        lock (_lifecycleGate)
            return ConfirmTimeoutChangeCore(preview, grant, freshDiagnostics, freshCatalogRead, target, currentTimeout, requestedTimeout);
    }

    private PowerControlConfirmationResult ConfirmTimeoutChangeCore(
        PowerTimeoutChangePreview? preview,
        PowerControlConfirmationGrant? grant,
        PowerDiagnosticsSnapshot? freshDiagnostics,
        PowerPlanCatalogRead? freshCatalogRead,
        PowerSettingTarget target,
        PowerTimeout currentTimeout,
        PowerTimeout requestedTimeout)
    {
        var attempt = BeginAttempt(preview, grant, out var binding, out var nowUtc);
        if (attempt is not null)
            return attempt;
        if (target != preview!.Target
            || currentTimeout != preview.CurrentTimeout
            || requestedTimeout != preview.RequestedTimeout)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.WrongOperation);

        var fresh = ValidateFreshEvidence(binding!, freshDiagnostics, freshCatalogRead);
        if (fresh is not null)
            return fresh;

        var built = PowerControlPreviewBuilder.PrepareTimeoutChange(
            freshDiagnostics, freshCatalogRead, target, requestedTimeout, nowUtc);
        if (!built.IsReady || built.Preview is null)
            return DeniedFromPreview(built.DenialReason, revalidating: true);

        var revalidated = built.Preview;
        var provenance = PowerControlPreviewIssuance.GetOrigin(revalidated)?.Provenance;
        if (provenance is null)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.PreviewDenied);
        if (provenance.IsSimulated)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.SimulatedEvidence);
        if (provenance.ServiceId != binding!.ServiceId)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.ConflictingProvenance);
        if (!EvidenceMatches(binding.Evidence, revalidated.Evidence)
            || preview.Target != revalidated.Target
            || preview.CurrentTimeout != revalidated.CurrentTimeout
            || preview.RequestedTimeout != revalidated.RequestedTimeout
            || preview.RequestedChoice != revalidated.RequestedChoice)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.EvidenceChanged);

        return ConfirmedPayload(binding, nowUtc, null, preview, revalidated.Evidence.ExpiresAtUtc);
    }

    public bool Cancel(PowerControlConfirmationPreparation<PowerPlanChangePreview>? preparation) =>
        preparation?.Preview is { } preview && Cancel(preview);

    public bool Cancel(PowerControlConfirmationPreparation<PowerTimeoutChangePreview>? preparation) =>
        preparation?.Preview is { } preview && Cancel(preview);

    public bool Cancel(PowerPlanChangePreview? preview) => CancelCore(preview);

    public bool Cancel(PowerTimeoutChangePreview? preview) => CancelCore(preview);

    private PowerControlConfirmationPreparation<PowerPlanChangePreview> IssuePlan(
        PowerPlanChangePreview preview,
        DateTimeOffset nowUtc)
    {
        var origin = PowerControlPreviewIssuance.GetOrigin(preview);
        if (origin is null)
            return PowerControlConfirmationPreparation<PowerPlanChangePreview>.Denied(
                PowerControlConfirmationDenialReason.PreviewNotIssued);
        if (!TryCreateBinding(preview, origin, preview.Evidence, nowUtc, out var binding, out var denial))
            return PowerControlConfirmationPreparation<PowerPlanChangePreview>.Denied(denial);

        return PowerControlConfirmationPreparation<PowerPlanChangePreview>.Ready(
            preview, binding!.Grant, nowUtc, binding.ExpiresAtUtc);
    }

    private PowerControlConfirmationPreparation<PowerTimeoutChangePreview> IssueTimeout(
        PowerTimeoutChangePreview preview,
        DateTimeOffset nowUtc)
    {
        var origin = PowerControlPreviewIssuance.GetOrigin(preview);
        if (origin is null)
            return PowerControlConfirmationPreparation<PowerTimeoutChangePreview>.Denied(
                PowerControlConfirmationDenialReason.PreviewNotIssued);
        if (!TryCreateBinding(preview, origin, preview.Evidence, nowUtc, out var binding, out var denial))
            return PowerControlConfirmationPreparation<PowerTimeoutChangePreview>.Denied(denial);

        return PowerControlConfirmationPreparation<PowerTimeoutChangePreview>.Ready(
            preview, binding!.Grant, nowUtc, binding.ExpiresAtUtc);
    }

    private bool TryCreateBinding(
        object preview,
        PowerControlPreviewOrigin origin,
        PowerControlEvidence? evidence,
        DateTimeOffset nowUtc,
        out PreviewBinding? binding,
        out PowerControlConfirmationDenialReason denial)
    {
        binding = null;
        denial = PowerControlConfirmationDenialReason.None;
        if (evidence is null)
        {
            denial = PowerControlConfirmationDenialReason.PreviewNotIssued;
            return false;
        }
        if (origin.Provenance.IsSimulated)
        {
            denial = PowerControlConfirmationDenialReason.SimulatedEvidence;
            return false;
        }
        if (nowUtc < evidence.PreparedAtUtc)
        {
            denial = PowerControlConfirmationDenialReason.ClockInvalid;
            return false;
        }
        if (evidence.ExpiresAtUtc == default || nowUtc >= evidence.ExpiresAtUtc)
        {
            denial = PowerControlConfirmationDenialReason.Expired;
            return false;
        }

        lock (RegistryGate)
        {
            if (Bindings.TryGetValue(preview, out _))
            {
                denial = PowerControlConfirmationDenialReason.GrantAlreadyIssued;
                return false;
            }
            binding = new PreviewBinding(_coordinatorId, preview, origin, evidence, nowUtc);
            Bindings.Add(preview, binding);
        }
        return true;
    }

    private PowerControlConfirmationResult? BeginAttempt(
        object? preview,
        PowerControlConfirmationGrant? grant,
        out PreviewBinding? binding,
        out DateTimeOffset nowUtc)
    {
        binding = null;
        nowUtc = default;
        if (preview is null)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.MalformedRequest);
        if (grant is null)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.GrantRequired);
        if (!TryGetBinding(preview, out binding) || binding is null)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.PreviewNotIssued);
        if (binding.CoordinatorId != _coordinatorId || grant.CoordinatorId != _coordinatorId)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.GrantNotIssued);
        if (!ReferenceEquals(grant, binding.Grant)
            || grant.PreviewReference != binding.Reference
            || !FixedTimeEquals(grant.Nonce, binding.Nonce)
            || grant.GrantedAtUtc != binding.GrantedAtUtc
            || grant.ExpiresAtUtc != binding.ExpiresAtUtc)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.GrantMismatch);

        nowUtc = CurrentTimeUtc();
        if (nowUtc == default)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.ClockInvalid);

        lock (binding.Gate)
        {
            if (binding.State == PreviewState.Canceled)
                return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.Canceled);
            if (binding.State == PreviewState.Replaced)
                return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.ReplacedPreview);
            if (binding.State == PreviewState.Consumed)
                return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.AlreadyConsumed);
            if (binding.State == PreviewState.Expired)
                return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.Expired);
            if (binding.State != PreviewState.Granted)
                return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.GrantNotIssued);
            if (nowUtc < binding.GrantedAtUtc || nowUtc < binding.Evidence.PreparedAtUtc)
                return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.ClockInvalid);
            if (nowUtc >= binding.ExpiresAtUtc)
            {
                binding.State = PreviewState.Expired;
                return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.Expired);
            }
            binding.State = PreviewState.Consumed;
        }

        if (ReferenceEquals(_pendingPreview, preview))
            _pendingPreview = null;
        return null;
    }

    private static PowerControlConfirmationResult? ValidateFreshEvidence(
        PreviewBinding binding,
        PowerDiagnosticsSnapshot? freshDiagnostics,
        PowerPlanCatalogRead? freshCatalogRead)
    {
        if (freshDiagnostics is null || freshCatalogRead is null)
            return PowerControlConfirmationResult.Denied(
                PowerControlConfirmationDenialReason.PreviewDenied,
                PowerControlPreviewDenialReason.MissingEvidence);
        if (freshDiagnostics.IsSimulated)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.SimulatedEvidence);

        var diagnosticsProvenance = freshDiagnostics.Provenance;
        var catalogProvenance = freshCatalogRead.Provenance;
        if (diagnosticsProvenance is null || catalogProvenance is null)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.MissingProvenance);
        if (diagnosticsProvenance.IsSimulated || catalogProvenance.IsSimulated || binding.Provenance.IsSimulated)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.SimulatedEvidence);
        if (diagnosticsProvenance.ServiceId != binding.ServiceId
            || catalogProvenance.ServiceId != binding.ServiceId)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.ConflictingProvenance);

        if (!PowerEvidenceProvenance.IsOriginal(freshDiagnostics))
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.ConflictingProvenance);

        var measuredAt = freshDiagnostics.MeasuredAtUtc.ToUniversalTime();
        var catalogAt = freshCatalogRead.CapturedAtUtc.ToUniversalTime();
        if (ReferenceEquals(freshDiagnostics, binding.Origin.Diagnostics)
            || ReferenceEquals(freshCatalogRead, binding.Origin.CatalogRead)
            || ReferenceEquals(diagnosticsProvenance, binding.Origin.Diagnostics.Provenance)
            || ReferenceEquals(catalogProvenance, binding.Origin.CatalogRead.Provenance)
            || measuredAt <= binding.Evidence.DiagnosticsMeasuredAtUtc
            || catalogAt <= binding.Evidence.CatalogCapturedAtUtc
            || measuredAt < binding.GrantedAtUtc
            || catalogAt < binding.GrantedAtUtc
            || diagnosticsProvenance.ReadStartedAtUtc is not { } diagnosticsStartedAt
            || catalogProvenance.ReadStartedAtUtc is not { } catalogStartedAt
            || diagnosticsStartedAt == default || catalogStartedAt == default
            || diagnosticsStartedAt < binding.GrantedAtUtc
            || catalogStartedAt < binding.GrantedAtUtc
            || diagnosticsStartedAt > measuredAt
            || catalogStartedAt > catalogAt
            || catalogStartedAt < measuredAt)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.EvidenceTimestampInvalid);

        if (!string.Equals(freshDiagnostics.DataSource, binding.Origin.Diagnostics.DataSource, StringComparison.Ordinal)
            || !string.Equals(freshDiagnostics.PowerPlan?.DataSource, binding.Origin.Diagnostics.PowerPlan.DataSource, StringComparison.Ordinal))
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.EvidenceChanged);
        return null;
    }

    private PowerControlConfirmationResult ConfirmedPayload(
        PreviewBinding binding,
        DateTimeOffset nowUtc,
        PowerPlanChangePreview? plan,
        PowerTimeoutChangePreview? timeout,
        DateTimeOffset revalidatedExpiresAtUtc)
    {
        var expiresAtUtc = binding.ExpiresAtUtc < revalidatedExpiresAtUtc
            ? binding.ExpiresAtUtc
            : revalidatedExpiresAtUtc;
        var completedAtUtc = CurrentTimeUtc();
        if (completedAtUtc < nowUtc)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.ClockInvalid);
        if (completedAtUtc >= expiresAtUtc)
            return PowerControlConfirmationResult.Denied(PowerControlConfirmationDenialReason.Expired);

        var payload = new PowerControlConfirmedPayload(
            plan is not null ? PowerControlConfirmedOperation.PlanChange : PowerControlConfirmedOperation.TimeoutChange,
            plan,
            timeout,
            plan?.SelectedSchemeGuid,
            timeout?.Target,
            timeout?.CurrentTimeout,
            timeout?.RequestedTimeout,
            timeout?.RequestedChoice,
            completedAtUtc,
            expiresAtUtc);
        return PowerControlConfirmationResult.Confirmed(payload);
    }

    private static bool EvidenceMatches(PowerControlEvidence original, PowerControlEvidence? revalidated) =>
        revalidated is not null
        && original.ActiveSchemeGuid == revalidated.ActiveSchemeGuid
        && original.ActivePlanName == revalidated.ActivePlanName
        && original.DataSource == revalidated.DataSource;

    private static PowerControlConfirmationResult DeniedFromPreview(
        PowerControlPreviewDenialReason? reason,
        bool revalidating) =>
        PowerControlConfirmationResult.Denied(MapPreviewDenial(reason, revalidating), reason);

    private static PowerControlConfirmationDenialReason MapPreviewDenial(
        PowerControlPreviewDenialReason? reason,
        bool revalidating)
    {
        if (reason is null)
            return PowerControlConfirmationDenialReason.PreviewDenied;
        if (revalidating && reason.Value is
            PowerControlPreviewDenialReason.NoChangeRequested
            or PowerControlPreviewDenialReason.ConflictingActivePlan
            or PowerControlPreviewDenialReason.SelectedPlanUnavailable
            or PowerControlPreviewDenialReason.InvalidTimeoutTarget
            or PowerControlPreviewDenialReason.BatteryEvidenceUnavailable
            or PowerControlPreviewDenialReason.TimeoutCurrentValueUnknown
            or PowerControlPreviewDenialReason.TimeoutChoiceUnsupported)
            return PowerControlConfirmationDenialReason.EvidenceChanged;

        return reason.Value switch
        {
            PowerControlPreviewDenialReason.MissingEvidence => PowerControlConfirmationDenialReason.MalformedRequest,
            PowerControlPreviewDenialReason.MissingProvenance => PowerControlConfirmationDenialReason.MissingProvenance,
            PowerControlPreviewDenialReason.SimulatedEvidence => PowerControlConfirmationDenialReason.SimulatedEvidence,
            PowerControlPreviewDenialReason.ConflictingProvenance => PowerControlConfirmationDenialReason.ConflictingProvenance,
            PowerControlPreviewDenialReason.EvidenceTimestampInvalid => PowerControlConfirmationDenialReason.EvidenceTimestampInvalid,
            PowerControlPreviewDenialReason.EvidenceStale => PowerControlConfirmationDenialReason.EvidenceStale,
            _ => PowerControlConfirmationDenialReason.PreviewDenied
        };
    }

    private PowerControlConfirmationPreparation<T> ExistingPreparation<T>(PreviewBinding existing)
        where T : class
    {
        if (existing.CoordinatorId != _coordinatorId)
            return PowerControlConfirmationPreparation<T>.Denied(PowerControlConfirmationDenialReason.GrantNotIssued);
        lock (existing.Gate)
        {
            var reason = existing.State switch
            {
                PreviewState.Consumed => PowerControlConfirmationDenialReason.AlreadyConsumed,
                PreviewState.Canceled => PowerControlConfirmationDenialReason.Canceled,
                PreviewState.Replaced => PowerControlConfirmationDenialReason.ReplacedPreview,
                PreviewState.Expired => PowerControlConfirmationDenialReason.Expired,
                _ => PowerControlConfirmationDenialReason.GrantAlreadyIssued
            };
            return PowerControlConfirmationPreparation<T>.Denied(reason);
        }
    }

    private void ReplacePendingLocked()
    {
        var previous = _pendingPreview;
        _pendingPreview = null;
        if (previous is null || !TryGetBinding(previous, out var binding) || binding is null)
            return;
        lock (binding.Gate)
        {
            if (binding.State == PreviewState.Granted)
                binding.State = PreviewState.Replaced;
        }
    }

    private bool CancelCore(object? preview)
    {
        if (preview is null)
            return false;
        lock (_lifecycleGate)
        {
            if (!TryGetBinding(preview, out var binding) || binding is null || binding.CoordinatorId != _coordinatorId)
                return false;
            lock (binding.Gate)
            {
                if (binding.State != PreviewState.Granted)
                    return false;
                binding.State = PreviewState.Canceled;
            }
            if (ReferenceEquals(_pendingPreview, preview))
                _pendingPreview = null;
            return true;
        }
    }

    private static bool TryGetBinding(object preview, out PreviewBinding? binding) =>
        Bindings.TryGetValue(preview, out binding);

    private DateTimeOffset CurrentTimeUtc() => _utcNow().ToUniversalTime();

    private static bool FixedTimeEquals(Guid left, Guid right)
    {
        Span<byte> leftBytes = stackalloc byte[16];
        Span<byte> rightBytes = stackalloc byte[16];
        return left.TryWriteBytes(leftBytes)
            && right.TryWriteBytes(rightBytes)
            && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private enum PreviewState
    {
        Granted,
        Consumed,
        Canceled,
        Replaced,
        Expired
    }

    private sealed class PreviewBinding
    {
        public PreviewBinding(
            Guid coordinatorId,
            object preview,
            PowerControlPreviewOrigin origin,
            PowerControlEvidence evidence,
            DateTimeOffset grantedAtUtc)
        {
            CoordinatorId = coordinatorId;
            Preview = preview;
            Origin = origin;
            Evidence = evidence;
            ServiceId = origin.Provenance.ServiceId;
            GrantedAtUtc = grantedAtUtc;
            ExpiresAtUtc = evidence.ExpiresAtUtc;
            Grant = new PowerControlConfirmationGrant(CoordinatorId, Reference, Nonce, GrantedAtUtc, ExpiresAtUtc);
        }

        public object Gate { get; } = new();
        public Guid CoordinatorId { get; }
        public object Preview { get; }
        public Guid Reference { get; } = Guid.NewGuid();
        public Guid Nonce { get; } = Guid.NewGuid();
        public Guid ServiceId { get; }
        public PowerControlPreviewOrigin Origin { get; }
        public PowerEvidenceProvenance Provenance => Origin.Provenance;
        public PowerControlEvidence Evidence { get; }
        public DateTimeOffset GrantedAtUtc { get; }
        public DateTimeOffset ExpiresAtUtc { get; }
        public PowerControlConfirmationGrant Grant { get; }
        public PreviewState State { get; set; } = PreviewState.Granted;
    }
}
