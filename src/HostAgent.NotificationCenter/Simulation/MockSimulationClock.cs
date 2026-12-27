namespace HostAgent.NotificationCenter.Simulation;

public sealed class MockSimulationClock : TimeProvider
{
    private readonly object _gate = new();
    private DateTimeOffset _now;

    public MockSimulationClock(DateTimeOffset startUtc)
    {
        _now = startUtc.ToUniversalTime();
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public void Advance(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration));
        }

        lock (_gate)
        {
            _now = _now.Add(duration);
        }
    }
}
