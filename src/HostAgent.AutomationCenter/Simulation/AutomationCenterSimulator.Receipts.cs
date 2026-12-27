namespace HostAgent.AutomationCenter;

public sealed partial class AutomationCenterSimulator
{
    private SimulationReceipt Reject(
        SimulationPreview preview,
        EvidenceSnapshot? snapshot,
        RuleConfigurationSet? configurations,
        DateTimeOffset nowUtc,
        bool userConfirmed,
        DateTimeOffset? confirmedAtUtc,
        SimulationReceiptOutcome outcome,
        string reasonKey,
        string nextStepKey,
        bool requiresHumanEscalation) =>
        CreateReceipt(
            preview,
            snapshot,
            configurations,
            nowUtc,
            confirmedAtUtc,
            nowUtc,
            nowUtc,
            userConfirmed,
            outcome,
            reasonKey,
            actionResult: null,
            readbackResult: null,
            failureKey: reasonKey,
            nextStepKey,
            requiresHumanEscalation,
            reversibleRecoveryVerified: false);

    private SimulationReceipt CreateReceipt(
        SimulationPreview preview,
        EvidenceSnapshot? snapshot,
        RuleConfigurationSet? configurations,
        DateTimeOffset nowUtc,
        DateTimeOffset? confirmedAtUtc,
        DateTimeOffset startedAtUtc,
        DateTimeOffset completedAtUtc,
        bool userConfirmed,
        SimulationReceiptOutcome outcome,
        string reasonKey,
        SimulatedActionResult? actionResult,
        SimulatedReadbackResult? readbackResult,
        string failureKey,
        string nextStepKey,
        bool requiresHumanEscalation,
        bool reversibleRecoveryVerified)
    {
        var definition = ResolveDefinition(preview.RuleId);
        var parameters = ResolveParameters(preview, snapshot, definition);
        var authoritativeTarget = snapshot?.Target is { } snapshotTarget && snapshotTarget.IsValid(out _)
            ? snapshotTarget
            : preview.Target;
        var targetId = authoritativeTarget?.Id ?? string.Empty;
        var displayName = authoritativeTarget?.DisplayName ?? string.Empty;
        var previewCreatedAt = preview.CreatedAtUtc != default && preview.CreatedAtUtc.Offset == TimeSpan.Zero ? preview.CreatedAtUtc : nowUtc;
        var evidenceSummary = EvidenceRules.BuildSummary(snapshot, GetBestKnownMaxAge(configurations), nowUtc);
        var confirmationSource = userConfirmed ? SimulationConfirmationSource.SyntheticUser : SimulationConfirmationSource.None;
        var receipt = new SimulationReceipt(
            ReceiptId: Guid.NewGuid().ToString("N"),
            PreviewId: preview.PreviewId ?? string.Empty,
            definition.RuleId,
            definition.ActionId,
            targetId,
            displayName,
            IsSimulationOnly: true,
            SimulationLabel: AutomationConstants.SimulationLabel,
            previewCreatedAt,
            ConfirmedAtUtc: userConfirmed ? confirmedAtUtc ?? nowUtc : null,
            startedAtUtc,
            completedAtUtc,
            EvidenceSnapshotId: snapshot?.SnapshotId ?? string.Empty,
            evidenceSummary,
            definition.ObservedSymptomKey,
            definition.PossibleCauseKey,
            CauseCertainty.InferenceOnly,
            AutomationTextKeys.CauseCertainty(CauseCertainty.InferenceOnly),
            string.IsNullOrWhiteSpace(reasonKey) ? AutomationTextKeys.ValidationInvalidInput : reasonKey,
            new SimulationProposal(
                definition.RuleId,
                definition.ActionId,
                definition.ActionNameKey,
                definition.ActionDescriptionKey,
                parameters,
                IsSimulationOnly: true,
                definition.SupportsReversibleRecovery,
                definition.FreesDiskSpace),
            new SimulationConfirmation(
                userConfirmed,
                userConfirmed ? confirmedAtUtc ?? nowUtc : null,
                confirmationSource,
                AutomationTextKeys.SimulationConfirmationSource(confirmationSource)),
            actionResult,
            readbackResult,
            outcome,
            AutomationTextKeys.SimulationReceiptOutcome(outcome),
            string.IsNullOrWhiteSpace(failureKey) ? AutomationTextKeys.None : failureKey,
            string.IsNullOrWhiteSpace(nextStepKey) ? AutomationTextKeys.NextStepReviewAndRetry : nextStepKey,
            requiresHumanEscalation,
            definition.SupportsReversibleRecovery,
            reversibleRecoveryVerified,
            definition.FreesDiskSpace);

        _history.Add(receipt);
        return receipt;
    }

    private static (SimulationReceiptOutcome Outcome, string ReasonKey, string NextStepKey) MapNonActionable(RuleCandidate candidate)
    {
        if (candidate.Status == CandidateStatus.Cooldown)
        {
            return (SimulationReceiptOutcome.Cooldown, candidate.StatusReasonKey, AutomationTextKeys.NextStepWaitForCooldown);
        }

        return candidate.BlockReason switch
        {
            BlockReason.RuleDisabled => (SimulationReceiptOutcome.RuleDisabled, candidate.StatusReasonKey, AutomationTextKeys.NextStepEnableRule),
            BlockReason.KillSwitchActive => (SimulationReceiptOutcome.KillSwitchActive, candidate.StatusReasonKey, AutomationTextKeys.NextStepDisableKillSwitch),
            BlockReason.TargetOverlap => (SimulationReceiptOutcome.TargetOverlap, candidate.StatusReasonKey, AutomationTextKeys.NextStepWaitForCooldown),
            BlockReason.HumanEscalationRequired => (SimulationReceiptOutcome.HumanEscalationRequired, candidate.StatusReasonKey, AutomationTextKeys.NextStepHumanEscalation),
            BlockReason.LedgerCapacityExhausted => (SimulationReceiptOutcome.HumanEscalationRequired, candidate.StatusReasonKey, AutomationTextKeys.NextStepHumanEscalation),
            _ => (SimulationReceiptOutcome.PreviewMismatch, candidate.StatusReasonKey, AutomationTextKeys.NextStepRecreatePreview)
        };
    }

    private static SimulatedActionParameters? BuildParameters(RuleDefinition definition, EvidenceSnapshot snapshot)
    {
        return definition.RuleId switch
        {
            RuleId.LowFreeSpaceMaintenancePreview when TryGetNumber(snapshot, EvidenceType.FreeSpacePercent, out var freeSpace) && TryGetNumber(snapshot, EvidenceType.TempFootprintBytes, out var tempBytes) => SimulatedActionParameters.ForLowFreeSpace(freeSpace, tempBytes),
            RuleId.ReversibleSyntheticCacheReset when TryGetNumber(snapshot, EvidenceType.CacheStalenessMinutes, out var staleness) && TryGetNumber(snapshot, EvidenceType.CacheSizeMegabytes, out var cacheSize) => SimulatedActionParameters.ForCacheReset(staleness, cacheSize),
            _ => null
        };
    }

    private static bool TryGetNumber(EvidenceSnapshot snapshot, EvidenceType type, out double value)
    {
        var item = EvidenceRules.Find(snapshot, type);
        if (item?.NumericValue is { } numeric)
        {
            value = numeric;
            return true;
        }

        value = 0;
        return false;
    }

    private static RuleDefinition ResolveDefinition(RuleId ruleId) =>
        RuleCatalog.TryGet(ruleId, out var definition)
            ? definition
            : RuleCatalog.Get(RuleId.LowFreeSpaceMaintenancePreview);

    private static SimulatedActionParameters ResolveParameters(SimulationPreview preview, EvidenceSnapshot? snapshot, RuleDefinition definition)
    {
        if (snapshot is not null && BuildParameters(definition, snapshot) is { } authoritative && authoritative.IsValid(out _))
        {
            return authoritative;
        }

        var expectedProfile = definition.RuleId == RuleId.ReversibleSyntheticCacheReset
            ? ActionParameterProfile.SyntheticCacheReset
            : ActionParameterProfile.LowFreeSpaceTempPreview;

        if (preview.Parameters is not null && preview.Parameters.IsValid(out _) && preview.Parameters.Profile == expectedProfile)
        {
            return preview.Parameters;
        }

        return expectedProfile == ActionParameterProfile.SyntheticCacheReset
            ? SimulatedActionParameters.ForCacheReset(0, 0)
            : SimulatedActionParameters.ForLowFreeSpace(0, 0);
    }

    private static TimeSpan GetBestKnownMaxAge(RuleConfigurationSet? configurations)
    {
        if (configurations?.Configurations is { IsDefault: false } values)
        {
            foreach (var configuration in values)
            {
                if (configuration is not null && configuration.MaxEvidenceAge >= TimeSpan.FromMinutes(1) && configuration.MaxEvidenceAge <= TimeSpan.FromMinutes(60))
                {
                    return configuration.MaxEvidenceAge;
                }
            }
        }

        return TimeSpan.FromMinutes(5);
    }
}
