namespace HostAgent.AutomationCenter;

public sealed record LedgerEvent(
    string TargetId,
    RuleId RuleId,
    LedgerEventKind Kind,
    DateTimeOffset OccurredAtUtc);

public enum LedgerEligibilityStatus
{
    Allowed,
    HumanEscalationRequired,
    TargetOverlap,
    CooldownActive,
    AttemptLimitReached,
    RateLimitReached,
    CapacityExhausted
}

public sealed record ExecutionLedgerDecision(
    bool Allowed,
    LedgerEligibilityStatus Status,
    string? EscalationReasonKey)
{
    public static ExecutionLedgerDecision Allow() => new(true, LedgerEligibilityStatus.Allowed, null);

    public static ExecutionLedgerDecision Deny(LedgerEligibilityStatus status, string? escalationReasonKey = null) =>
        new(false, status, escalationReasonKey);
}

public sealed class ExecutionLedger
{
    private const int RequiredEventSlotsPerExecution = 2;
    private readonly object _gate = new();
    private readonly Queue<LedgerEvent> _events = new();
    private readonly Dictionary<string, string> _activeTargets = new(StringComparer.Ordinal);
    private readonly Dictionary<(RuleId RuleId, string TargetId), string> _escalations = new();
    private readonly int _maxEvents;

    public ExecutionLedger(int maxEvents = AutomationConstants.DefaultMaxLedgerEvents)
    {
        if (maxEvents is < AutomationConstants.MinLedgerEvents or > AutomationConstants.MaxLedgerEvents)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEvents));
        }

        _maxEvents = maxEvents;
    }

    public int EventCount
    {
        get
        {
            lock (_gate)
            {
                return _events.Count;
            }
        }
    }

    public bool TryBeginTargetOperation(string targetId, string operationId)
    {
        if (string.IsNullOrWhiteSpace(targetId) || string.IsNullOrWhiteSpace(operationId))
        {
            return false;
        }

        lock (_gate)
        {
            if (_activeTargets.ContainsKey(targetId))
            {
                return false;
            }

            _activeTargets.Add(targetId, operationId);
            return true;
        }
    }

    public bool EndTargetOperation(string targetId, string operationId)
    {
        if (string.IsNullOrWhiteSpace(targetId) || string.IsNullOrWhiteSpace(operationId))
        {
            return false;
        }

        lock (_gate)
        {
            if (_activeTargets.TryGetValue(targetId, out var activeOperation) && string.Equals(activeOperation, operationId, StringComparison.Ordinal))
            {
                _activeTargets.Remove(targetId);
                return true;
            }

            return false;
        }
    }

    public bool IsTargetBusy(string targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId))
        {
            return false;
        }

        lock (_gate)
        {
            return _activeTargets.ContainsKey(targetId);
        }
    }

    public bool IsCapacityExhausted
    {
        get
        {
            lock (_gate)
            {
                return !HasExecutionCapacityLocked();
            }
        }
    }

    public ExecutionLedgerDecision EvaluateEligibility(
        RuleId ruleId,
        string targetId,
        DateTimeOffset nowUtc,
        RuleConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ValidateTimestamp(nowUtc);

        lock (_gate)
        {
            return EvaluateEligibilityLocked(ruleId, targetId, nowUtc, configuration);
        }
    }

    public ExecutionLedgerDecision TryReserveExecution(
        RuleId ruleId,
        string targetId,
        string operationId,
        DateTimeOffset occurredAtUtc,
        RuleConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (string.IsNullOrWhiteSpace(targetId))
        {
            throw new ArgumentException("target_required", nameof(targetId));
        }

        if (string.IsNullOrWhiteSpace(operationId))
        {
            throw new ArgumentException("operation_required", nameof(operationId));
        }

        var timestamp = ValidateTimestamp(occurredAtUtc);
        lock (_gate)
        {
            var decision = EvaluateEligibilityLocked(ruleId, targetId, timestamp, configuration);
            if (!decision.Allowed)
            {
                return decision;
            }

            _activeTargets.Add(targetId, operationId);
            _events.Enqueue(new LedgerEvent(targetId, ruleId, LedgerEventKind.Attempt, timestamp));
            _events.Enqueue(new LedgerEvent(targetId, ruleId, LedgerEventKind.Execution, timestamp));
            return ExecutionLedgerDecision.Allow();
        }
    }

    public bool RecordAttempt(RuleId ruleId, string targetId, DateTimeOffset occurredAtUtc) =>
        AddEvent(new LedgerEvent(targetId, ruleId, LedgerEventKind.Attempt, ValidateTimestamp(occurredAtUtc)));

    public bool RecordExecution(RuleId ruleId, string targetId, DateTimeOffset occurredAtUtc) =>
        AddEvent(new LedgerEvent(targetId, ruleId, LedgerEventKind.Execution, ValidateTimestamp(occurredAtUtc)));

    public void MarkHumanEscalationRequired(RuleId ruleId, string targetId, string reasonKey)
    {
        if (string.IsNullOrWhiteSpace(targetId))
        {
            return;
        }

        lock (_gate)
        {
            _escalations[(ruleId, targetId)] = string.IsNullOrWhiteSpace(reasonKey) ? AutomationTextKeys.ValidationInvalidInput : reasonKey;
        }
    }

    public bool HasHumanEscalation(RuleId ruleId, string targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId))
        {
            return false;
        }

        lock (_gate)
        {
            return _escalations.ContainsKey((ruleId, targetId));
        }
    }

    public string? GetHumanEscalationReasonKey(RuleId ruleId, string targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId))
        {
            return null;
        }

        lock (_gate)
        {
            return _escalations.TryGetValue((ruleId, targetId), out var reason) ? reason : null;
        }
    }

    public void ClearHumanEscalation(RuleId ruleId, string targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId))
        {
            return;
        }

        lock (_gate)
        {
            _escalations.Remove((ruleId, targetId));
        }
    }

    public DateTimeOffset? GetLastAttemptAt(RuleId ruleId, string targetId)
    {
        lock (_gate)
        {
            DateTimeOffset? latest = null;
            foreach (var ledgerEvent in _events)
            {
                if (ledgerEvent.Kind == LedgerEventKind.Attempt &&
                    ledgerEvent.RuleId == ruleId &&
                    string.Equals(ledgerEvent.TargetId, targetId, StringComparison.Ordinal) &&
                    (latest is null || ledgerEvent.OccurredAtUtc > latest.Value))
                {
                    latest = ledgerEvent.OccurredAtUtc;
                }
            }

            return latest;
        }
    }

    public int CountAttempts(RuleId ruleId, string targetId, DateTimeOffset nowUtc, TimeSpan window) =>
        CountEvents(ruleId, targetId, LedgerEventKind.Attempt, nowUtc, window);

    public int CountExecutions(RuleId ruleId, string targetId, DateTimeOffset nowUtc, TimeSpan window) =>
        CountEvents(ruleId, targetId, LedgerEventKind.Execution, nowUtc, window);

    public void Clear()
    {
        lock (_gate)
        {
            _events.Clear();
            _activeTargets.Clear();
            _escalations.Clear();
        }
    }

    private int CountEvents(RuleId ruleId, string targetId, LedgerEventKind kind, DateTimeOffset nowUtc, TimeSpan window)
    {
        if (window <= TimeSpan.Zero)
        {
            return 0;
        }

        lock (_gate)
        {
            return CountEventsLocked(ruleId, targetId, kind, nowUtc, window);
        }
    }

    private ExecutionLedgerDecision EvaluateEligibilityLocked(
        RuleId ruleId,
        string targetId,
        DateTimeOffset nowUtc,
        RuleConfiguration configuration)
    {
        if (!string.IsNullOrWhiteSpace(targetId) && _escalations.TryGetValue((ruleId, targetId), out var escalationReason))
        {
            return ExecutionLedgerDecision.Deny(LedgerEligibilityStatus.HumanEscalationRequired, escalationReason);
        }

        if (!string.IsNullOrWhiteSpace(targetId) && _activeTargets.ContainsKey(targetId))
        {
            return ExecutionLedgerDecision.Deny(LedgerEligibilityStatus.TargetOverlap);
        }

        if (!HasExecutionCapacityLocked())
        {
            return ExecutionLedgerDecision.Deny(LedgerEligibilityStatus.CapacityExhausted);
        }

        var lastAttempt = FindLastAttemptLocked(ruleId, targetId);
        if (lastAttempt is { } latest && IsCooldownActive(latest, nowUtc, configuration.Cooldown))
        {
            return ExecutionLedgerDecision.Deny(LedgerEligibilityStatus.CooldownActive);
        }

        if (CountEventsLocked(ruleId, targetId, LedgerEventKind.Attempt, nowUtc, configuration.RateWindow) >= configuration.MaxAttemptsPerWindow)
        {
            return ExecutionLedgerDecision.Deny(LedgerEligibilityStatus.AttemptLimitReached);
        }

        if (CountEventsLocked(ruleId, targetId, LedgerEventKind.Execution, nowUtc, configuration.RateWindow) >= configuration.MaxExecutionsPerWindow)
        {
            return ExecutionLedgerDecision.Deny(LedgerEligibilityStatus.RateLimitReached);
        }

        return ExecutionLedgerDecision.Allow();
    }

    private int CountEventsLocked(RuleId ruleId, string targetId, LedgerEventKind kind, DateTimeOffset nowUtc, TimeSpan window)
    {
        if (window <= TimeSpan.Zero)
        {
            return 0;
        }

        var count = 0;
        foreach (var ledgerEvent in _events)
        {
            if (ledgerEvent.Kind == kind &&
                ledgerEvent.RuleId == ruleId &&
                string.Equals(ledgerEvent.TargetId, targetId, StringComparison.Ordinal) &&
                IsWithinWindow(ledgerEvent.OccurredAtUtc, nowUtc, window))
            {
                count++;
            }
        }

        return count;
    }

    private DateTimeOffset? FindLastAttemptLocked(RuleId ruleId, string targetId)
    {
        DateTimeOffset? latest = null;
        foreach (var ledgerEvent in _events)
        {
            if (ledgerEvent.Kind == LedgerEventKind.Attempt &&
                ledgerEvent.RuleId == ruleId &&
                string.Equals(ledgerEvent.TargetId, targetId, StringComparison.Ordinal) &&
                (latest is null || ledgerEvent.OccurredAtUtc > latest.Value))
            {
                latest = ledgerEvent.OccurredAtUtc;
            }
        }

        return latest;
    }

    private bool HasExecutionCapacityLocked() => _events.Count + RequiredEventSlotsPerExecution <= _maxEvents;

    private static bool IsCooldownActive(DateTimeOffset lastAttemptUtc, DateTimeOffset nowUtc, TimeSpan cooldown)
    {
        if (lastAttemptUtc > nowUtc)
        {
            return true;
        }

        return nowUtc - lastAttemptUtc < cooldown;
    }

    private static bool IsWithinWindow(DateTimeOffset occurredAtUtc, DateTimeOffset nowUtc, TimeSpan window)
    {
        if (occurredAtUtc > nowUtc)
        {
            return true;
        }

        return nowUtc - occurredAtUtc < window;
    }

    private bool AddEvent(LedgerEvent ledgerEvent)
    {
        lock (_gate)
        {
            if (_events.Count >= _maxEvents)
            {
                return false;
            }

            _events.Enqueue(ledgerEvent);
            return true;
        }
    }

    private static DateTimeOffset ValidateTimestamp(DateTimeOffset timestamp)
    {
        if (timestamp == default || timestamp.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("non_utc_timestamp", nameof(timestamp));
        }

        return timestamp;
    }
}
