using HostAgent.NotificationCenter.Models;

namespace HostAgent.NotificationCenter.Simulation;

public sealed class MockReceiptHistory
{
    public const int MaxEntries = 50;
    private readonly object _gate = new();
    private readonly List<SimulationReceipt> _receipts = [];

    public bool IsSeparateFromProductHistory => true;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _receipts.Count;
            }
        }
    }

    public IReadOnlyList<SimulationReceipt> ReadRecent(int limit = 20)
    {
        var take = Math.Clamp(limit, 1, MaxEntries);
        lock (_gate)
        {
            return _receipts
                .AsEnumerable()
                .Reverse()
                .Take(take)
                .ToArray();
        }
    }

    internal void Add(SimulationReceipt receipt)
    {
        lock (_gate)
        {
            if (_receipts.Count >= MaxEntries)
            {
                _receipts.RemoveAt(0);
            }

            _receipts.Add(receipt);
        }
    }
}
