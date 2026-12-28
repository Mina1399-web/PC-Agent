using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using HostAgent.Core.Dashboard;
using HostAgent.NotificationCenter.Models;
using HostAgent.NotificationCenter.Persistence;

namespace HostAgent.Desktop;

internal enum LocalIncidentSessionPresentationState
{
    Acknowledged,
    Rejected,
    Uncertain
}

internal sealed record LocalIncidentSessionPresentationEntry(
    long Sequence,
    NotificationSeverity Severity,
    string Code,
    DateTimeOffset ObservedAtUtc,
    DateTimeOffset RecordedAtUtc,
    LocalIncidentSessionPresentationState State);

internal sealed record LocalIncidentInAppPresentationEvidence(
    DashboardSnapshot Snapshot,
    NotificationPreferenceLoadResult Preferences,
    DateTimeOffset PreferenceAcquiredAtUtc,
    long Generation = 0);

// This sink is the only producer of local in-app presentation acknowledgements. It verifies the
// still-visible WPF surface and current exact candidate, inserts one bounded session row, and
// returns an exact acknowledgement only after that row is actually visible in the intended panel.
internal sealed class LocalIncidentInAppPresentationSink : ILocalIncidentPresentationSink
{
    internal const int MaximumSessionEntries = LocalIncidentPresentationCoordinator.MaximumSessionReceipts;

    private readonly FrameworkElement _surface;
    private readonly Panel _historyRows;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<LocalIncidentInAppPresentationEvidence?> _evidence;
    private readonly Func<LocalIncidentSessionPresentationEntry, string> _formatEntry;
    private readonly Func<string> _identityFactory;
    private readonly Func<bool>? _hostEligible;
    private readonly Action? _afterRowInserted;
    private readonly object _sync = new();
    private readonly List<LocalIncidentSessionPresentationEntry> _entries = [];
    private readonly Dictionary<long, TextBlock> _rowsBySequence = [];
    private readonly HashSet<long> _sequences = [];
    private readonly HashSet<string> _identities = new(StringComparer.Ordinal);
    private DateTimeOffset? _lastClockUtc;
    private bool _presenting;

    internal LocalIncidentInAppPresentationSink(
        FrameworkElement surface,
        Panel historyRows,
        Func<DateTimeOffset> clock,
        Func<LocalIncidentInAppPresentationEvidence?> evidence,
        Func<LocalIncidentSessionPresentationEntry, string> formatEntry,
        Func<bool>? hostEligible = null,
        Func<string>? identityFactory = null,
        Action? afterRowInserted = null)
    {
        _surface = surface ?? throw new ArgumentNullException(nameof(surface));
        _historyRows = historyRows ?? throw new ArgumentNullException(nameof(historyRows));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _evidence = evidence ?? throw new ArgumentNullException(nameof(evidence));
        _formatEntry = formatEntry ?? throw new ArgumentNullException(nameof(formatEntry));
        _hostEligible = hostEligible;
        _identityFactory = identityFactory ?? (static () => Guid.NewGuid().ToString("N"));
        _afterRowInserted = afterRowInserted;
    }

    internal int SessionEntryCount
    {
        get
        {
            lock (_sync) return _entries.Count;
        }
    }

    internal void RenderHistory()
    {
        if (!_surface.Dispatcher.CheckAccess() || _presenting) return;
        try
        {
            List<LocalIncidentSessionPresentationEntry> entries;
            lock (_sync) entries = _entries.ToList();
            _historyRows.Children.Clear();
            _rowsBySequence.Clear();
            foreach (var entry in entries)
            {
                var row = CreateRow(entry);
                _historyRows.Children.Add(row);
                _rowsBySequence[entry.Sequence] = row;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A presentation-history rendering failure must not become a presentation claim.
            _historyRows.Children.Clear();
            _rowsBySequence.Clear();
        }
    }

    internal void ApplyReceipt(LocalIncidentPresentationReceipt receipt)
    {
        if (receipt.Sequence <= 0 || receipt.Candidate is null ||
            receipt.Status == LocalIncidentPresentationReceiptStatus.Suppressed ||
            !_surface.Dispatcher.CheckAccess() || !_surface.IsLoaded)
            return;

        var state = receipt.Status switch
        {
            LocalIncidentPresentationReceiptStatus.Presented => LocalIncidentSessionPresentationState.Acknowledged,
            LocalIncidentPresentationReceiptStatus.Failed => LocalIncidentSessionPresentationState.Rejected,
            _ => LocalIncidentSessionPresentationState.Uncertain
        };
        try
        {
            TextBlock? updatedRow = null;
            LocalIncidentSessionPresentationEntry? updatedEntry = null;
            lock (_sync)
            {
                var index = _entries.FindIndex(entry => entry.Sequence == receipt.Sequence);
                if (index >= 0)
                {
                    if (state == LocalIncidentSessionPresentationState.Acknowledged &&
                        _entries[index].State != LocalIncidentSessionPresentationState.Acknowledged) return;
                    var nextEntry = _entries[index] with
                    {
                        RecordedAtUtc = receipt.RecordedAtUtc,
                        State = state
                    };
                    _entries[index] = nextEntry;
                    updatedEntry = nextEntry;
                    if (_rowsBySequence.TryGetValue(receipt.Sequence, out var existingRow))
                        updatedRow = existingRow;
                }
                else if (state != LocalIncidentSessionPresentationState.Acknowledged &&
                    _entries.Count < MaximumSessionEntries)
                {
                    var nextEntry = new LocalIncidentSessionPresentationEntry(
                        receipt.Sequence,
                        receipt.Candidate.Severity,
                        receipt.Candidate.Code,
                        receipt.Candidate.AtUtc,
                        receipt.RecordedAtUtc,
                        state);
                    var row = CreateRow(nextEntry);
                    _historyRows.Children.Add(row);
                    _rowsBySequence[receipt.Sequence] = row;
                    _entries.Add(nextEntry);
                    updatedEntry = nextEntry;
                }
            }
            if (updatedRow is not null && updatedEntry is not null)
                updatedRow.Text = _formatEntry(updatedEntry);
            _surface.UpdateLayout();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Keep the prior truthful state if a later receipt cannot be rendered.
        }
    }

    public LocalIncidentPresentationAcknowledgement? Present(LocalIncidentPresentationRequest request)
    {
        if (request.Sequence <= 0) return Rejected(request);
        lock (_sync)
        {
            if (_presenting) return Conflicted(request);
            _presenting = true;
        }

        var insertedSequence = 0L;
        try
        {
            if (!_surface.Dispatcher.CheckAccess()) return Unavailable(request);
            if (!IsSurfaceAvailable()) return Rejected(request);

            DateTimeOffset now;
            try { now = _clock().ToUniversalTime(); }
            catch (Exception error) when (error is not OutOfMemoryException) { return Unavailable(request); }
            if (now <= DateTimeOffset.UnixEpoch || _lastClockUtc is { } last && now < last)
                return Unavailable(request);
            _lastClockUtc = now;

            var evidence = _evidence();
            if (evidence is null) return Unavailable(request);
            LocalIncidentNotificationResult current;
            try
            {
                current = LocalIncidentNotificationAdapter.Evaluate(
                    evidence.Snapshot,
                    IsSurfaceAvailable(),
                    evidence.Preferences,
                    evidence.PreferenceAcquiredAtUtc,
                    now);
            }
            catch (Exception error) when (error is not OutOfMemoryException) { return Unavailable(request); }
            if (!current.Candidates.Any(candidate => candidate == request.Candidate)) return Rejected(request);

            string identity;
            try { identity = _identityFactory(); }
            catch (Exception error) when (error is not OutOfMemoryException) { return Unavailable(request); }
            if (!LocalIncidentPresentationAcknowledgement.IsValidDedupIdentity(identity)) return Unavailable(request);

            LocalIncidentSessionPresentationEntry entry;
            lock (_sync)
            {
                if (_sequences.Count >= MaximumSessionEntries || _sequences.Contains(request.Sequence))
                    return Rejected(request);
                if (_identities.Contains(identity)) return Unavailable(request);
                entry = new LocalIncidentSessionPresentationEntry(
                    request.Sequence,
                    request.Candidate.Severity,
                    request.Candidate.Code,
                    request.Candidate.AtUtc,
                    now,
                    LocalIncidentSessionPresentationState.Uncertain);
            }

            var row = CreateRow(entry);
            if (!RevalidateExactEvidence(evidence, request)) return Unavailable(request);
            _historyRows.Children.Add(row);
            lock (_sync)
            {
                _entries.Add(entry);
                _rowsBySequence[entry.Sequence] = row;
                insertedSequence = entry.Sequence;
            }
            _surface.UpdateLayout();
            _afterRowInserted?.Invoke();
            var rendered = IsRendered(row);
            if (!rendered && HasProvenZeroViewportOverlap(row))
            {
                RemoveEntry(insertedSequence);
                return NotVisible(request);
            }
            lock (_sync)
            {
                // A partially visible or uncertain row may have been seen, so keep its attempt one-shot.
                _sequences.Add(entry.Sequence);
                _identities.Add(identity);
            }
            if (!rendered || !RevalidateExactEvidence(evidence, request))
            {
                RemoveEntry(insertedSequence);
                return Unavailable(request);
            }
            // Validate the acknowledged label and its final layout too, not the tentative row.
            var acknowledged = entry with { State = LocalIncidentSessionPresentationState.Acknowledged };
            row.Text = _formatEntry(acknowledged);
            _surface.UpdateLayout();
            if (!IsRendered(row) || !RevalidateExactEvidence(evidence, request))
            {
                RemoveEntry(insertedSequence);
                return Unavailable(request);
            }
            lock (_sync)
            {
                var index = _entries.FindIndex(item => item.Sequence == insertedSequence);
                if (index < 0) return Unavailable(request);
                _entries[index] = acknowledged;
            }
            return new LocalIncidentPresentationAcknowledgement(
                LocalIncidentPresentationAckOutcome.Presented,
                request.Candidate,
                identity,
                request.Sequence);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (insertedSequence > 0) RemoveEntry(insertedSequence);
            return Unavailable(request);
        }
        finally
        {
            lock (_sync) _presenting = false;
        }
    }

    private bool RevalidateExactEvidence(LocalIncidentInAppPresentationEvidence prior, LocalIncidentPresentationRequest request)
    {
        if (!IsSurfaceAvailable()) return false;
        var now = _clock().ToUniversalTime();
        if (now <= DateTimeOffset.UnixEpoch || _lastClockUtc is { } last && now < last) return false;
        _lastClockUtc = now;
        var latest = _evidence();
        return latest is not null && ReferenceEquals(latest.Snapshot, prior.Snapshot) &&
            ReferenceEquals(latest.Preferences, prior.Preferences) &&
            latest.PreferenceAcquiredAtUtc == prior.PreferenceAcquiredAtUtc && latest.Generation == prior.Generation &&
            LocalIncidentNotificationAdapter.Evaluate(latest.Snapshot, true, latest.Preferences,
                latest.PreferenceAcquiredAtUtc, now).Candidates.Contains(request.Candidate);
    }

    private bool IsSurfaceAvailable()
    {
        if (!_surface.IsLoaded || !_surface.IsVisible || !_historyRows.IsVisible ||
            PresentationSource.FromVisual(_surface) is null)
            return false;
        if (Window.GetWindow(_surface) is not { IsVisible: true } window ||
            window.WindowState == WindowState.Minimized)
            return false;
        try { return _hostEligible?.Invoke() != false; }
        catch (Exception error) when (error is not OutOfMemoryException) { return false; }
    }

    private bool IsRendered(TextBlock row) =>
        ReferenceEquals(row.Parent, _historyRows) && IsInVisualTree(_historyRows) && row.IsVisible &&
        row.ActualHeight > 0 && row.ActualWidth > 0 && PresentationSource.FromVisual(row) is not null &&
        IsSurfaceAvailable() && IsInsideVisibleViewport(row);

    private bool HasProvenZeroViewportOverlap(TextBlock row)
    {
        // Missing/detached/unmeasured rows do not prove that no text was visible; keep those
        // attempts one-shot. Retry is allowed only after a concrete clipping boundary proves zero overlap.
        if (!ReferenceEquals(row.Parent, _historyRows) || !IsInVisualTree(_historyRows) || !row.IsVisible ||
            row.ActualHeight <= 0 || row.ActualWidth <= 0 || PresentationSource.FromVisual(row) is null ||
            !IsSurfaceAvailable())
            return false;

        var bounds = new Rect(new Point(), row.RenderSize);
        for (var current = System.Windows.Media.VisualTreeHelper.GetParent(row);
            current is System.Windows.Media.Visual parent;
            current = System.Windows.Media.VisualTreeHelper.GetParent(parent))
        {
            var transformed = row.TransformToAncestor(parent).TransformBounds(bounds);
            if (parent is FrameworkElement element &&
                (element.ClipToBounds || element is Window || element is ScrollContentPresenter) &&
                !new Rect(new Point(), element.RenderSize).IntersectsWith(transformed))
                return true;
            if (System.Windows.Media.VisualTreeHelper.GetClip(parent) is { } clip &&
                !clip.Bounds.IntersectsWith(transformed))
                return true;
        }
        return false;
    }

    private static bool IsInsideVisibleViewport(FrameworkElement row)
    {
        var bounds = new Rect(new Point(), row.RenderSize);
        for (var current = System.Windows.Media.VisualTreeHelper.GetParent(row);
            current is System.Windows.Media.Visual parent;
            current = System.Windows.Media.VisualTreeHelper.GetParent(parent))
        {
            var transformed = row.TransformToAncestor(parent).TransformBounds(bounds);
            if (parent is FrameworkElement element &&
                (element.ClipToBounds || element is Window || element is ScrollContentPresenter) &&
                !new Rect(new Point(), element.RenderSize).Contains(transformed))
                return false;
            if (System.Windows.Media.VisualTreeHelper.GetClip(parent) is { } clip &&
                !clip.Bounds.Contains(transformed))
                return false;
            if (parent is UIElement { Opacity: <= 0 }) return false;
        }
        return true;
    }

    private static bool IsInVisualTree(DependencyObject child)
    {
        for (DependencyObject? current = child; current is not null;
             current = System.Windows.Media.VisualTreeHelper.GetParent(current))
        {
            if (current is Window) return true;
        }
        return false;
    }

    private TextBlock CreateRow(LocalIncidentSessionPresentationEntry entry) =>
        new()
        {
            Margin = new Thickness(0, 2, 0, 0),
            Text = _formatEntry(entry),
            TextWrapping = TextWrapping.Wrap
        };

    private void RemoveEntry(long sequence)
    {
        lock (_sync)
        {
            _entries.RemoveAll(entry => entry.Sequence == sequence);
            // Claims are permanent until this sink instance ends, even after an uncertain side effect.
            if (_rowsBySequence.Remove(sequence, out var row)) _historyRows.Children.Remove(row);
        }
    }

    private static LocalIncidentPresentationAcknowledgement Rejected(LocalIncidentPresentationRequest request) =>
        new(
            LocalIncidentPresentationAckOutcome.Rejected,
            request.Candidate,
            null,
            request.Sequence);

    private static LocalIncidentPresentationAcknowledgement Unavailable(LocalIncidentPresentationRequest request) =>
        new(
            LocalIncidentPresentationAckOutcome.Unavailable,
            request.Candidate,
            null,
            request.Sequence);

    private static LocalIncidentPresentationAcknowledgement NotVisible(LocalIncidentPresentationRequest request) =>
        new(
            LocalIncidentPresentationAckOutcome.NotVisible,
            request.Candidate,
            null,
            request.Sequence);

    private static LocalIncidentPresentationAcknowledgement Conflicted(LocalIncidentPresentationRequest request) =>
        new(
            LocalIncidentPresentationAckOutcome.Conflicted,
            request.Candidate,
            null,
            request.Sequence);

}
