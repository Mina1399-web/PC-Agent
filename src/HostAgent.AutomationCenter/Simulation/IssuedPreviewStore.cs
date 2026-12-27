namespace HostAgent.AutomationCenter;

internal sealed class IssuedPreviewStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, SimulationPreview> _previews = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private readonly int _maxPreviews;

    public IssuedPreviewStore(int maxPreviews = AutomationConstants.DefaultMaxIssuedPreviews)
    {
        if (maxPreviews < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPreviews));
        }

        _maxPreviews = maxPreviews;
    }

    public void Add(SimulationPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        lock (_gate)
        {
            if (_previews.ContainsKey(preview.PreviewId))
            {
                _previews[preview.PreviewId] = preview;
                return;
            }

            _previews.Add(preview.PreviewId, preview);
            _order.Enqueue(preview.PreviewId);
            while (_previews.Count > _maxPreviews)
            {
                _previews.Remove(_order.Dequeue());
            }
        }
    }

    public bool TryGet(string previewId, out SimulationPreview? preview)
    {
        if (string.IsNullOrWhiteSpace(previewId))
        {
            preview = null;
            return false;
        }

        lock (_gate)
        {
            return _previews.TryGetValue(previewId, out preview);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _previews.Clear();
            _order.Clear();
        }
    }
}
