using System.Collections.Immutable;

namespace HostAgent.AutomationCenter;

public sealed class RuleEvaluator
{
    private readonly IClock _clock;

    public RuleEvaluator(IClock clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
    }

    public EvaluationReport Evaluate(
        EvidenceSnapshot? snapshot,
        RuleConfigurationSet? configurations,
        ExecutionLedger? ledger,
        bool killSwitchActive)
    {
        var nowUtc = _clock.UtcNow;

        if (configurations is null)
        {
            return BuildInvalidReport(snapshot, configurations, nowUtc, killSwitchActive, BlockReason.InvalidInput, AutomationTextKeys.ValidationInvalidRuleConfig);
        }

        if (!configurations.IsValid(out var configurationError))
        {
            return BuildInvalidReport(snapshot, configurations, nowUtc, killSwitchActive, BlockReason.InvalidInput, configurationError);
        }

        if (snapshot is null)
        {
            return BuildInvalidReport(snapshot, configurations, nowUtc, killSwitchActive, BlockReason.InvalidInput, AutomationTextKeys.ValidationInvalidSnapshot);
        }

        if (!snapshot.IsValid(out var snapshotBlockReason, out var snapshotError))
        {
            return BuildInvalidReport(snapshot, configurations, nowUtc, killSwitchActive, snapshotBlockReason, snapshotError);
        }

        if (EvidenceRules.HasConflict(snapshot, out _))
        {
            return BuildInvalidReport(snapshot, configurations, nowUtc, killSwitchActive, BlockReason.ConflictingEvidence, AutomationTextKeys.BlockReason(BlockReason.ConflictingEvidence));
        }

        var candidates = ImmutableArray.CreateBuilder<RuleCandidate>(RuleCatalog.RuleIds.Count);
        foreach (var definition in RuleCatalog.All)
        {
            var configuration = configurations.Get(definition.RuleId);
            candidates.Add(EvaluateRule(snapshot, configuration, ledger, killSwitchActive, definition, nowUtc));
        }

        return new EvaluationReport(
            snapshot.SnapshotId,
            snapshot.Target,
            nowUtc,
            IsSimulationOnly: true,
            InputValid: true,
            InputErrorKey: null,
            killSwitchActive,
            candidates.ToImmutable());
    }

    private static RuleCandidate EvaluateRule(
        EvidenceSnapshot snapshot,
        RuleConfiguration configuration,
        ExecutionLedger? ledger,
        bool killSwitchActive,
        RuleDefinition definition,
        DateTimeOffset nowUtc)
    {
        var evidence = BuildEvidenceSummary(snapshot, configuration.MaxEvidenceAge, nowUtc);

        if (snapshot.Target.Kind != definition.ExpectedTargetKind)
        {
            return BuildCandidate(
                definition,
                configuration.Enabled,
                CandidateStatus.Blocked,
                BlockReason.TargetKindMismatch,
                InsufficientReason.None,
                CooldownReason.None,
                canExecuteSimulation: false,
                definition.ObservedSymptomKey,
                definition.PossibleCauseKey,
                AutomationTextKeys.CandidateBlockedNecessity,
                AutomationTextKeys.CandidateBlockedExpected,
                AutomationTextKeys.CandidateBlockedImpact,
                AutomationTextKeys.CandidateBlockedPrereq,
                AutomationTextKeys.CandidateBlockedVerification,
                AutomationTextKeys.BlockReason(BlockReason.TargetKindMismatch),
                evidence,
                ImmutableArray<EvidenceType>.Empty,
                proposedAction: null,
                snapshot,
                nowUtc);
        }

        foreach (var riskType in definition.RiskEvidence)
        {
            var riskItem = EvidenceRules.Find(snapshot, riskType);
            if (riskItem is not null && EvidenceRules.IsRiskPresent(riskItem))
            {
                var riskBlockReason = EvidenceRules.GetRiskBlockReason(riskType);
                return BuildCandidate(
                    definition,
                    configuration.Enabled,
                    CandidateStatus.Blocked,
                    riskBlockReason,
                    InsufficientReason.None,
                    CooldownReason.None,
                    canExecuteSimulation: false,
                    definition.ObservedSymptomKey,
                    definition.PossibleCauseKey,
                    AutomationTextKeys.CandidateBlockedNecessity,
                    AutomationTextKeys.CandidateBlockedExpected,
                    AutomationTextKeys.CandidateBlockedImpact,
                    AutomationTextKeys.CandidateBlockedPrereq,
                    AutomationTextKeys.CandidateBlockedVerification,
                    AutomationTextKeys.BlockReason(riskBlockReason),
                    evidence,
                    ImmutableArray<EvidenceType>.Empty,
                    proposedAction: null,
                    snapshot,
                    nowUtc);
            }
        }

        var insufficient = FindInsufficientEvidence(snapshot, configuration, definition, nowUtc, out var missingEvidence);
        if (insufficient != InsufficientReason.None)
        {
            return BuildCandidate(
                definition,
                configuration.Enabled,
                CandidateStatus.InsufficientEvidence,
                BlockReason.None,
                insufficient,
                CooldownReason.None,
                canExecuteSimulation: false,
                definition.ObservedSymptomKey,
                AutomationTextKeys.CandidateInsufficientCause,
                AutomationTextKeys.CandidateInsufficientNecessity,
                AutomationTextKeys.CandidateInsufficientExpected,
                AutomationTextKeys.CandidateInsufficientImpact,
                AutomationTextKeys.CandidateInsufficientPrereq,
                AutomationTextKeys.CandidateInsufficientVerification,
                AutomationTextKeys.InsufficientReason(insufficient),
                evidence,
                missingEvidence,
                proposedAction: null,
                snapshot,
                nowUtc);
        }

        return definition.RuleId switch
        {
            RuleId.LowFreeSpaceMaintenancePreview => EvaluateLowFreeSpace(snapshot, configuration, ledger, killSwitchActive, definition, evidence, nowUtc),
            RuleId.SustainedCpuLoadGuidance => EvaluateSustainedCpu(snapshot, configuration, ledger, killSwitchActive, definition, evidence, nowUtc),
            RuleId.ReversibleSyntheticCacheReset => EvaluateSyntheticCache(snapshot, configuration, ledger, killSwitchActive, definition, evidence, nowUtc),
            _ => BuildCandidate(
                definition,
                configuration.Enabled,
                CandidateStatus.Blocked,
                BlockReason.InvalidInput,
                InsufficientReason.None,
                CooldownReason.None,
                canExecuteSimulation: false,
                definition.ObservedSymptomKey,
                AutomationTextKeys.CandidateBlockedCause,
                AutomationTextKeys.CandidateBlockedNecessity,
                AutomationTextKeys.CandidateBlockedExpected,
                AutomationTextKeys.CandidateBlockedImpact,
                AutomationTextKeys.CandidateBlockedPrereq,
                AutomationTextKeys.CandidateBlockedVerification,
                AutomationTextKeys.ValidationUnsupportedRule,
                evidence,
                ImmutableArray<EvidenceType>.Empty,
                proposedAction: null,
                snapshot,
                nowUtc)
        };
    }

    private static RuleCandidate EvaluateLowFreeSpace(
        EvidenceSnapshot snapshot,
        RuleConfiguration configuration,
        ExecutionLedger? ledger,
        bool killSwitchActive,
        RuleDefinition definition,
        ImmutableArray<EvidenceSummaryItem> evidence,
        DateTimeOffset nowUtc)
    {
        var freeSpace = GetNumber(snapshot, EvidenceType.FreeSpacePercent);
        var temperature = GetNumber(snapshot, EvidenceType.TemperatureCelsius);
        var tempFootprint = GetNumber(snapshot, EvidenceType.TempFootprintBytes);
        var reversible = GetBoolean(snapshot, EvidenceType.ReversibleCapability);
        var proposal = definition.ToActionDescriptor();

        if (freeSpace >= configuration.PrimaryThreshold)
        {
            return BuildHealthyCandidate(definition, configuration, evidence, snapshot, nowUtc);
        }

        if (tempFootprint <= 0 || temperature > configuration.SecondaryThreshold)
        {
            return BuildGuardBlockedCandidate(definition, configuration, evidence, snapshot, nowUtc);
        }

        if (!reversible)
        {
            return BuildUnsupportedCandidate(definition, configuration, evidence, snapshot, nowUtc);
        }

        return FinalizeExecutableRule(definition, configuration, ledger, killSwitchActive, proposal, evidence, snapshot, nowUtc);
    }

    private static RuleCandidate EvaluateSustainedCpu(
        EvidenceSnapshot snapshot,
        RuleConfiguration configuration,
        ExecutionLedger? ledger,
        bool killSwitchActive,
        RuleDefinition definition,
        ImmutableArray<EvidenceSummaryItem> evidence,
        DateTimeOffset nowUtc)
    {
        _ = ledger;
        var cpuLoad = GetNumber(snapshot, EvidenceType.CpuLoadPercent);
        var sustainedSeconds = GetNumber(snapshot, EvidenceType.CpuSustainedSeconds);
        var proposal = definition.ToActionDescriptor();

        if (cpuLoad < configuration.PrimaryThreshold || sustainedSeconds < configuration.SecondaryThreshold)
        {
            return BuildHealthyCandidate(definition, configuration, evidence, snapshot, nowUtc);
        }

        if (killSwitchActive)
        {
            return BuildBlockedWithProposal(definition, configuration, BlockReason.KillSwitchActive, proposal, evidence, snapshot, nowUtc);
        }

        if (!configuration.Enabled)
        {
            return BuildBlockedWithProposal(definition, configuration, BlockReason.RuleDisabled, proposal, evidence, snapshot, nowUtc);
        }

        return BuildCandidate(
            definition,
            configuration.Enabled,
            CandidateStatus.Informational,
            BlockReason.None,
            InsufficientReason.None,
            CooldownReason.None,
            canExecuteSimulation: false,
            definition.ObservedSymptomKey,
            definition.PossibleCauseKey,
            definition.NecessityKey,
            definition.ExpectedOutcomeKey,
            definition.ImpactRiskKey,
            definition.PrerequisitesKey,
            definition.VerificationPlanKey,
            AutomationTextKeys.ReasonInformational,
            evidence,
            ImmutableArray<EvidenceType>.Empty,
            proposal,
            snapshot,
            nowUtc);
    }

    private static RuleCandidate EvaluateSyntheticCache(
        EvidenceSnapshot snapshot,
        RuleConfiguration configuration,
        ExecutionLedger? ledger,
        bool killSwitchActive,
        RuleDefinition definition,
        ImmutableArray<EvidenceSummaryItem> evidence,
        DateTimeOffset nowUtc)
    {
        var staleness = GetNumber(snapshot, EvidenceType.CacheStalenessMinutes);
        var cacheSize = GetNumber(snapshot, EvidenceType.CacheSizeMegabytes);
        var reversible = GetBoolean(snapshot, EvidenceType.ReversibleCapability);
        var proposal = definition.ToActionDescriptor();

        if (staleness < configuration.PrimaryThreshold || cacheSize < configuration.SecondaryThreshold)
        {
            return BuildHealthyCandidate(definition, configuration, evidence, snapshot, nowUtc);
        }

        if (!reversible)
        {
            return BuildUnsupportedCandidate(definition, configuration, evidence, snapshot, nowUtc);
        }

        return FinalizeExecutableRule(definition, configuration, ledger, killSwitchActive, proposal, evidence, snapshot, nowUtc);
    }

    private static RuleCandidate FinalizeExecutableRule(
        RuleDefinition definition,
        RuleConfiguration configuration,
        ExecutionLedger? ledger,
        bool killSwitchActive,
        ActionDescriptor proposal,
        ImmutableArray<EvidenceSummaryItem> evidence,
        EvidenceSnapshot snapshot,
        DateTimeOffset nowUtc)
    {
        if (killSwitchActive)
        {
            return BuildBlockedWithProposal(definition, configuration, BlockReason.KillSwitchActive, proposal, evidence, snapshot, nowUtc);
        }

        if (!configuration.Enabled)
        {
            return BuildBlockedWithProposal(definition, configuration, BlockReason.RuleDisabled, proposal, evidence, snapshot, nowUtc);
        }

        if (ledger is not null)
        {
            var decision = ledger.EvaluateEligibility(definition.RuleId, snapshot.Target.Id, nowUtc, configuration);
            RuleCandidate? blocked = decision.Status switch
            {
                LedgerEligibilityStatus.HumanEscalationRequired => BuildBlockedWithProposal(definition, configuration, BlockReason.HumanEscalationRequired, proposal, evidence, snapshot, nowUtc),
                LedgerEligibilityStatus.TargetOverlap => BuildBlockedWithProposal(definition, configuration, BlockReason.TargetOverlap, proposal, evidence, snapshot, nowUtc),
                LedgerEligibilityStatus.CooldownActive => BuildCooldownCandidate(definition, configuration, CooldownReason.CooldownActive, proposal, evidence, snapshot, nowUtc),
                LedgerEligibilityStatus.AttemptLimitReached => BuildCooldownCandidate(definition, configuration, CooldownReason.AttemptLimitReached, proposal, evidence, snapshot, nowUtc),
                LedgerEligibilityStatus.RateLimitReached => BuildCooldownCandidate(definition, configuration, CooldownReason.RateLimitReached, proposal, evidence, snapshot, nowUtc),
                LedgerEligibilityStatus.CapacityExhausted => BuildBlockedWithProposal(definition, configuration, BlockReason.LedgerCapacityExhausted, proposal, evidence, snapshot, nowUtc),
                _ => null
            };

            if (blocked is not null)
            {
                return blocked;
            }
        }

        return BuildCandidate(
            definition,
            configuration.Enabled,
            CandidateStatus.Actionable,
            BlockReason.None,
            InsufficientReason.None,
            CooldownReason.None,
            canExecuteSimulation: true,
            definition.ObservedSymptomKey,
            definition.PossibleCauseKey,
            definition.NecessityKey,
            definition.ExpectedOutcomeKey,
            definition.ImpactRiskKey,
            definition.PrerequisitesKey,
            definition.VerificationPlanKey,
            AutomationTextKeys.ReasonActionable,
            evidence,
            ImmutableArray<EvidenceType>.Empty,
            proposal,
            snapshot,
            nowUtc);
    }

    private static InsufficientReason FindInsufficientEvidence(
        EvidenceSnapshot snapshot,
        RuleConfiguration configuration,
        RuleDefinition definition,
        DateTimeOffset nowUtc,
        out ImmutableArray<EvidenceType> missingEvidence)
    {
        var missing = ImmutableArray.CreateBuilder<EvidenceType>();
        var selected = InsufficientReason.None;

        foreach (var type in definition.RequiredEvidence.Concat(definition.RiskEvidence))
        {
            var item = EvidenceRules.Find(snapshot, type);
            if (item is null)
            {
                missing.Add(type);
                selected = PreferInsufficient(selected, InsufficientReason.MissingEvidence);
                continue;
            }

            if (item.Status != EvidenceStatus.Complete)
            {
                missing.Add(type);
                selected = PreferInsufficient(selected, EvidenceRules.GetInsufficientReason(item.Status));
                continue;
            }

            var freshness = EvidenceRules.GetFreshness(item.MeasuredAtUtc, nowUtc, configuration.MaxEvidenceAge);
            if (freshness == FreshnessState.FutureTimestamp)
            {
                missing.Add(type);
                selected = PreferInsufficient(selected, InsufficientReason.FutureTimestamp);
            }
            else if (freshness == FreshnessState.Stale)
            {
                missing.Add(type);
                selected = PreferInsufficient(selected, InsufficientReason.StaleEvidence);
            }
            else if (freshness == FreshnessState.Missing)
            {
                missing.Add(type);
                selected = PreferInsufficient(selected, InsufficientReason.MissingEvidence);
            }
        }

        missingEvidence = missing.ToImmutable();
        return selected;
    }

    private static InsufficientReason PreferInsufficient(InsufficientReason current, InsufficientReason candidate)
    {
        if (candidate == InsufficientReason.None)
        {
            return current;
        }

        if (current == InsufficientReason.None)
        {
            return candidate;
        }

        return Priority(candidate) < Priority(current) ? candidate : current;
    }

    private static int Priority(InsufficientReason reason) => reason switch
    {
        InsufficientReason.MissingEvidence => 0,
        InsufficientReason.FutureTimestamp => 1,
        InsufficientReason.StaleEvidence => 2,
        InsufficientReason.DeniedEvidence => 3,
        InsufficientReason.UnavailableEvidence => 4,
        InsufficientReason.UncertainEvidence => 5,
        InsufficientReason.PartialEvidence => 6,
        InsufficientReason.InvalidValue => 7,
        _ => 99
    };

    private static double GetNumber(EvidenceSnapshot snapshot, EvidenceType type) =>
        EvidenceRules.Find(snapshot, type)!.NumericValue!.Value;

    private static bool GetBoolean(EvidenceSnapshot snapshot, EvidenceType type) =>
        EvidenceRules.Find(snapshot, type)!.BooleanValue!.Value;

    private static RuleCandidate BuildHealthyCandidate(
        RuleDefinition definition,
        RuleConfiguration configuration,
        ImmutableArray<EvidenceSummaryItem> evidence,
        EvidenceSnapshot snapshot,
        DateTimeOffset nowUtc) =>
        BuildCandidate(
            definition,
            configuration.Enabled,
            CandidateStatus.AlreadyHealthy,
            BlockReason.None,
            InsufficientReason.None,
            CooldownReason.None,
            canExecuteSimulation: false,
            AutomationTextKeys.CandidateHealthySymptom,
            AutomationTextKeys.CandidateHealthyCause,
            AutomationTextKeys.CandidateHealthyNecessity,
            AutomationTextKeys.CandidateHealthyExpected,
            AutomationTextKeys.CandidateHealthyImpact,
            AutomationTextKeys.CandidateHealthyPrereq,
            AutomationTextKeys.CandidateHealthyVerification,
            AutomationTextKeys.ReasonAlreadyHealthy,
            evidence,
            ImmutableArray<EvidenceType>.Empty,
            proposedAction: null,
            snapshot,
            nowUtc);

    private static RuleCandidate BuildGuardBlockedCandidate(
        RuleDefinition definition,
        RuleConfiguration configuration,
        ImmutableArray<EvidenceSummaryItem> evidence,
        EvidenceSnapshot snapshot,
        DateTimeOffset nowUtc) =>
        BuildCandidate(
            definition,
            configuration.Enabled,
            CandidateStatus.Blocked,
            BlockReason.RuleGuardFailed,
            InsufficientReason.None,
            CooldownReason.None,
            canExecuteSimulation: false,
            definition.ObservedSymptomKey,
            definition.PossibleCauseKey,
            AutomationTextKeys.CandidateBlockedNecessity,
            AutomationTextKeys.CandidateBlockedExpected,
            AutomationTextKeys.CandidateBlockedImpact,
            AutomationTextKeys.CandidateBlockedPrereq,
            AutomationTextKeys.CandidateBlockedVerification,
            AutomationTextKeys.ValidationRuleGuardFailed,
            evidence,
            ImmutableArray<EvidenceType>.Empty,
            proposedAction: null,
            snapshot,
            nowUtc);

    private static RuleCandidate BuildUnsupportedCandidate(
        RuleDefinition definition,
        RuleConfiguration configuration,
        ImmutableArray<EvidenceSummaryItem> evidence,
        EvidenceSnapshot snapshot,
        DateTimeOffset nowUtc) =>
        BuildCandidate(
            definition,
            configuration.Enabled,
            CandidateStatus.Blocked,
            BlockReason.UnsupportedCapability,
            InsufficientReason.None,
            CooldownReason.None,
            canExecuteSimulation: false,
            definition.ObservedSymptomKey,
            definition.PossibleCauseKey,
            AutomationTextKeys.CandidateBlockedNecessity,
            AutomationTextKeys.CandidateBlockedExpected,
            AutomationTextKeys.CandidateBlockedImpact,
            AutomationTextKeys.CandidateBlockedPrereq,
            AutomationTextKeys.CandidateBlockedVerification,
            AutomationTextKeys.BlockReason(BlockReason.UnsupportedCapability),
            evidence,
            ImmutableArray<EvidenceType>.Empty,
            proposedAction: null,
            snapshot,
            nowUtc);

    private static RuleCandidate BuildBlockedWithProposal(
        RuleDefinition definition,
        RuleConfiguration configuration,
        BlockReason reason,
        ActionDescriptor proposal,
        ImmutableArray<EvidenceSummaryItem> evidence,
        EvidenceSnapshot snapshot,
        DateTimeOffset nowUtc) =>
        BuildCandidate(
            definition,
            configuration.Enabled,
            CandidateStatus.Blocked,
            reason,
            InsufficientReason.None,
            CooldownReason.None,
            canExecuteSimulation: false,
            definition.ObservedSymptomKey,
            definition.PossibleCauseKey,
            AutomationTextKeys.CandidateBlockedNecessity,
            AutomationTextKeys.CandidateBlockedExpected,
            AutomationTextKeys.CandidateBlockedImpact,
            AutomationTextKeys.CandidateBlockedPrereq,
            AutomationTextKeys.CandidateBlockedVerification,
            AutomationTextKeys.BlockReason(reason),
            evidence,
            ImmutableArray<EvidenceType>.Empty,
            proposal,
            snapshot,
            nowUtc);

    private static RuleCandidate BuildCooldownCandidate(
        RuleDefinition definition,
        RuleConfiguration configuration,
        CooldownReason reason,
        ActionDescriptor proposal,
        ImmutableArray<EvidenceSummaryItem> evidence,
        EvidenceSnapshot snapshot,
        DateTimeOffset nowUtc) =>
        BuildCandidate(
            definition,
            configuration.Enabled,
            CandidateStatus.Cooldown,
            BlockReason.None,
            InsufficientReason.None,
            reason,
            canExecuteSimulation: false,
            definition.ObservedSymptomKey,
            definition.PossibleCauseKey,
            AutomationTextKeys.CandidateCooldownNecessity,
            AutomationTextKeys.CandidateCooldownExpected,
            AutomationTextKeys.CandidateCooldownImpact,
            AutomationTextKeys.CandidateCooldownPrereq,
            AutomationTextKeys.CandidateCooldownVerification,
            AutomationTextKeys.CooldownReason(reason),
            evidence,
            ImmutableArray<EvidenceType>.Empty,
            proposal,
            snapshot,
            nowUtc);

    private static RuleCandidate BuildCandidate(
        RuleDefinition definition,
        bool ruleEnabled,
        CandidateStatus status,
        BlockReason blockReason,
        InsufficientReason insufficientReason,
        CooldownReason cooldownReason,
        bool canExecuteSimulation,
        string observedSymptomKey,
        string possibleCauseKey,
        string necessityKey,
        string expectedOutcomeKey,
        string impactRiskKey,
        string prerequisitesKey,
        string verificationPlanKey,
        string statusReasonKey,
        ImmutableArray<EvidenceSummaryItem> evidence,
        ImmutableArray<EvidenceType> missingEvidence,
        ActionDescriptor? proposedAction,
        EvidenceSnapshot? snapshot,
        DateTimeOffset nowUtc)
    {
        var (severity, urgency) = status switch
        {
            CandidateStatus.AlreadyHealthy => (Severity.Info, Urgency.Low),
            CandidateStatus.Actionable or CandidateStatus.Informational => (definition.DefaultSeverity, definition.DefaultUrgency),
            CandidateStatus.Blocked when blockReason is BlockReason.SecurityRisk or BlockReason.FirmwareRisk or BlockReason.PrivilegeRisk or BlockReason.DestructiveIntent or BlockReason.UnknownRisk => (Severity.Critical, Urgency.High),
            CandidateStatus.Blocked => (definition.DefaultSeverity, Urgency.Medium),
            CandidateStatus.Cooldown => (definition.DefaultSeverity, Urgency.Low),
            _ => (definition.DefaultSeverity, Urgency.Medium)
        };

        return new RuleCandidate(
            definition.RuleId,
            definition.ActionId,
            status,
            blockReason,
            insufficientReason,
            cooldownReason,
            severity,
            urgency,
            ruleEnabled,
            canExecuteSimulation,
            RequiresExplicitConfirmation: canExecuteSimulation,
            IsSimulationOnly: true,
            definition.SupportsReversibleRecovery,
            definition.FreesDiskSpace,
            CauseCertainty.InferenceOnly,
            AutomationTextKeys.CauseCertainty(CauseCertainty.InferenceOnly),
            definition.NameKey,
            observedSymptomKey,
            possibleCauseKey,
            necessityKey,
            expectedOutcomeKey,
            impactRiskKey,
            prerequisitesKey,
            verificationPlanKey,
            proposedAction?.NameKey ?? AutomationTextKeys.None,
            statusReasonKey,
            evidence,
            missingEvidence,
            proposedAction,
            snapshot?.Target?.Id ?? string.Empty,
            snapshot?.SnapshotId ?? string.Empty,
            nowUtc);
    }

    private static ImmutableArray<EvidenceSummaryItem> BuildEvidenceSummary(
        EvidenceSnapshot? snapshot,
        TimeSpan maxAge,
        DateTimeOffset nowUtc)
    {
        if (snapshot is null || snapshot.Items.IsDefault || snapshot.Items.Length == 0)
        {
            return ImmutableArray<EvidenceSummaryItem>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<EvidenceSummaryItem>(snapshot.Items.Length);
        foreach (var item in snapshot.Items)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Id) || item.MeasuredAtUtc == default || item.MeasuredAtUtc.Offset != TimeSpan.Zero)
            {
                continue;
            }

            var freshness = EvidenceRules.GetFreshness(item.MeasuredAtUtc, nowUtc, maxAge);
            builder.Add(new EvidenceSummaryItem(
                item.Id,
                item.Source,
                item.Type,
                item.Status,
                freshness,
                item.MeasuredAtUtc,
                item.NumericValue,
                item.BooleanValue,
                item.Code,
                AutomationTextKeys.EvidenceType(item.Type)));
        }

        return builder.ToImmutable();
    }

    private static EvaluationReport BuildInvalidReport(
        EvidenceSnapshot? snapshot,
        RuleConfigurationSet? configurations,
        DateTimeOffset nowUtc,
        bool killSwitchActive,
        BlockReason blockReason,
        string errorKey)
    {
        var maxAge = GetBestKnownMaxAge(configurations);
        var evidence = BuildEvidenceSummary(snapshot, maxAge, nowUtc);
        var candidates = ImmutableArray.CreateBuilder<RuleCandidate>(RuleCatalog.RuleIds.Count);

        foreach (var definition in RuleCatalog.All)
        {
            var configuration = TryGetConfiguration(configurations, definition.RuleId);
            var ruleEnabled = configuration?.Enabled ?? false;
            candidates.Add(BuildCandidate(
                definition,
                ruleEnabled,
                CandidateStatus.Blocked,
                blockReason,
                InsufficientReason.None,
                CooldownReason.None,
                canExecuteSimulation: false,
                definition.ObservedSymptomKey,
                AutomationTextKeys.CandidateBlockedCause,
                AutomationTextKeys.CandidateBlockedNecessity,
                AutomationTextKeys.CandidateBlockedExpected,
                AutomationTextKeys.CandidateBlockedImpact,
                AutomationTextKeys.CandidateBlockedPrereq,
                AutomationTextKeys.CandidateBlockedVerification,
                AutomationTextKeys.BlockReason(blockReason),
                evidence,
                ImmutableArray<EvidenceType>.Empty,
                proposedAction: null,
                snapshot,
                nowUtc));
        }

        return new EvaluationReport(
            snapshot?.SnapshotId ?? string.Empty,
            snapshot?.Target,
            nowUtc,
            IsSimulationOnly: true,
            InputValid: false,
            InputErrorKey: errorKey,
            killSwitchActive,
            candidates.ToImmutable());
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

    private static RuleConfiguration? TryGetConfiguration(RuleConfigurationSet? configurations, RuleId ruleId)
    {
        if (configurations?.Configurations is not { IsDefault: false } values)
        {
            return null;
        }

        foreach (var configuration in values)
        {
            if (configuration is not null && configuration.RuleId == ruleId)
            {
                return configuration;
            }
        }

        return null;
    }
}
