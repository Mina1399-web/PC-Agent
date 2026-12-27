namespace HostAgent.AutomationCenter;

public enum EvidenceStatus
{
    Complete,
    Partial,
    Unavailable,
    Denied,
    Uncertain
}

public enum EvidenceSource
{
    SyntheticCollector,
    SyntheticSensor,
    SyntheticPolicy,
    SyntheticUser,
    SyntheticInventory
}

public enum EvidenceType
{
    FreeSpacePercent,
    TemperatureCelsius,
    TempFootprintBytes,
    CpuLoadPercent,
    CpuSustainedSeconds,
    CacheStalenessMinutes,
    CacheSizeMegabytes,
    SecurityRisk,
    FirmwareRisk,
    PrivilegeRisk,
    DestructiveIntent,
    UnknownRisk,
    ReversibleCapability
}

public enum EvidenceCode
{
    None,
    Healthy,
    Low,
    Elevated,
    High,
    Critical,
    Supported,
    Unsupported,
    RiskDetected,
    RiskAbsent
}

public enum TargetKind
{
    SyntheticWorkstation,
    SyntheticMockTarget
}

public enum RuleId
{
    LowFreeSpaceMaintenancePreview,
    SustainedCpuLoadGuidance,
    ReversibleSyntheticCacheReset
}

public enum ActionId
{
    PreviewQuarantineCurrentUserTemp,
    ShowCpuDiagnosticGuidance,
    SimulateResetSyntheticCache
}

public enum CandidateStatus
{
    Actionable,
    Informational,
    InsufficientEvidence,
    AlreadyHealthy,
    Blocked,
    Cooldown
}

public enum BlockReason
{
    None,
    RuleDisabled,
    KillSwitchActive,
    SecurityRisk,
    FirmwareRisk,
    PrivilegeRisk,
    DestructiveIntent,
    UnknownRisk,
    InvalidTargetIdentity,
    TargetKindMismatch,
    ConflictingEvidence,
    TargetOverlap,
    InvalidInput,
    HumanEscalationRequired,
    RuleGuardFailed,
    UnsupportedCapability,
    PreviewExpired,
    PreviewMismatch,
    NotConfirmed,
    EvidenceChanged,
    LedgerCapacityExhausted
}

public enum InsufficientReason
{
    None,
    MissingEvidence,
    StaleEvidence,
    FutureTimestamp,
    PartialEvidence,
    UnavailableEvidence,
    DeniedEvidence,
    UncertainEvidence,
    InvalidValue
}

public enum CooldownReason
{
    None,
    CooldownActive,
    AttemptLimitReached,
    RateLimitReached
}

public enum Severity
{
    Info,
    Warning,
    Critical
}

public enum Urgency
{
    Low,
    Medium,
    High
}

public enum FreshnessState
{
    Fresh,
    Stale,
    FutureTimestamp,
    Missing
}

public enum CauseCertainty
{
    InferenceOnly
}

public enum PreviewMismatchReason
{
    None,
    TargetMismatch,
    EvidenceChanged,
    ConfigurationChanged,
    RuleChanged,
    ActionChanged,
    SnapshotMismatch,
    ParametersChanged,
    ExpiryChanged
}

public enum SimulationActionOutcome
{
    NotInvoked,
    Succeeded,
    Failed,
    Cancelled,
    Uncertain
}

public enum SimulationResultCode
{
    Completed,
    Failed,
    Cancelled,
    Uncertain,
    Unavailable
}

public enum ReadbackOutcome
{
    NotRequested,
    Verified,
    Mismatch,
    Unavailable,
    Uncertain
}

public enum ReadbackResultCode
{
    Verified,
    Mismatch,
    Unavailable,
    Uncertain
}

public enum SimulationReceiptOutcome
{
    Succeeded,
    Failed,
    Cancelled,
    Uncertain,
    ReadbackMismatch,
    ReadbackUnavailable,
    ReadbackUncertain,
    NotConfirmed,
    PreviewExpired,
    PreviewMismatch,
    TargetOverlap,
    KillSwitchActive,
    RuleDisabled,
    Cooldown,
    HumanEscalationRequired,
    InvalidInput,
    PreviewUnavailable
}

public enum SimulationConfirmationSource
{
    None,
    SyntheticUser
}

public enum ActionParameterProfile
{
    LowFreeSpaceTempPreview,
    SyntheticCacheReset
}

public enum SyntheticScenarioKind
{
    Healthy,
    LowFreeSpaceNeed,
    SustainedCpuLoad,
    ReversibleCacheReset,
    MissingEvidence,
    StaleEvidence,
    PartialEvidence,
    BlockedSecurity,
    BlockedDestructive,
    BlockedFirmware,
    BlockedPrivilege,
    BlockedUnknown,
    BlockedInvalidTarget,
    ConflictingEvidence,
    RetryLimited,
    Cancellation,
    UncertainOutcome,
    FailedOutcome,
    ReadbackMismatch
}

public enum LedgerEventKind
{
    Attempt,
    Execution
}
