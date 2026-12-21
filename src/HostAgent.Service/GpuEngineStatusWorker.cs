using HostAgent.Core.Dashboard;
using HostAgent.Core.Models.Telemetry;
using HostAgent.Infrastructure.Collectors;
using Microsoft.Extensions.Hosting;

namespace HostAgent.Service;

public sealed class GpuEngineStatusCache
{
    public static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(15);
    private ViewGpuEngineStatus? latest;

    public ViewGpuEngineStatus Read(DateTimeOffset now) => Age(Volatile.Read(ref latest), now)
        ?? new(WindowsGpuEngineCounterReader.Source, "unavailable", null, "waiting_for_sample", []);

    public void Publish(GpuEngineTelemetry report, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var engines = report.Engines.Take(WindowsGpuEngineCounterReader.MaximumEngineInstances)
            .Select(engine => new ViewGpuEngineUtilization(
                System.Text.Encoding.UTF8.GetByteCount(engine.ProviderKey) <= WindowsGpuEngineCounterReader.MaximumProviderKeyUtf8Bytes
                    ? engine.ProviderKey : string.Empty,
                engine.State,
                engine.Reason,
                engine.State == "available" && engine.UtilizationPercent is >= 0 and <= 100
                    && double.IsFinite(engine.UtilizationPercent.Value) ? engine.UtilizationPercent : null))
            .ToArray();
        Interlocked.Exchange(ref latest, new(report.Source, report.State, report.ObservedAtUtc, report.Reason,
            Array.AsReadOnly(engines)));
    }

    private static ViewGpuEngineStatus? Age(ViewGpuEngineStatus? value, DateTimeOffset now)
    {
        if (value is null) return null;
        if (value.ObservedAtUtc is not { } at)
            return WithoutValues(value, "unknown", "invalid_sample_time");
        if (at > now)
            return WithoutValues(value, "unknown", "invalid_sample_time");
        if (now - at > MaximumAge)
            return WithoutValues(value, "stale", "sample_expired");
        return value;
    }

    private static ViewGpuEngineStatus WithoutValues(ViewGpuEngineStatus value, string state, string reason) => value with
    {
        State = state,
        Reason = reason,
        Engines = Array.AsReadOnly(value.Engines.Select(engine => engine with
        {
            State = state,
            Reason = reason,
            UtilizationPercent = null
        }).ToArray())
    };
}

internal sealed class GpuEngineStatusWorker(
    GpuEngineStatusCache cache, IGpuEngineTelemetryReader reader, TimeProvider clock) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var worker = new ResilientWorker(async token =>
        {
            cache.Publish(await reader.ReadAsync(token), token);
        }, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(10), clock, code =>
        {
            if (!stoppingToken.IsCancellationRequested && code is "cycle_timeout" or "cycle_failed")
                cache.Publish(new(WindowsGpuEngineCounterReader.Source, "unavailable", clock.GetUtcNow(),
                    code == "cycle_timeout" ? "read_timeout" : "collector_unavailable", []), CancellationToken.None);
        });
        await worker.StartAsync(stoppingToken);
        await worker.ExecuteTask!;
    }
}
