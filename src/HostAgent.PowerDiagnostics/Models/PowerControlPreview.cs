using System.Runtime.CompilerServices;

namespace HostAgent.PowerDiagnostics.Models;

internal sealed record PowerControlPreviewOrigin(
    PowerDiagnosticsSnapshot Diagnostics,
    PowerPlanCatalogRead CatalogRead)
{
    internal PowerEvidenceProvenance Provenance => Diagnostics.Provenance!;
}

internal static class PowerControlPreviewIssuance
{
    private static readonly ConditionalWeakTable<PowerPlanChangePreview, PowerControlPreviewOrigin> IssuedPlans = new();
    private static readonly ConditionalWeakTable<PowerTimeoutChangePreview, PowerControlPreviewOrigin> IssuedTimeouts = new();

    internal static PowerPlanChangePreview Register(
        PowerPlanChangePreview preview,
        PowerDiagnosticsSnapshot diagnostics,
        PowerPlanCatalogRead catalogRead)
    {
        IssuedPlans.Add(preview, new PowerControlPreviewOrigin(diagnostics, catalogRead));
        return preview;
    }

    internal static PowerTimeoutChangePreview Register(
        PowerTimeoutChangePreview preview,
        PowerDiagnosticsSnapshot diagnostics,
        PowerPlanCatalogRead catalogRead)
    {
        IssuedTimeouts.Add(preview, new PowerControlPreviewOrigin(diagnostics, catalogRead));
        return preview;
    }

    internal static PowerControlPreviewOrigin? GetOrigin(PowerPlanChangePreview? preview) =>
        preview is not null && IssuedPlans.TryGetValue(preview, out var origin)
            ? origin
            : null;

    internal static PowerControlPreviewOrigin? GetOrigin(PowerTimeoutChangePreview? preview) =>
        preview is not null && IssuedTimeouts.TryGetValue(preview, out var origin)
            ? origin
            : null;
}

public sealed class PowerPlanCatalogRead
{
    public PowerPlanCatalogRead(PowerPlanCatalog catalog, DateTimeOffset capturedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        // Freeze the small provider-owned list so a later mutation cannot silently change
        // the evidence represented by this read. Oversized lists are replaced with empty invalid evidence for fail-closed
        // validation without allocating an additional copy.
        Catalog = catalog.Plans is { Count: <= 128 } plans
            ? catalog with { Plans = Array.AsReadOnly(plans.Take(129).ToArray()) }
            : catalog with { Plans = Array.Empty<PowerPlanOption>() };
        CapturedAtUtc = capturedAtUtc.ToUniversalTime();
    }

    internal PowerPlanCatalogRead(
        PowerPlanCatalog catalog,
        DateTimeOffset capturedAtUtc,
        PowerEvidenceProvenance provenance)
        : this(catalog, capturedAtUtc)
    {
        Provenance = provenance ?? throw new ArgumentNullException(nameof(provenance));
    }

    public PowerPlanCatalog Catalog { get; }
    public DateTimeOffset CapturedAtUtc { get; }
    internal PowerEvidenceProvenance? Provenance { get; }
}

public sealed record PowerControlEvidence(
    Guid ActiveSchemeGuid,
    string ActivePlanName,
    string DataSource,
    DateTimeOffset DiagnosticsMeasuredAtUtc,
    DateTimeOffset CatalogCapturedAtUtc,
    DateTimeOffset PreparedAtUtc,
    DateTimeOffset ExpiresAtUtc);

public sealed record PowerPlanChangePreview(
    PowerControlEvidence Evidence,
    Guid SelectedSchemeGuid,
    string SelectedPlanName,
    PowerPlanKind SelectedPlanKind,
    bool ConfirmationRequired = true);

public sealed record PowerTimeoutChangePreview(
    PowerControlEvidence Evidence,
    PowerSettingTarget Target,
    PowerTimeout CurrentTimeout,
    PowerTimeout RequestedTimeout,
    PowerTimeoutOption RequestedChoice,
    bool ConfirmationRequired = true);

public enum PowerControlPreviewDenialReason
{
    MissingEvidence,
    MissingProvenance,
    SimulatedEvidence,
    UnsuccessfulDiagnostics,
    IncompletePlanEvidence,
    UnsupportedPlanCatalog,
    InvalidPlanCatalog,
    ConflictingActivePlan,
    ConflictingProvenance,
    ConflictingDataSource,
    EvidenceTimestampInvalid,
    EvidenceStale,
    SelectedPlanUnavailable,
    NoChangeRequested,
    InvalidTimeoutTarget,
    BatteryEvidenceUnavailable,
    TimeoutCurrentValueUnknown,
    TimeoutChoiceUnsupported
}

public sealed record PowerControlPreviewResult<T>(
    T? Preview,
    PowerControlPreviewDenialReason? DenialReason)
    where T : class
{
    public bool IsReady => Preview is not null && DenialReason is null;

    public static PowerControlPreviewResult<T> Ready(T preview) =>
        new(preview ?? throw new ArgumentNullException(nameof(preview)), null);

    public static PowerControlPreviewResult<T> Denied(PowerControlPreviewDenialReason reason) =>
        new(null, reason);
}

/// <summary>
/// Builds read-only previews from one fresh diagnostics sample and a separately timestamped
/// plan-catalog read. It never calls a provider or performs a power operation.
/// </summary>
public static class PowerControlPreviewBuilder
{
    public static readonly TimeSpan MaximumEvidenceAge = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan PreviewLifetime = TimeSpan.FromSeconds(30);
    private const int MaximumPlanCount = 128;
    private const int MaximumPlanNameLength = 256;

    public static PowerControlPreviewResult<PowerPlanChangePreview> PreparePlanChange(
        PowerDiagnosticsSnapshot? diagnostics,
        PowerPlanCatalogRead? catalogRead,
        Guid selectedSchemeGuid,
        DateTimeOffset nowUtc)
    {
        var validation = ValidateEvidence(diagnostics, catalogRead, nowUtc);
        if (validation.DenialReason is { } denial)
            return PowerControlPreviewResult<PowerPlanChangePreview>.Denied(denial);

        var catalog = catalogRead!.Catalog;
        var selected = catalog.Plans.SingleOrDefault(plan => plan.Guid == selectedSchemeGuid);
        if (selected is null || selected.Guid == Guid.Empty)
            return PowerControlPreviewResult<PowerPlanChangePreview>.Denied(
                PowerControlPreviewDenialReason.SelectedPlanUnavailable);
        if (!PowerEvidenceProvenance.IsOriginal(diagnostics!))
            return PowerControlPreviewResult<PowerPlanChangePreview>.Denied(PowerControlPreviewDenialReason.ConflictingProvenance);
        if (selected.Guid == catalog.ActiveSchemeGuid)
            return PowerControlPreviewResult<PowerPlanChangePreview>.Denied(
                PowerControlPreviewDenialReason.NoChangeRequested);

        var preview = new PowerPlanChangePreview(
            validation.Evidence!, selected.Guid, selected.Name, selected.Kind);
        return PowerControlPreviewResult<PowerPlanChangePreview>.Ready(
            PowerControlPreviewIssuance.Register(preview, diagnostics!, catalogRead!));
    }

    public static PowerControlPreviewResult<PowerTimeoutChangePreview> PrepareTimeoutChange(
        PowerDiagnosticsSnapshot? diagnostics,
        PowerPlanCatalogRead? catalogRead,
        PowerSettingTarget target,
        PowerTimeout requestedTimeout,
        DateTimeOffset nowUtc)
    {
        var validation = ValidateEvidence(diagnostics, catalogRead, nowUtc);
        if (validation.DenialReason is { } denial)
            return PowerControlPreviewResult<PowerTimeoutChangePreview>.Denied(denial);
        if (!Enum.IsDefined(target))
            return PowerControlPreviewResult<PowerTimeoutChangePreview>.Denied(
                PowerControlPreviewDenialReason.InvalidTimeoutTarget);

        var choice = FindSupportedTimeoutChoice(requestedTimeout);
        if (choice is null)
            return PowerControlPreviewResult<PowerTimeoutChangePreview>.Denied(
                PowerControlPreviewDenialReason.TimeoutChoiceUnsupported);

        var current = GetCurrentTimeout(diagnostics!.PowerPlan, target);
        if (!IsValidObservedTimeout(current))
            return PowerControlPreviewResult<PowerTimeoutChangePreview>.Denied(
                PowerControlPreviewDenialReason.TimeoutCurrentValueUnknown);
        if (target is PowerSettingTarget.DcSleep or PowerSettingTarget.DcDisplay)
        {
            if (diagnostics.PowerSupply is not { Availability: DataAvailability.Available, BatteryPresent: true } || !string.IsNullOrWhiteSpace(diagnostics.PowerSupply.PartialReason))
                return PowerControlPreviewResult<PowerTimeoutChangePreview>.Denied(PowerControlPreviewDenialReason.BatteryEvidenceUnavailable);
        }
        if (!PowerEvidenceProvenance.IsOriginal(diagnostics))
            return PowerControlPreviewResult<PowerTimeoutChangePreview>.Denied(PowerControlPreviewDenialReason.ConflictingProvenance);
        if (current == requestedTimeout)
            return PowerControlPreviewResult<PowerTimeoutChangePreview>.Denied(
                PowerControlPreviewDenialReason.NoChangeRequested);

        var preview = new PowerTimeoutChangePreview(
            validation.Evidence!, target, current, requestedTimeout, choice);
        return PowerControlPreviewResult<PowerTimeoutChangePreview>.Ready(
            PowerControlPreviewIssuance.Register(preview, diagnostics!, catalogRead!));
    }

    private static ValidationResult ValidateEvidence(
        PowerDiagnosticsSnapshot? diagnostics,
        PowerPlanCatalogRead? catalogRead,
        DateTimeOffset nowUtc)
    {
        if (diagnostics is null || catalogRead is null)
            return ValidationResult.Denied(PowerControlPreviewDenialReason.MissingEvidence);
        var provenance = diagnostics.Provenance;
        var catalogProvenance = catalogRead.Provenance;
        if (provenance is null || catalogProvenance is null)
            return ValidationResult.Denied(PowerControlPreviewDenialReason.MissingProvenance);
        if (diagnostics.IsSimulated || provenance.IsSimulated || catalogProvenance.IsSimulated)
            return ValidationResult.Denied(PowerControlPreviewDenialReason.SimulatedEvidence);
        if (provenance.ServiceId != catalogProvenance.ServiceId)
            return ValidationResult.Denied(PowerControlPreviewDenialReason.ConflictingProvenance);
        if (diagnostics.RunState != DiagnosticsRunState.Succeeded || !string.IsNullOrWhiteSpace(diagnostics.ErrorCode) || !string.IsNullOrWhiteSpace(diagnostics.ErrorMessage))
            return ValidationResult.Denied(PowerControlPreviewDenialReason.UnsuccessfulDiagnostics);
        if (diagnostics.PowerPlan is null
            || diagnostics.PowerPlan.Availability != DataAvailability.Available
            || !string.IsNullOrWhiteSpace(diagnostics.PowerPlan.PartialReason) || diagnostics.PowerPlan.Issues is not { Count: 0 }
            || diagnostics.PowerPlan.SchemeGuid is null
            || diagnostics.PowerPlan.SchemeGuid == Guid.Empty)
            return ValidationResult.Denied(PowerControlPreviewDenialReason.IncompletePlanEvidence);

        var catalog = catalogRead.Catalog;
        if (catalog.Availability != DataAvailability.Available
            || catalog.FailureCode is not null)
            return ValidationResult.Denied(PowerControlPreviewDenialReason.UnsupportedPlanCatalog);
        if (catalog.Plans is null || catalog.Plans.Count is < 1 or > MaximumPlanCount
            || catalog.ActiveSchemeGuid is null || catalog.ActiveSchemeGuid == Guid.Empty)
            return ValidationResult.Denied(PowerControlPreviewDenialReason.InvalidPlanCatalog);

        var seen = new HashSet<Guid>();
        var activeCount = 0;
        PowerPlanOption? activePlan = null;
        foreach (var plan in catalog.Plans)
        {
            if (plan is null || plan.Guid == Guid.Empty || !seen.Add(plan.Guid)
                || string.IsNullOrWhiteSpace(plan.Name) || plan.Name.Length > MaximumPlanNameLength
                || !Enum.IsDefined(plan.Kind))
                return ValidationResult.Denied(PowerControlPreviewDenialReason.InvalidPlanCatalog);
            if (plan.IsActive)
            {
                activeCount++;
                activePlan = plan;
            }
        }
        if (activeCount != 1 || activePlan?.Guid != catalog.ActiveSchemeGuid)
            return ValidationResult.Denied(PowerControlPreviewDenialReason.InvalidPlanCatalog);
        if (diagnostics.PowerPlan.SchemeGuid != catalog.ActiveSchemeGuid)
            return ValidationResult.Denied(PowerControlPreviewDenialReason.ConflictingActivePlan);
        if (string.IsNullOrWhiteSpace(diagnostics.DataSource)
            || string.IsNullOrWhiteSpace(diagnostics.PowerPlan.DataSource)
            || string.IsNullOrWhiteSpace(catalog.DataSource))
            return ValidationResult.Denied(PowerControlPreviewDenialReason.ConflictingDataSource);

        var measuredAt = diagnostics.MeasuredAtUtc.ToUniversalTime();
        var catalogAt = catalogRead.CapturedAtUtc.ToUniversalTime();
        var now = nowUtc.ToUniversalTime();
        if (measuredAt == default || catalogAt == default || now == default)
            return ValidationResult.Denied(PowerControlPreviewDenialReason.EvidenceTimestampInvalid);
        if (now > DateTimeOffset.MaxValue - PreviewLifetime)
            return ValidationResult.Denied(PowerControlPreviewDenialReason.EvidenceTimestampInvalid);
        if (measuredAt > catalogAt || catalogAt > now)
            return ValidationResult.Denied(PowerControlPreviewDenialReason.EvidenceTimestampInvalid);
        if (now - measuredAt >= MaximumEvidenceAge || now - catalogAt >= MaximumEvidenceAge)
            return ValidationResult.Denied(PowerControlPreviewDenialReason.EvidenceStale);

        var evidence = new PowerControlEvidence(
            catalog.ActiveSchemeGuid.Value, activePlan.Name, catalog.DataSource,
            measuredAt, catalogAt, now, measuredAt.Add(MaximumEvidenceAge));
        return ValidationResult.Valid(evidence);
    }

    private static PowerTimeout GetCurrentTimeout(PowerPlanSnapshot plan, PowerSettingTarget target) =>
        target switch
        {
            PowerSettingTarget.AcSleep => plan.AcSleepTimeout,
            PowerSettingTarget.DcSleep => plan.DcSleepTimeout,
            PowerSettingTarget.AcDisplay => plan.AcDisplayTimeout,
            PowerSettingTarget.DcDisplay => plan.DcDisplayTimeout,
            _ => PowerTimeout.Unknown
        };

    private static bool IsValidObservedTimeout(PowerTimeout timeout) => timeout.Kind switch
    {
        PowerTimeoutKind.Never => timeout.Duration == TimeSpan.Zero,
        PowerTimeoutKind.Timed => timeout.Duration is { } duration
            && duration > TimeSpan.Zero
            && duration <= TimeSpan.FromMinutes(PowerControlOptions.MaxTimeoutMinutes)
            && duration.Ticks % TimeSpan.TicksPerSecond == 0,
        _ => false
    };

    private static PowerTimeoutOption? FindSupportedTimeoutChoice(PowerTimeout timeout)
    {
        if (timeout.Kind == PowerTimeoutKind.Never && timeout.Duration == TimeSpan.Zero)
            return PowerControlOptions.TimeoutChoices.SingleOrDefault(choice => choice.IsNever);
        if (timeout.Kind != PowerTimeoutKind.Timed || timeout.Duration is not { } duration
            || duration <= TimeSpan.Zero
            || duration > TimeSpan.FromMinutes(PowerControlOptions.MaxTimeoutMinutes)
            || duration.Ticks % TimeSpan.TicksPerMinute != 0)
            return null;

        var minutes = checked((int)duration.TotalMinutes);
        return PowerControlOptions.TimeoutChoices.SingleOrDefault(
            choice => !choice.IsNever && choice.Minutes == minutes);
    }

    private sealed record ValidationResult(
        PowerControlEvidence? Evidence,
        PowerControlPreviewDenialReason? DenialReason)
    {
        public static ValidationResult Valid(PowerControlEvidence evidence) => new(evidence, null);
        public static ValidationResult Denied(PowerControlPreviewDenialReason reason) => new(null, reason);
    }
}
