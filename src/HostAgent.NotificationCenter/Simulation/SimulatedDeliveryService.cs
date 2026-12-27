using System.Globalization;
using HostAgent.NotificationCenter.Models;

namespace HostAgent.NotificationCenter.Simulation;

public sealed class SimulatedDeliveryService
{
    private static readonly TimeSpan RetryableCooldown = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan UncertainCooldown = TimeSpan.FromMinutes(2);

    private readonly SimulationConfigurationStore _store;
    private readonly SimulatedPolicySnapshot _policy;
    private readonly SyntheticCredentialFlags _credentials;
    private readonly MockReceiptHistory _history;
    private readonly MockCooldownState _cooldowns;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private long _sequence;

    public SimulatedDeliveryService(
        SimulationConfigurationStore store,
        SimulatedPolicySnapshot policy,
        SyntheticCredentialFlags credentials,
        MockReceiptHistory history,
        TimeProvider? clock = null,
        MockCooldownState? cooldowns = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(history);
        _store = store;
        _policy = policy;
        _credentials = credentials;
        _history = history;
        _clock = clock ?? TimeProvider.System;
        _cooldowns = cooldowns ?? new MockCooldownState();
    }

    public SimulationReceipt RunTest(
        SimulationTestRequest? request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = _clock.GetUtcNow();
            var readback = _store.Read();
            if (request is null)
            {
                return Record(
                    NotificationChannel.LocalInApp,
                    target: null,
                    revision: null,
                    SimulationDeliveryOutcome.Denied,
                    SimulationCodes.RequestMissing,
                    now,
                    retryAfterUtc: null);
            }

            if (!request.Confirmed)
            {
                return Record(
                    request.Channel,
                    request.ExpectedTarget,
                    readback.Target?.Revision,
                    SimulationDeliveryOutcome.Denied,
                    SimulationCodes.ConfirmationRequired,
                    now,
                    retryAfterUtc: null);
            }

            if (!Enum.IsDefined(request.Channel))
            {
                return Record(
                    request.Channel,
                    request.ExpectedTarget,
                    readback.Target?.Revision,
                    SimulationDeliveryOutcome.Denied,
                    SimulationCodes.InvalidChannel,
                    now,
                    retryAfterUtc: null);
            }

            if (!Enum.IsDefined(request.Scenario))
            {
                return Record(
                    request.Channel,
                    request.ExpectedTarget,
                    readback.Target?.Revision,
                    SimulationDeliveryOutcome.Denied,
                    SimulationCodes.InvalidScenario,
                    now,
                    retryAfterUtc: null);
            }

            if (!readback.IsAvailable || readback.Target is null || readback.Preferences is null)
            {
                return Record(
                    request.Channel,
                    request.ExpectedTarget,
                    revision: null,
                    SimulationDeliveryOutcome.Denied,
                    ReadbackReason(readback.Availability),
                    now,
                    retryAfterUtc: null);
            }

            var expected = request.ExpectedTarget;
            if (expected is null || !expected.IsValid)
            {
                return Record(
                    request.Channel,
                    expected,
                    readback.Target.Revision,
                    SimulationDeliveryOutcome.Denied,
                    SimulationCodes.TargetMismatch,
                    now,
                    retryAfterUtc: null);
            }

            if (!string.Equals(expected.TargetId, readback.Target.TargetId, StringComparison.Ordinal))
            {
                return Record(
                    request.Channel,
                    expected,
                    readback.Target.Revision,
                    SimulationDeliveryOutcome.Denied,
                    SimulationCodes.TargetMismatch,
                    now,
                    retryAfterUtc: null);
            }

            if (expected.Revision != readback.Target.Revision)
            {
                return Record(
                    request.Channel,
                    expected,
                    readback.Target.Revision,
                    SimulationDeliveryOutcome.Denied,
                    SimulationCodes.RevisionConflict,
                    now,
                    retryAfterUtc: null);
            }

            var policy = PolicyEvaluator.Evaluate(_policy);
            var eligibility = EligibilityEvaluator.Evaluate(
                readback.Preferences,
                readback,
                policy,
                _credentials,
                request.Channel);
            if (!eligibility.WouldBeEligible)
            {
                return Record(
                    request.Channel,
                    readback.Target,
                    readback.Target.Revision,
                    SimulationDeliveryOutcome.Denied,
                    eligibility.ReasonCode,
                    now,
                    retryAfterUtc: null);
            }

            var activeGate = _cooldowns.FindActive(request.Channel, readback.Target, now);
            if (activeGate is not null)
            {
                return Record(
                    request.Channel,
                    readback.Target,
                    readback.Target.Revision,
                    SimulationDeliveryOutcome.Cooldown,
                    SimulationCodes.RetrySuppressed,
                    now,
                    activeGate.RetryAfterUtc);
            }

            var (outcome, code, nextRetryAfter) = request.Scenario switch
            {
                SimulationDeliveryScenario.Success => (
                    SimulationDeliveryOutcome.Success,
                    SimulationCodes.SimulationSuccess,
                    (DateTimeOffset?)null),
                SimulationDeliveryScenario.Denied => (
                    SimulationDeliveryOutcome.Denied,
                    SimulationCodes.SimulationDenied,
                    (DateTimeOffset?)null),
                SimulationDeliveryScenario.RetryableFailed => (
                    SimulationDeliveryOutcome.RetryableFailed,
                    SimulationCodes.SimulationRetryableFailed,
                    now + RetryableCooldown),
                SimulationDeliveryScenario.Uncertain => (
                    SimulationDeliveryOutcome.Uncertain,
                    SimulationCodes.SimulationUncertain,
                    now + UncertainCooldown),
                SimulationDeliveryScenario.Cooldown => (
                    SimulationDeliveryOutcome.Cooldown,
                    SimulationCodes.SimulationCooldown,
                    now + RetryableCooldown),
                _ => (
                    SimulationDeliveryOutcome.Denied,
                    SimulationCodes.InvalidScenario,
                    (DateTimeOffset?)null)
            };
            if (nextRetryAfter is DateTimeOffset gateRetryAfter)
            {
                var gate = new SimulationCooldownGate(
                    request.Channel,
                    readback.Target.TargetId,
                    readback.Target.Revision,
                    now,
                    gateRetryAfter);
                if (!_cooldowns.TryRecord(gate, now))
                {
                    return Record(
                        request.Channel,
                        readback.Target,
                        readback.Target.Revision,
                        SimulationDeliveryOutcome.Denied,
                        SimulationCodes.CooldownCapacityExceeded,
                        now,
                        retryAfterUtc: null);
                }
            }

            return Record(
                request.Channel,
                readback.Target,
                readback.Target.Revision,
                outcome,
                code,
                now,
                nextRetryAfter);
        }
    }

    private SimulationReceipt Record(
        NotificationChannel channel,
        ConfigTarget? target,
        long? revision,
        SimulationDeliveryOutcome outcome,
        string code,
        DateTimeOffset now,
        DateTimeOffset? retryAfterUtc)
    {
        var sequence = ++_sequence;
        var revisionText = revision?.ToString(CultureInfo.InvariantCulture) ?? "na";
        var receipt = new SimulationReceipt(
            ReceiptId: string.Create(
                CultureInfo.InvariantCulture,
                $"sim-{revisionText}-{(int)channel}-{sequence:D4}"),
            SimulationOnly: true,
            Label: SimulationCodes.SimulationLabel,
            Channel: channel,
            Target: target,
            Revision: revision,
            Outcome: outcome,
            Code: code,
            CreatedAtUtc: now,
            RetryAfterUtc: retryAfterUtc);
        _history.Add(receipt);
        return receipt;
    }

    private static string ReadbackReason(SimulationConfigAvailability availability) => availability switch
    {
        SimulationConfigAvailability.Missing => SimulationCodes.ReadbackMissing,
        SimulationConfigAvailability.Corrupt => SimulationCodes.ReadbackCorrupt,
        _ => SimulationCodes.ReadbackUncertain
    };
}
