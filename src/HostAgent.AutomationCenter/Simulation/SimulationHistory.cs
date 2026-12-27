using System.Collections.Immutable;

namespace HostAgent.AutomationCenter;

public sealed class SimulationHistory
{
    private readonly object _gate = new();
    private readonly LinkedList<SimulationReceipt> _receipts = new();

    public SimulationHistory(int maxReceipts = AutomationConstants.DefaultMaxHistoryReceipts)
    {
        if (maxReceipts is < AutomationConstants.MinHistoryReceipts or > AutomationConstants.MaxHistoryReceipts)
        {
            throw new ArgumentOutOfRangeException(nameof(maxReceipts));
        }

        MaxReceipts = maxReceipts;
    }

    public int MaxReceipts { get; }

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

    public void Add(SimulationReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        lock (_gate)
        {
            _receipts.AddLast(receipt);
            while (_receipts.Count > MaxReceipts)
            {
                _receipts.RemoveFirst();
            }
        }
    }

    public ImmutableArray<SimulationReceipt> Snapshot()
    {
        lock (_gate)
        {
            return _receipts.Reverse().ToImmutableArray();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _receipts.Clear();
        }
    }
}
