namespace HostAgent.PowerDiagnostics.Models;

/// <summary>
/// Why a confirmed execution did not complete. <see cref="Succeeded"/> is only set for an exact
/// readback match; the remaining outcomes distinguish a canceled/no-write path from a possible
/// mutation with partial or uncertain evidence.
/// </summary>
public enum PowerGuardedExecutionOutcome
{
    Succeeded,
    Denied,
    Canceled,
    Partial,
    Uncertain,
    Failed,
    Unsupported
}

public enum PowerGuardedExecutionDenialReason
{
    None,
    MalformedRequest,
    GuardedProviderUnavailable,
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

/// <summary>
/// Ambient context handed to a guarded provider after confirmation. It carries only the service
/// provenance needed to detect foreign callers; it holds no free-form operation payload.
/// </summary>
public sealed class PowerGuardedExecutionContext
{
    private readonly object _provider;
    private readonly PowerControlConfirmedPayload _payload;
    private readonly CancellationToken _token;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<bool> _executionContextValid;
    private readonly Action? _beforeNativeMutationCheckForTesting;
    private DateTimeOffset _highWaterUtc;
    private int _claimed;
    private int _closed;
    private bool _clockInvalid;

    // Only the service can construct the dispatch capability. A read-only
    // confirmation payload alone, even an authentic one, cannot authorize a write.
    internal PowerGuardedExecutionContext(Guid serviceId, string dataSource, bool isSimulated,
        object provider, PowerControlConfirmedPayload payload, CancellationToken token,
        Func<DateTimeOffset> utcNow, Func<bool> executionContextValid,
        Action? beforeNativeMutationCheckForTesting, DateTimeOffset dispatchedAtUtc)
    {
        ServiceId = serviceId;
        DataSource = dataSource ?? string.Empty;
        IsSimulated = isSimulated;
        _provider = provider;
        _payload = payload;
        _token = token;
        _utcNow = utcNow;
        _executionContextValid = executionContextValid;
        _beforeNativeMutationCheckForTesting = beforeNativeMutationCheckForTesting;
        _highWaterUtc = dispatchedAtUtc.ToUniversalTime();
    }

    public Guid ServiceId { get; }
    public string DataSource { get; }
    public bool IsSimulated { get; }
    internal bool Claimed => Volatile.Read(ref _claimed) != 0;
    internal bool MutationStarted { get; private set; }

    internal bool TryClaim(object provider, PowerControlConfirmedPayload payload, CancellationToken token) =>
        Volatile.Read(ref _closed) == 0 &&
        ReferenceEquals(provider, _provider) && ReferenceEquals(payload, _payload) &&
        token == _token && ServiceId != Guid.Empty && !IsSimulated &&
        !string.IsNullOrWhiteSpace(DataSource) &&
        Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;

    // The single claimed provider uses this before every mutation, after its last
    // native read. A clock rollback is latched for the lifetime of the dispatch.
    internal void BeforeNativeMutationCheck() => _beforeNativeMutationCheckForTesting?.Invoke();

    internal PowerGuardedExecutionDenialReason CheckBeforeMutation()
    {
        if (Volatile.Read(ref _closed) != 0 || !Claimed)
            return PowerGuardedExecutionDenialReason.GrantNotIssued;
        if (_token.IsCancellationRequested)
            return PowerGuardedExecutionDenialReason.Canceled;
        DateTimeOffset now;
        try { now = _utcNow().ToUniversalTime(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { _clockInvalid = true; return PowerGuardedExecutionDenialReason.ClockInvalid; }

        if (_clockInvalid || now == default || now < _highWaterUtc || now < _payload.ConfirmedAtUtc)
        {
            _clockInvalid = true;
            return PowerGuardedExecutionDenialReason.ClockInvalid;
        }
        _highWaterUtc = now;
        if (now >= _payload.ExpiresAtUtc) return PowerGuardedExecutionDenialReason.Expired;
        try
        {
            if (!_executionContextValid()) return PowerGuardedExecutionDenialReason.EvidenceChanged;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return PowerGuardedExecutionDenialReason.EvidenceChanged;
        }
        return _token.IsCancellationRequested ? PowerGuardedExecutionDenialReason.Canceled : PowerGuardedExecutionDenialReason.None;
    }

    internal void MarkMutationStarted() => MutationStarted = true;
    internal DateTimeOffset CompletedAtUtc()
    {
        try { return _utcNow().ToUniversalTime(); }
        catch (Exception error) when (error is not OutOfMemoryException) { return _highWaterUtc; }
    }
    internal void Close() => Interlocked.Exchange(ref _closed, 1);
}

/// <summary>
/// Result of a guarded, confirmed execution. <see cref="Succeeded"/> is true only for an exact
/// readback that matches the confirmed target; partial or uncertain outcomes after a possible
/// mutation are reported distinctly. Detail strings never carry raw exception text.
/// </summary>
public sealed class PowerGuardedExecutionResult
{
    private PowerGuardedExecutionResult(
        PowerGuardedExecutionOutcome outcome,
        PowerGuardedExecutionDenialReason denialReason,
        string operation,
        string? errorCode,
        string? detail,
        Guid? actualActiveSchemeGuid,
        PowerTimeout? readBackTimeout,
        DateTimeOffset completedAtUtc)
    {
        Outcome = outcome;
        DenialReason = denialReason;
        Operation = operation;
        ErrorCode = errorCode;
        Detail = detail;
        ActualActiveSchemeGuid = actualActiveSchemeGuid;
        ReadBackTimeout = readBackTimeout;
        CompletedAtUtc = completedAtUtc;
    }

    public PowerGuardedExecutionOutcome Outcome { get; }
    public PowerGuardedExecutionDenialReason DenialReason { get; }
    public string Operation { get; }
    public string? ErrorCode { get; }
    public string? Detail { get; }
    public Guid? ActualActiveSchemeGuid { get; }
    public PowerTimeout? ReadBackTimeout { get; }
    public DateTimeOffset CompletedAtUtc { get; }

    public bool Succeeded => Outcome == PowerGuardedExecutionOutcome.Succeeded;
    public bool Canceled => Outcome == PowerGuardedExecutionOutcome.Canceled;
    public bool ExecutionAttempted =>
        Outcome is PowerGuardedExecutionOutcome.Succeeded
            or PowerGuardedExecutionOutcome.Partial
            or PowerGuardedExecutionOutcome.Uncertain
            or PowerGuardedExecutionOutcome.Failed;

    internal static PowerGuardedExecutionResult Denied(PowerGuardedExecutionDenialReason reason, string operation = "guarded",
        string? errorCode = null, Guid? actualActiveSchemeGuid = null, PowerTimeout? readBackTimeout = null) =>
        new(PowerGuardedExecutionOutcome.Denied, reason, operation, errorCode, null, actualActiveSchemeGuid, readBackTimeout, DateTimeOffset.UtcNow);

    internal static PowerGuardedExecutionResult DeniedReason(PowerControlConfirmationDenialReason reason) =>
        Denied(reason switch
        {
            PowerControlConfirmationDenialReason.None => PowerGuardedExecutionDenialReason.PreviewDenied,
            PowerControlConfirmationDenialReason.MalformedRequest => PowerGuardedExecutionDenialReason.MalformedRequest,
            PowerControlConfirmationDenialReason.GrantRequired => PowerGuardedExecutionDenialReason.GrantRequired,
            PowerControlConfirmationDenialReason.PreviewNotIssued => PowerGuardedExecutionDenialReason.PreviewNotIssued,
            PowerControlConfirmationDenialReason.GrantNotIssued => PowerGuardedExecutionDenialReason.GrantNotIssued,
            PowerControlConfirmationDenialReason.GrantAlreadyIssued => PowerGuardedExecutionDenialReason.GrantAlreadyIssued,
            PowerControlConfirmationDenialReason.GrantMismatch => PowerGuardedExecutionDenialReason.GrantMismatch,
            PowerControlConfirmationDenialReason.ReplacedPreview => PowerGuardedExecutionDenialReason.ReplacedPreview,
            PowerControlConfirmationDenialReason.AlreadyConsumed => PowerGuardedExecutionDenialReason.AlreadyConsumed,
            PowerControlConfirmationDenialReason.Canceled => PowerGuardedExecutionDenialReason.Canceled,
            PowerControlConfirmationDenialReason.Expired => PowerGuardedExecutionDenialReason.Expired,
            PowerControlConfirmationDenialReason.ClockInvalid => PowerGuardedExecutionDenialReason.ClockInvalid,
            PowerControlConfirmationDenialReason.MissingProvenance => PowerGuardedExecutionDenialReason.MissingProvenance,
            PowerControlConfirmationDenialReason.ConflictingProvenance => PowerGuardedExecutionDenialReason.ConflictingProvenance,
            PowerControlConfirmationDenialReason.EvidenceStale => PowerGuardedExecutionDenialReason.EvidenceStale,
            PowerControlConfirmationDenialReason.EvidenceTimestampInvalid => PowerGuardedExecutionDenialReason.EvidenceTimestampInvalid,
            PowerControlConfirmationDenialReason.SimulatedEvidence => PowerGuardedExecutionDenialReason.SimulatedEvidence,
            PowerControlConfirmationDenialReason.EvidenceChanged => PowerGuardedExecutionDenialReason.EvidenceChanged,
            PowerControlConfirmationDenialReason.WrongOperation => PowerGuardedExecutionDenialReason.WrongOperation,
            _ => PowerGuardedExecutionDenialReason.PreviewDenied
        });

    internal static PowerGuardedExecutionResult CanceledResult() =>
        new(PowerGuardedExecutionOutcome.Canceled, PowerGuardedExecutionDenialReason.Canceled, "guarded", "canceled", null, null, null, DateTimeOffset.UtcNow);

    internal static PowerGuardedExecutionResult UnsupportedResult(string operation, string errorCode) =>
        new(PowerGuardedExecutionOutcome.Unsupported, PowerGuardedExecutionDenialReason.None, operation, errorCode, null, null, null, DateTimeOffset.UtcNow);

    internal static PowerGuardedExecutionResult SucceededResult(
        string operation,
        Guid? actualActiveSchemeGuid,
        PowerTimeout? readBackTimeout,
        DateTimeOffset completedAtUtc) =>
        new(PowerGuardedExecutionOutcome.Succeeded, PowerGuardedExecutionDenialReason.None, operation, null, null, actualActiveSchemeGuid, readBackTimeout, completedAtUtc);

    internal static PowerGuardedExecutionResult FailedResult(
        PowerGuardedExecutionOutcome outcome,
        string operation,
        string errorCode,
        string? detail,
        Guid? actualActiveSchemeGuid,
        PowerTimeout? readBackTimeout,
        DateTimeOffset completedAtUtc) =>
        new(outcome, PowerGuardedExecutionDenialReason.None, operation, errorCode, detail, actualActiveSchemeGuid, readBackTimeout, completedAtUtc);
}
