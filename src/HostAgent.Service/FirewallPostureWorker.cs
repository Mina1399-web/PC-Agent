using HostAgent.Core.Dashboard;
using HostAgent.Core.Contracts;
using HostAgent.Infrastructure.Collectors;
using HostAgent.Core.Models.Security;
using Microsoft.Extensions.Hosting;

namespace HostAgent.Service;

public sealed class FirewallPostureCache : IFirewallPostureEvidenceSource
{
    public static readonly TimeSpan MaximumAge = FirewallPostureEvidence.MaximumAge;
    private ViewFirewallPosture? latest;

    public ViewFirewallPosture Read(DateTimeOffset now) => At(Volatile.Read(ref latest), now)
        ?? new(WindowsFirewallPostureReader.Source, "local_settings", null, "unavailable",
            "waiting_for_sample", null, []);

    public IReadOnlyList<FirewallPostureEvidence> ReadDiagnosticStatus(DateTimeOffset nowUtc)
    {
        var snapshot = Read(nowUtc);
        return snapshot.Profiles.Take(3).Select(profile => new FirewallPostureEvidence(
            snapshot.Source,
            snapshot.Scope,
            snapshot.State,
            snapshot.Reason,
            snapshot.ObservedAtUtc,
            snapshot.ActiveProfileMask,
            profile.Profile,
            profile.State,
            profile.Reason,
            profile.LocalEnabled)).ToArray();
    }

    public void Publish(LocalFirewallPosture report, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Interlocked.Exchange(ref latest, Project(report));
    }

    public static ViewFirewallPosture Project(LocalFirewallPosture report) =>
        new(report.Source, report.Scope, report.ObservedAtUtc,
            report.State == "unavailable" && report.Reason == "access_denied" ? "access_denied" : report.State,
            report.Reason,
            report.ActiveProfileMask, report.Profiles.Take(3)
                .Select(x => new ViewFirewallProfile(x.Profile, x.LocalEnabled, x.State, x.Reason)).ToArray());

    private static ViewFirewallPosture? At(ViewFirewallPosture? value, DateTimeOffset now)
    {
        if (value is null) return null;
        if (value.ObservedAtUtc is not { } at || at > now)
            return value with { State = "stale", Reason = "invalid_sample", ActiveProfileMask = null, Profiles = [] };
        if (now - at > MaximumAge)
            return value with { State = "stale", Reason = "sample_expired", ActiveProfileMask = null, Profiles = [] };
        return value;
    }
}

internal sealed class FirewallPostureWorker(
    FirewallPostureCache cache, WindowsFirewallPostureReader reader, TimeProvider clock) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var worker = new ResilientWorker(async token =>
        {
            var report = await Task.Run(reader.Read, token);
            cache.Publish(report, token);
        }, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5), clock, code =>
        {
            if (!stoppingToken.IsCancellationRequested && code is "cycle_timeout" or "cycle_failed")
                cache.Publish(new(WindowsFirewallPostureReader.Source, clock.GetUtcNow(), "local_settings",
                    "unavailable", code == "cycle_timeout" ? "read_timeout" : "collector_unavailable", null, []),
                    CancellationToken.None);
        });
        await worker.StartAsync(stoppingToken);
        await worker.ExecuteTask!;
    }
}
