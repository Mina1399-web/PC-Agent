using HostAgent.Core.Dashboard;
using HostAgent.Core.Contracts;
using HostAgent.Infrastructure.Collectors;
using HostAgent.Core.Models.Security;
using Microsoft.Extensions.Hosting;

namespace HostAgent.Service;

public sealed class DefenderStatusCache : IDefenderStatusEvidenceSource
{
    public static readonly TimeSpan MaximumAge = DefenderStatusEvidence.MaximumAge;
    private ViewDefenderStatus? latest;

    public ViewDefenderStatus Read(DateTimeOffset now) => At(Volatile.Read(ref latest), now)
        ?? new(WindowsDefenderStatusReader.Source, "unavailable", null, "waiting_for_sample", null, null, null, null);

    public DefenderStatusEvidence ReadDiagnosticStatus(DateTimeOffset now)
    {
        var value = Read(now);
        return new DefenderStatusEvidence(value.Source, value.State, value.ObservedAtUtc, value.Reason,
            value.RunningMode, value.AntimalwareServiceEnabled, value.RealTimeProtectionEnabled,
            value.OnAccessProtectionEnabled);
    }

    public void Publish(DefenderStatus report, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Interlocked.Exchange(ref latest, Project(report));
    }

    public static ViewDefenderStatus Project(DefenderStatus report) =>
        new(report.Source, report.State switch
        {
            "available" when report.RunningMode == "active" => "active",
            "available" when report.RunningMode is "passive" or "side_by_side_passive" => "passive",
            "available" => "partial",
            "unavailable" when report.Reason == "access_denied" => "access_denied",
            _ => report.State
        }, report.ObservedAtUtc, report.Reason, report.RunningMode,
        report.AntimalwareServiceEnabled, report.RealTimeProtectionEnabled, report.OnAccessProtectionEnabled);

    private static ViewDefenderStatus? At(ViewDefenderStatus? value, DateTimeOffset now)
    {
        if (value is null) return null;
        if (value.ObservedAtUtc is not { } at || at > now)
            return value with { State = "stale", Reason = "invalid_sample" };
        if (now - at > MaximumAge)
            return value with { State = "stale", Reason = "sample_expired" };
        return value;
    }
}

internal sealed class DefenderStatusWorker(
    DefenderStatusCache cache, WindowsDefenderStatusReader reader, TimeProvider clock) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var worker = new ResilientWorker(async token =>
        {
            var report = await reader.ReadAsync(token);
            cache.Publish(report, token);
        }, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5), clock, code =>
        {
            if (!stoppingToken.IsCancellationRequested && code is "cycle_timeout" or "cycle_failed")
                cache.Publish(new(WindowsDefenderStatusReader.Source, clock.GetUtcNow(), "unavailable",
                    code == "cycle_timeout" ? "read_timeout" : "collector_unavailable",
                    null, null, null, null), CancellationToken.None);
        });
        await worker.StartAsync(stoppingToken);
        await worker.ExecuteTask!;
    }
}
