using HostAgent.NotificationCenter.Models;

namespace HostAgent.NotificationCenter.Simulation;

public sealed record SimulationCooldownGate(
    NotificationChannel Channel,
    string TargetId,
    long Revision,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset RetryAfterUtc);

public sealed class MockCooldownState
{
    public const int DefaultMaxEntries = 64;
    private readonly object _gate = new();
    private readonly List<SimulationCooldownGate> _gates = [];
    private readonly int _maxEntries;

    public MockCooldownState(int maxEntries = DefaultMaxEntries)
    {
        if (maxEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries));
        }

        _maxEntries = maxEntries;
    }

    public int MaxEntries => _maxEntries;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _gates.Count;
            }
        }
    }

    public SimulationCooldownGate? FindActive(
        NotificationChannel channel,
        ConfigTarget target,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(target);
        lock (_gate)
        {
            PruneExpired(nowUtc);
            for (var index = _gates.Count - 1; index >= 0; index--)
            {
                var gate = _gates[index];
                if (gate.Channel != channel ||
                    !string.Equals(gate.TargetId, target.TargetId, StringComparison.Ordinal) ||
                    gate.Revision != target.Revision)
                {
                    continue;
                }

                if (CooldownEvaluator.IsSuppressed(
                    nowUtc,
                    gate.CreatedAtUtc,
                    gate.RetryAfterUtc - gate.CreatedAtUtc))
                {
                    return gate;
                }
            }

            return null;
        }
    }

    public bool TryRecord(SimulationCooldownGate gate, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(gate);
        lock (_gate)
        {
            PruneExpired(nowUtc);
            var existingIndex = -1;
            for (var index = 0; index < _gates.Count; index++)
            {
                var existing = _gates[index];
                if (existing.Channel == gate.Channel &&
                    string.Equals(existing.TargetId, gate.TargetId, StringComparison.Ordinal) &&
                    existing.Revision == gate.Revision)
                {
                    existingIndex = index;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                _gates[existingIndex] = gate;
                return true;
            }

            if (_gates.Count >= _maxEntries)
            {
                return false;
            }

            _gates.Add(gate);
            return true;
        }
    }

    private void PruneExpired(DateTimeOffset nowUtc)
    {
        for (var index = _gates.Count - 1; index >= 0; index--)
        {
            if (nowUtc >= _gates[index].RetryAfterUtc)
            {
                _gates.RemoveAt(index);
            }
        }
    }
}
