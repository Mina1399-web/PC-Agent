using HostAgent.Core.Dashboard;
using HostAgent.Infrastructure.Collectors;
using Microsoft.Extensions.Hosting;

namespace HostAgent.Service;

internal sealed record VolumeDiskTopologySnapshot(
    Guid? ObservationId,
    ViewDataState State,
    VolumeDiskTopologyReport? Current,
    VolumeDiskTopologyReport? Prior);

internal sealed class VolumeDiskTopologyCache
{
    private const string WorkerSource = "volume_disk_topology_worker";
    private static readonly TimeSpan MaximumAge = TimeSpan.FromHours(2);

    private readonly object _gate = new();
    private VolumeDiskTopologySnapshot _snapshot = new(
        null, new(WorkerSource, null, "unknown", "waiting_for_sample"), null, null);

    public VolumeDiskTopologySnapshot Read(DateTimeOffset now)
    {
        lock (_gate)
            return _snapshot = Normalize(_snapshot, now);
    }

    public void Publish(VolumeDiskTopologyReport report, DateTimeOffset now, CancellationToken token)
    {
        var state = report.State;
        if (state.AtUtc > now || state.AtUtc is null && state.Status is ("available" or "partial"))
        {
            Publish(new VolumeDiskTopologySnapshot(
                report.ObservationId, RejectedTime(state, "invalid_sample_time"), null, null), now, token);
            return;
        }

        if (state.Status is not ("available" or "partial"))
        {
            Publish(new VolumeDiskTopologySnapshot(report.ObservationId, state, null, null), now, token);
            return;
        }

        if (state.AtUtc is { } at && now - at > MaximumAge)
            Publish(new VolumeDiskTopologySnapshot(
                report.ObservationId, RejectedTime(state, "sample_expired"), null, report), now, token);
        else
            Publish(new VolumeDiskTopologySnapshot(report.ObservationId, state, report, null), now, token);
    }

    public void PublishUnavailable(DateTimeOffset at, string reason) =>
        Publish(new VolumeDiskTopologySnapshot(
            null, new(WorkerSource, at, "unavailable", reason), null, null), at, CancellationToken.None);

    private void Publish(VolumeDiskTopologySnapshot observation, DateTimeOffset now, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            var snapshot = Normalize(_snapshot, now);

            // Keep at most one earlier report, whole. Disk numbers are scoped
            // to its ObservationId and cannot be joined with the current map.
            var previous = snapshot.Current is { } current && current.ObservationId != observation.ObservationId
                ? Newest(current, snapshot.Prior) : snapshot.Prior;
            _snapshot = observation with { Prior = Newest(observation.Prior, previous) };
        }
    }

    private static VolumeDiskTopologySnapshot Normalize(VolumeDiskTopologySnapshot snapshot, DateTimeOffset now)
    {
        var prior = snapshot.Prior?.State.AtUtc <= now ? snapshot.Prior : null;
        var current = snapshot.Current;
        if (current is null)
            return snapshot with { Prior = prior };

        if (current.State.AtUtc is not { } at)
            return snapshot with
            {
                State = RejectedTime(snapshot.State, "invalid_sample_time"),
                Current = null,
                Prior = prior
            };

        if (at > now)
            return snapshot with
            {
                State = RejectedTime(snapshot.State, "invalid_sample_time"),
                Current = null,
                Prior = prior
            };

        if (now - at > MaximumAge)
            return snapshot with
            {
                State = RejectedTime(snapshot.State, "sample_expired"),
                Current = null,
                Prior = Newest(current, prior)
            };

        return snapshot with { Prior = prior };
    }

    private static ViewDataState RejectedTime(ViewDataState state, string reason) =>
        state with { Status = "stale", Reason = reason };

    private static VolumeDiskTopologyReport? Newest(VolumeDiskTopologyReport? first, VolumeDiskTopologyReport? second) =>
        first is not null && (second is null || first.State.AtUtc >= second.State.AtUtc) ? first : second;
}

internal sealed class VolumeDiskTopologyWorker(
    VolumeDiskTopologyCache cache, WindowsVolumeDiskTopologyReader reader, TimeProvider clock) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The provider limits its native request and shares a pending native
        // read across calls. ResilientWorker also prevents overlapping cycles.
        using var worker = new ResilientWorker(
            async token =>
            {
                var observation = await reader.ReadAsync(token);
                cache.Publish(observation, clock.GetUtcNow(), token);
            },
            TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(5), clock, code =>
            {
                if (stoppingToken.IsCancellationRequested) return;
                if (code is "cycle_timeout" or "cycle_failed")
                    cache.PublishUnavailable(clock.GetUtcNow(),
                        code == "cycle_timeout" ? "read_timeout" : "collector_unavailable");
            });
        await worker.StartAsync(stoppingToken);
        await worker.ExecuteTask!;
    }
}
