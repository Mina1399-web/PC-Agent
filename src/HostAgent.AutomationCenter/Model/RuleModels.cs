using System.Collections.Immutable;

namespace HostAgent.AutomationCenter;

public sealed record ActionDescriptor(
    RuleId RuleId,
    ActionId ActionId,
    bool IsSimulationOnly,
    bool SupportsReversibleRecovery,
    bool FreesDiskSpace,
    string NameKey,
    string DescriptionKey);

public sealed record RuleDefinition(
    RuleId RuleId,
    ActionId ActionId,
    TargetKind ExpectedTargetKind,
    bool ExecutableSimulation,
    bool SupportsReversibleRecovery,
    bool FreesDiskSpace,
    Severity DefaultSeverity,
    Urgency DefaultUrgency,
    ImmutableArray<EvidenceType> RequiredEvidence,
    ImmutableArray<EvidenceType> RiskEvidence,
    string NameKey,
    string ObservedSymptomKey,
    string PossibleCauseKey,
    string NecessityKey,
    string ExpectedOutcomeKey,
    string ImpactRiskKey,
    string PrerequisitesKey,
    string VerificationPlanKey,
    string ActionNameKey,
    string ActionDescriptionKey)
{
    public ActionDescriptor ToActionDescriptor() => new(
        RuleId,
        ActionId,
        IsSimulationOnly: true,
        SupportsReversibleRecovery,
        FreesDiskSpace,
        ActionNameKey,
        ActionDescriptionKey);
}

public static class RuleCatalog
{
    private static readonly ImmutableArray<RuleDefinition> Definitions = ImmutableArray.Create(
        new RuleDefinition(
            RuleId.LowFreeSpaceMaintenancePreview,
            ActionId.PreviewQuarantineCurrentUserTemp,
            TargetKind.SyntheticWorkstation,
            ExecutableSimulation: true,
            SupportsReversibleRecovery: true,
            FreesDiskSpace: false,
            Severity.Warning,
            Urgency.Medium,
            ImmutableArray.Create(
                EvidenceType.FreeSpacePercent,
                EvidenceType.TemperatureCelsius,
                EvidenceType.TempFootprintBytes,
                EvidenceType.ReversibleCapability),
            EvidenceRules.RiskTypes,
            AutomationTextKeys.RuleName(RuleId.LowFreeSpaceMaintenancePreview),
            AutomationTextKeys.RuleSymptom(RuleId.LowFreeSpaceMaintenancePreview),
            AutomationTextKeys.RulePossibleCause(RuleId.LowFreeSpaceMaintenancePreview),
            AutomationTextKeys.RuleNecessity(RuleId.LowFreeSpaceMaintenancePreview),
            AutomationTextKeys.RuleExpectedOutcome(RuleId.LowFreeSpaceMaintenancePreview),
            AutomationTextKeys.RuleImpactRisk(RuleId.LowFreeSpaceMaintenancePreview),
            AutomationTextKeys.RulePrerequisites(RuleId.LowFreeSpaceMaintenancePreview),
            AutomationTextKeys.RuleVerificationPlan(RuleId.LowFreeSpaceMaintenancePreview),
            AutomationTextKeys.ActionName(ActionId.PreviewQuarantineCurrentUserTemp),
            AutomationTextKeys.ActionDescription(ActionId.PreviewQuarantineCurrentUserTemp)),
        new RuleDefinition(
            RuleId.SustainedCpuLoadGuidance,
            ActionId.ShowCpuDiagnosticGuidance,
            TargetKind.SyntheticWorkstation,
            ExecutableSimulation: false,
            SupportsReversibleRecovery: false,
            FreesDiskSpace: false,
            Severity.Warning,
            Urgency.Medium,
            ImmutableArray.Create(
                EvidenceType.CpuLoadPercent,
                EvidenceType.CpuSustainedSeconds),
            EvidenceRules.RiskTypes,
            AutomationTextKeys.RuleName(RuleId.SustainedCpuLoadGuidance),
            AutomationTextKeys.RuleSymptom(RuleId.SustainedCpuLoadGuidance),
            AutomationTextKeys.RulePossibleCause(RuleId.SustainedCpuLoadGuidance),
            AutomationTextKeys.RuleNecessity(RuleId.SustainedCpuLoadGuidance),
            AutomationTextKeys.RuleExpectedOutcome(RuleId.SustainedCpuLoadGuidance),
            AutomationTextKeys.RuleImpactRisk(RuleId.SustainedCpuLoadGuidance),
            AutomationTextKeys.RulePrerequisites(RuleId.SustainedCpuLoadGuidance),
            AutomationTextKeys.RuleVerificationPlan(RuleId.SustainedCpuLoadGuidance),
            AutomationTextKeys.ActionName(ActionId.ShowCpuDiagnosticGuidance),
            AutomationTextKeys.ActionDescription(ActionId.ShowCpuDiagnosticGuidance)),
        new RuleDefinition(
            RuleId.ReversibleSyntheticCacheReset,
            ActionId.SimulateResetSyntheticCache,
            TargetKind.SyntheticMockTarget,
            ExecutableSimulation: true,
            SupportsReversibleRecovery: true,
            FreesDiskSpace: false,
            Severity.Warning,
            Urgency.Medium,
            ImmutableArray.Create(
                EvidenceType.CacheStalenessMinutes,
                EvidenceType.CacheSizeMegabytes,
                EvidenceType.ReversibleCapability),
            EvidenceRules.RiskTypes,
            AutomationTextKeys.RuleName(RuleId.ReversibleSyntheticCacheReset),
            AutomationTextKeys.RuleSymptom(RuleId.ReversibleSyntheticCacheReset),
            AutomationTextKeys.RulePossibleCause(RuleId.ReversibleSyntheticCacheReset),
            AutomationTextKeys.RuleNecessity(RuleId.ReversibleSyntheticCacheReset),
            AutomationTextKeys.RuleExpectedOutcome(RuleId.ReversibleSyntheticCacheReset),
            AutomationTextKeys.RuleImpactRisk(RuleId.ReversibleSyntheticCacheReset),
            AutomationTextKeys.RulePrerequisites(RuleId.ReversibleSyntheticCacheReset),
            AutomationTextKeys.RuleVerificationPlan(RuleId.ReversibleSyntheticCacheReset),
            AutomationTextKeys.ActionName(ActionId.SimulateResetSyntheticCache),
            AutomationTextKeys.ActionDescription(ActionId.SimulateResetSyntheticCache)));

    public static ImmutableArray<RuleDefinition> All => Definitions;

    public static IReadOnlyList<RuleId> RuleIds { get; } = Definitions.Select(definition => definition.RuleId).ToArray();

    public static RuleDefinition Get(RuleId ruleId) =>
        TryGet(ruleId, out var definition)
            ? definition
            : throw new ArgumentOutOfRangeException(nameof(ruleId), ruleId, "unsupported_rule");

    public static bool TryGet(RuleId ruleId, out RuleDefinition definition)
    {
        foreach (var candidate in Definitions)
        {
            if (candidate.RuleId == ruleId)
            {
                definition = candidate;
                return true;
            }
        }

        definition = null!;
        return false;
    }
}

public sealed record RuleConfiguration(
    RuleId RuleId,
    bool Enabled,
    double PrimaryThreshold,
    double SecondaryThreshold,
    TimeSpan MaxEvidenceAge,
    TimeSpan Cooldown,
    int MaxAttemptsPerWindow,
    int MaxExecutionsPerWindow,
    TimeSpan RateWindow,
    TimeSpan PreviewLifetime)
{
    public static RuleConfiguration Default(RuleId ruleId) => ruleId switch
    {
        RuleId.LowFreeSpaceMaintenancePreview => new RuleConfiguration(
            ruleId,
            Enabled: false,
            PrimaryThreshold: 10,
            SecondaryThreshold: 75,
            MaxEvidenceAge: TimeSpan.FromMinutes(5),
            Cooldown: TimeSpan.FromMinutes(15),
            MaxAttemptsPerWindow: 3,
            MaxExecutionsPerWindow: 1,
            RateWindow: TimeSpan.FromMinutes(60),
            PreviewLifetime: TimeSpan.FromMinutes(5)),
        RuleId.SustainedCpuLoadGuidance => new RuleConfiguration(
            ruleId,
            Enabled: false,
            PrimaryThreshold: 85,
            SecondaryThreshold: 120,
            MaxEvidenceAge: TimeSpan.FromMinutes(5),
            Cooldown: TimeSpan.FromMinutes(15),
            MaxAttemptsPerWindow: 3,
            MaxExecutionsPerWindow: 1,
            RateWindow: TimeSpan.FromMinutes(60),
            PreviewLifetime: TimeSpan.FromMinutes(5)),
        RuleId.ReversibleSyntheticCacheReset => new RuleConfiguration(
            ruleId,
            Enabled: false,
            PrimaryThreshold: 60,
            SecondaryThreshold: 64,
            MaxEvidenceAge: TimeSpan.FromMinutes(5),
            Cooldown: TimeSpan.FromMinutes(15),
            MaxAttemptsPerWindow: 3,
            MaxExecutionsPerWindow: 1,
            RateWindow: TimeSpan.FromMinutes(60),
            PreviewLifetime: TimeSpan.FromMinutes(5)),
        _ => throw new ArgumentOutOfRangeException(nameof(ruleId), ruleId, "unsupported_rule")
    };

    public bool IsValid(out string errorKey)
    {
        if (!RuleCatalog.TryGet(RuleId, out _))
        {
            errorKey = AutomationTextKeys.ValidationUnsupportedRule;
            return false;
        }

        if (!double.IsFinite(PrimaryThreshold) || !double.IsFinite(SecondaryThreshold) || !AreThresholdsInRange())
        {
            errorKey = AutomationTextKeys.ValidationInvalidThreshold;
            return false;
        }

        if (MaxEvidenceAge < TimeSpan.FromMinutes(1) || MaxEvidenceAge > TimeSpan.FromMinutes(60) ||
            Cooldown < TimeSpan.FromMinutes(1) || Cooldown > TimeSpan.FromMinutes(1440) ||
            RateWindow < TimeSpan.FromMinutes(1) || RateWindow > TimeSpan.FromMinutes(1440) ||
            PreviewLifetime < TimeSpan.FromMinutes(1) || PreviewLifetime > TimeSpan.FromMinutes(60) ||
            MaxAttemptsPerWindow is < 1 or > 20 ||
            MaxExecutionsPerWindow is < 1 or > 10)
        {
            errorKey = AutomationTextKeys.ValidationInvalidLimit;
            return false;
        }

        errorKey = string.Empty;
        return true;
    }

    private bool AreThresholdsInRange() => RuleId switch
    {
        RuleId.LowFreeSpaceMaintenancePreview => PrimaryThreshold is >= 1 and <= 25 && SecondaryThreshold is >= 40 and <= 90,
        RuleId.SustainedCpuLoadGuidance => PrimaryThreshold is >= 50 and <= 100 && SecondaryThreshold is >= 15 and <= 3600,
        RuleId.ReversibleSyntheticCacheReset => PrimaryThreshold is >= 10 and <= 10_080 && SecondaryThreshold is >= 1 and <= 10_240,
        _ => false
    };
}

public sealed class RuleConfigurationSet
{
    private readonly ImmutableArray<RuleConfiguration> _configurations;

    private RuleConfigurationSet(ImmutableArray<RuleConfiguration> configurations)
    {
        _configurations = configurations;
    }

    public ImmutableArray<RuleConfiguration> Configurations => _configurations;

    public static RuleConfigurationSet CreateDefault() =>
        new(RuleCatalog.RuleIds.Select(RuleConfiguration.Default).ToImmutableArray());

    public static RuleConfigurationSet Create(IEnumerable<RuleConfiguration> configurations)
    {
        ArgumentNullException.ThrowIfNull(configurations);
        return new RuleConfigurationSet(configurations.ToImmutableArray());
    }

    public bool IsValid(out string errorKey)
    {
        if (_configurations.IsDefault || _configurations.Length != RuleCatalog.RuleIds.Count)
        {
            errorKey = AutomationTextKeys.ValidationMissingRule;
            return false;
        }

        var seen = new HashSet<RuleId>();
        foreach (var configuration in _configurations)
        {
            if (configuration is null)
            {
                errorKey = AutomationTextKeys.ValidationInvalidRuleConfig;
                return false;
            }

            if (!seen.Add(configuration.RuleId))
            {
                errorKey = AutomationTextKeys.ValidationDuplicateRule;
                return false;
            }

            if (!configuration.IsValid(out errorKey))
            {
                return false;
            }
        }

        foreach (var ruleId in RuleCatalog.RuleIds)
        {
            if (!seen.Contains(ruleId))
            {
                errorKey = AutomationTextKeys.ValidationMissingRule;
                return false;
            }
        }

        errorKey = string.Empty;
        return true;
    }

    public RuleConfiguration Get(RuleId ruleId)
    {
        foreach (var configuration in _configurations)
        {
            if (configuration.RuleId == ruleId)
            {
                return configuration;
            }
        }

        throw new ArgumentOutOfRangeException(nameof(ruleId), ruleId, "missing_rule_configuration");
    }

    public RuleConfigurationSet With(RuleConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var builder = ImmutableArray.CreateBuilder<RuleConfiguration>(Math.Max(_configurations.Length, 1));
        var replaced = false;
        foreach (var existing in _configurations.IsDefault ? ImmutableArray<RuleConfiguration>.Empty : _configurations)
        {
            if (existing.RuleId == configuration.RuleId)
            {
                builder.Add(configuration);
                replaced = true;
            }
            else
            {
                builder.Add(existing);
            }
        }

        if (!replaced)
        {
            builder.Add(configuration);
        }

        return new RuleConfigurationSet(builder.ToImmutable());
    }

    public RuleConfigurationSet WithEnabled(RuleId ruleId, bool enabled) =>
        With(Get(ruleId) with { Enabled = enabled });
}

public sealed record SimulatedActionParameters(
    ActionParameterProfile Profile,
    double PrimaryValue,
    double SecondaryValue,
    bool ReversibleRecoveryRequested,
    bool FreesDiskSpaceClaimed)
{
    public static SimulatedActionParameters ForLowFreeSpace(double freeSpacePercent, double tempFootprintBytes) =>
        new(ActionParameterProfile.LowFreeSpaceTempPreview, freeSpacePercent, tempFootprintBytes, ReversibleRecoveryRequested: true, FreesDiskSpaceClaimed: false);

    public static SimulatedActionParameters ForCacheReset(double stalenessMinutes, double cacheSizeMegabytes) =>
        new(ActionParameterProfile.SyntheticCacheReset, stalenessMinutes, cacheSizeMegabytes, ReversibleRecoveryRequested: true, FreesDiskSpaceClaimed: false);

    public bool IsValid(out string errorKey)
    {
        if (!Enum.IsDefined(Profile) || !double.IsFinite(PrimaryValue) || !double.IsFinite(SecondaryValue) ||
            !ReversibleRecoveryRequested || FreesDiskSpaceClaimed)
        {
            errorKey = AutomationTextKeys.ValidationInvalidParameters;
            return false;
        }

        var valid = Profile switch
        {
            ActionParameterProfile.LowFreeSpaceTempPreview => PrimaryValue is >= 0 and <= 100 && SecondaryValue is >= 0 and <= 1_000_000_000_000_000,
            ActionParameterProfile.SyntheticCacheReset => PrimaryValue is >= 0 and <= 525_600 && SecondaryValue is >= 0 and <= 1_048_576,
            _ => false
        };

        errorKey = valid ? string.Empty : AutomationTextKeys.ValidationInvalidParameters;
        return valid;
    }
}

public sealed record EvidenceSummaryItem(
    string EvidenceId,
    EvidenceSource Source,
    EvidenceType Type,
    EvidenceStatus Status,
    FreshnessState Freshness,
    DateTimeOffset MeasuredAtUtc,
    double? NumericValue,
    bool? BooleanValue,
    EvidenceCode Code,
    string SummaryKey);

public sealed record RuleCandidate(
    RuleId RuleId,
    ActionId ActionId,
    CandidateStatus Status,
    BlockReason BlockReason,
    InsufficientReason InsufficientReason,
    CooldownReason CooldownReason,
    Severity Severity,
    Urgency Urgency,
    bool RuleEnabled,
    bool CanExecuteSimulation,
    bool RequiresExplicitConfirmation,
    bool IsSimulationOnly,
    bool SupportsReversibleRecovery,
    bool FreesDiskSpace,
    CauseCertainty CauseCertainty,
    string CauseCertaintyKey,
    string NameKey,
    string ObservedSymptomKey,
    string PossibleCauseKey,
    string NecessityKey,
    string ExpectedOutcomeKey,
    string ImpactRiskKey,
    string PrerequisitesKey,
    string VerificationPlanKey,
    string ActionNameKey,
    string StatusReasonKey,
    ImmutableArray<EvidenceSummaryItem> EvidenceSummary,
    ImmutableArray<EvidenceType> MissingEvidence,
    ActionDescriptor? ProposedAction,
    string TargetId,
    string SnapshotId,
    DateTimeOffset EvaluatedAtUtc);

public sealed record EvaluationReport(
    string SnapshotId,
    TargetIdentity? Target,
    DateTimeOffset EvaluatedAtUtc,
    bool IsSimulationOnly,
    bool InputValid,
    string? InputErrorKey,
    bool KillSwitchActive,
    ImmutableArray<RuleCandidate> Candidates)
{
    public RuleCandidate? Find(RuleId ruleId) => Candidates.FirstOrDefault(candidate => candidate.RuleId == ruleId);
}
