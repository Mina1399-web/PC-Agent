using System.Collections.Immutable;

namespace HostAgent.AutomationCenter;

public sealed record SimulationPreview(
    string PreviewId,
    RuleId RuleId,
    ActionId ActionId,
    TargetIdentity Target,
    string SnapshotId,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string EvidenceFingerprint,
    string ConfigurationFingerprint,
    ActionDescriptor ProposedAction,
    SimulatedActionParameters Parameters,
    bool IsSimulationOnly,
    string SimulationLabel)
{
    public bool IsValid(out string errorKey)
    {
        errorKey = string.Empty;
        if (string.IsNullOrWhiteSpace(PreviewId) || PreviewId.Length > 80 ||
            !Enum.IsDefined(RuleId) || !Enum.IsDefined(ActionId) ||
            Target is null || !Target.IsValid(out errorKey) ||
            string.IsNullOrWhiteSpace(SnapshotId) ||
            CreatedAtUtc == default || CreatedAtUtc.Offset != TimeSpan.Zero ||
            ExpiresAtUtc == default || ExpiresAtUtc.Offset != TimeSpan.Zero ||
            ExpiresAtUtc <= CreatedAtUtc ||
            string.IsNullOrWhiteSpace(EvidenceFingerprint) ||
            string.IsNullOrWhiteSpace(ConfigurationFingerprint) ||
            ProposedAction is null || ProposedAction.RuleId != RuleId || ProposedAction.ActionId != ActionId || !ProposedAction.IsSimulationOnly ||
            Parameters is null || !Parameters.IsValid(out errorKey) ||
            !IsSimulationOnly || SimulationLabel != AutomationConstants.SimulationLabel)
        {
            if (string.IsNullOrEmpty(errorKey))
            {
                errorKey = AutomationTextKeys.ValidationInvalidInput;
            }

            return false;
        }

        errorKey = string.Empty;
        return true;
    }
}

public sealed record PreviewCreationResult(
    bool Created,
    SimulationPreview? Preview,
    CandidateStatus CandidateStatus,
    BlockReason BlockReason,
    InsufficientReason InsufficientReason,
    CooldownReason CooldownReason,
    string ReasonKey)
{
    public static PreviewCreationResult Success(SimulationPreview preview) => new(
        Created: true,
        preview,
        CandidateStatus.Actionable,
        BlockReason.None,
        InsufficientReason.None,
        CooldownReason.None,
        AutomationTextKeys.ReasonActionable);

    public static PreviewCreationResult Rejected(RuleCandidate candidate) => new(
        Created: false,
        Preview: null,
        candidate.Status,
        candidate.BlockReason,
        candidate.InsufficientReason,
        candidate.CooldownReason,
        candidate.StatusReasonKey);
}

public sealed record SimulatedActionRequest(
    string PreviewId,
    RuleId RuleId,
    ActionId ActionId,
    TargetIdentity Target,
    string EvidenceSnapshotId,
    DateTimeOffset RequestedAtUtc,
    SimulatedActionParameters Parameters,
    bool IsSimulationOnly,
    string SimulationLabel)
{
    public bool IsValid(out string errorKey)
    {
        errorKey = string.Empty;
        if (string.IsNullOrWhiteSpace(PreviewId) || PreviewId.Length > 80 ||
            string.IsNullOrWhiteSpace(EvidenceSnapshotId) || EvidenceSnapshotId.Length > EvidenceSnapshot.MaxSnapshotIdLength ||
            !RuleCatalog.TryGet(RuleId, out var definition) || !definition.ExecutableSimulation || definition.ActionId != ActionId ||
            Target is null || !Target.IsValid(out errorKey) ||
            RequestedAtUtc == default || RequestedAtUtc.Offset != TimeSpan.Zero ||
            Parameters is null || !Parameters.IsValid(out errorKey) ||
            !IsSimulationOnly || SimulationLabel != AutomationConstants.SimulationLabel)
        {
            if (string.IsNullOrEmpty(errorKey))
            {
                errorKey = AutomationTextKeys.ValidationInvalidParameters;
            }

            return false;
        }

        errorKey = string.Empty;
        return true;
    }
}

public sealed record SimulatedActionResult(
    SimulationActionOutcome Outcome,
    SimulationResultCode ResultCode,
    string SummaryKey,
    DateTimeOffset CompletedAtUtc,
    bool IsSimulationOnly,
    bool SupportsReversibleRecovery)
{
    public bool IsValid(out string errorKey)
    {
        if (Outcome is SimulationActionOutcome.NotInvoked || !Enum.IsDefined(Outcome) ||
            !Enum.IsDefined(ResultCode) || string.IsNullOrWhiteSpace(SummaryKey) ||
            CompletedAtUtc == default || CompletedAtUtc.Offset != TimeSpan.Zero || !IsSimulationOnly)
        {
            errorKey = AutomationTextKeys.ValidationInvalidParameters;
            return false;
        }

        errorKey = string.Empty;
        return true;
    }
}

public sealed record SimulatedReadbackResult(
    ReadbackOutcome Outcome,
    ReadbackResultCode ResultCode,
    string SummaryKey,
    DateTimeOffset ReadAtUtc,
    bool IsSimulationOnly,
    bool ReversibleStateConfirmed,
    bool DiskSpaceFreedConfirmed)
{
    public bool IsValid(out string errorKey)
    {
        if (!Enum.IsDefined(Outcome) || !Enum.IsDefined(ResultCode) || string.IsNullOrWhiteSpace(SummaryKey) ||
            ReadAtUtc == default || ReadAtUtc.Offset != TimeSpan.Zero || !IsSimulationOnly)
        {
            errorKey = AutomationTextKeys.ValidationInvalidParameters;
            return false;
        }

        errorKey = string.Empty;
        return true;
    }
}

public sealed record SyntheticActionScript(
    SimulationActionOutcome ActionOutcome,
    ReadbackOutcome ReadbackOutcome,
    bool ReversibleStateConfirmed,
    bool DiskSpaceFreedConfirmed,
    TimeSpan Delay,
    string ActionSummaryKey,
    string ReadbackSummaryKey)
{
    public static SyntheticActionScript VerifiedSuccess(TimeSpan? delay = null) => new(
        SimulationActionOutcome.Succeeded,
        ReadbackOutcome.Verified,
        ReversibleStateConfirmed: true,
        DiskSpaceFreedConfirmed: false,
        delay ?? TimeSpan.FromMilliseconds(250),
        AutomationTextKeys.ActionResultCompleted,
        AutomationTextKeys.ReadbackVerified);

    public static SyntheticActionScript Failed(TimeSpan? delay = null) => new(
        SimulationActionOutcome.Failed,
        ReadbackOutcome.NotRequested,
        ReversibleStateConfirmed: false,
        DiskSpaceFreedConfirmed: false,
        delay ?? TimeSpan.FromMilliseconds(250),
        AutomationTextKeys.ActionResultFailed,
        AutomationTextKeys.ReadbackNotRequested);

    public static SyntheticActionScript Cancelled(TimeSpan? delay = null) => new(
        SimulationActionOutcome.Cancelled,
        ReadbackOutcome.NotRequested,
        ReversibleStateConfirmed: false,
        DiskSpaceFreedConfirmed: false,
        delay ?? TimeSpan.FromMilliseconds(250),
        AutomationTextKeys.ActionResultCancelled,
        AutomationTextKeys.ReadbackNotRequested);

    public static SyntheticActionScript Uncertain(TimeSpan? delay = null) => new(
        SimulationActionOutcome.Uncertain,
        ReadbackOutcome.NotRequested,
        ReversibleStateConfirmed: false,
        DiskSpaceFreedConfirmed: false,
        delay ?? TimeSpan.FromMilliseconds(250),
        AutomationTextKeys.ActionResultUncertain,
        AutomationTextKeys.ReadbackNotRequested);

    public static SyntheticActionScript ReadbackMismatch(TimeSpan? delay = null) => new(
        SimulationActionOutcome.Succeeded,
        ReadbackOutcome.Mismatch,
        ReversibleStateConfirmed: false,
        DiskSpaceFreedConfirmed: false,
        delay ?? TimeSpan.FromMilliseconds(250),
        AutomationTextKeys.ActionResultCompleted,
        AutomationTextKeys.ReadbackMismatch);

    public bool IsValid(out string errorKey)
    {
        if (Delay < TimeSpan.Zero || Delay > TimeSpan.FromSeconds(30) ||
            ActionOutcome is SimulationActionOutcome.NotInvoked || !Enum.IsDefined(ActionOutcome) ||
            !Enum.IsDefined(ReadbackOutcome) ||
            string.IsNullOrWhiteSpace(ActionSummaryKey) || string.IsNullOrWhiteSpace(ReadbackSummaryKey))
        {
            errorKey = AutomationTextKeys.ValidationInvalidScript;
            return false;
        }

        if (ActionOutcome == SimulationActionOutcome.Succeeded)
        {
            if (ReadbackOutcome is ReadbackOutcome.NotRequested)
            {
                errorKey = AutomationTextKeys.ValidationInvalidScript;
                return false;
            }
        }
        else if (ReadbackOutcome != ReadbackOutcome.NotRequested)
        {
            errorKey = AutomationTextKeys.ValidationInvalidScript;
            return false;
        }

        errorKey = string.Empty;
        return true;
    }
}

public sealed record SimulationProposal(
    RuleId RuleId,
    ActionId ActionId,
    string ActionNameKey,
    string DescriptionKey,
    SimulatedActionParameters Parameters,
    bool IsSimulationOnly,
    bool SupportsReversibleRecovery,
    bool FreesDiskSpace);

public sealed record SimulationConfirmation(
    bool Confirmed,
    DateTimeOffset? ConfirmedAtUtc,
    SimulationConfirmationSource Source,
    string ConfirmationKey);

public sealed record SimulationReceipt(
    string ReceiptId,
    string PreviewId,
    RuleId RuleId,
    ActionId ActionId,
    string TargetId,
    string TargetDisplayName,
    bool IsSimulationOnly,
    string SimulationLabel,
    DateTimeOffset PreviewCreatedAtUtc,
    DateTimeOffset? ConfirmedAtUtc,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    string EvidenceSnapshotId,
    ImmutableArray<EvidenceSummaryItem> EvidenceSummary,
    string ObservedSymptomKey,
    string PossibleCauseKey,
    CauseCertainty CauseCertainty,
    string CauseCertaintyKey,
    string ReasonKey,
    SimulationProposal Proposal,
    SimulationConfirmation Confirmation,
    SimulatedActionResult? ActionResult,
    SimulatedReadbackResult? ReadbackResult,
    SimulationReceiptOutcome Outcome,
    string OutcomeKey,
    string FailureKey,
    string NextStepKey,
    bool RequiresHumanEscalation,
    bool SupportsReversibleRecovery,
    bool ReversibleRecoveryVerified,
    bool FreesDiskSpace);
