using HostAgent.Core.Dashboard;
using HostAgent.Core.Contracts;
using HostAgent.Core.Models.Security;
using HostAgent.Infrastructure.Collectors;
using Microsoft.Extensions.Hosting;

namespace HostAgent.Service;

public sealed class SecureBootStatusCache : ISecureBootStatusEvidenceSource
{
    public static readonly TimeSpan MaximumAge = SecureBootStatusEvidence.MaximumAge;
    private ViewSecureBootStatus? latest;

    public ViewSecureBootStatus Read(DateTimeOffset now) => At(Volatile.Read(ref latest), now)
        ?? new(WindowsSecureBootStatusReader.Source, "unavailable", null, "waiting_for_sample", null, null);

    public SecureBootStatusEvidence ReadDiagnosticStatus(DateTimeOffset nowUtc)
    {
        var value = Read(nowUtc);
        return new(value.Source, value.State, value.ObservedAtUtc, value.Reason, value.Enabled, value.Capable);
    }

    public void Publish(SecureBootStatus report, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Interlocked.Exchange(ref latest, new(report.Source,
            report.State == "unavailable" && report.Reason == "access_denied"
                ? "access_denied" : report.State,
            report.ObservedAtUtc, report.Reason, report.Enabled, report.Capable));
    }

    private static ViewSecureBootStatus? At(ViewSecureBootStatus? value, DateTimeOffset now)
    {
        if (value is null) return null;
        if (value.ObservedAtUtc is not { } at || at > now)
            return value with { State = "stale", Reason = "invalid_sample", Enabled = null, Capable = null };
        if (now - at > MaximumAge)
            return value with { State = "stale", Reason = "sample_expired", Enabled = null, Capable = null };
        return value;
    }
}

internal sealed class SecureBootStatusWorker(
    SecureBootStatusCache cache, WindowsSecureBootStatusReader reader, TimeProvider clock) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var worker = new ResilientWorker(token =>
        {
            cache.Publish(reader.Read(clock.GetUtcNow()), token);
            return Task.CompletedTask;
        }, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5), clock, code =>
        {
            if (!stoppingToken.IsCancellationRequested && code is "cycle_timeout" or "cycle_failed")
                cache.Publish(new(WindowsSecureBootStatusReader.Source, clock.GetUtcNow(), "unavailable",
                    code == "cycle_timeout" ? "read_timeout" : "collector_unavailable", null, null),
                    CancellationToken.None);
        });
        await worker.StartAsync(stoppingToken);
        await worker.ExecuteTask!;
    }
}
