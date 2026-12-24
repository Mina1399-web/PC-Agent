using HostAgent.Core.Dashboard;
using HostAgent.Core.Models.Security;
using HostAgent.Infrastructure.Collectors;
using Microsoft.Extensions.Hosting;

namespace HostAgent.Service;

public sealed class TpmBitLockerStatusCache
{
    private ViewTpmBitLockerStatus? latest;

    public ViewTpmBitLockerStatus Read(DateTimeOffset now) => At(Volatile.Read(ref latest), now)
        ?? new(
            new(TpmStatusEvidence.WmiSource, "unavailable", null, "waiting_for_sample", null, null, null, null),
            new(BitLockerStatusEvidence.WmiSource, "unavailable", null, "waiting_for_sample", []));

    public void Publish((TpmStatusEvidence Tpm, BitLockerStatusEvidence BitLocker) report, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Interlocked.Exchange(ref latest, new(
            new(report.Tpm.Source, report.Tpm.State, report.Tpm.ObservedAtUtc, report.Tpm.Reason,
                report.Tpm.Enabled, report.Tpm.Activated, report.Tpm.Owned, report.Tpm.SpecVersion),
            new(report.BitLocker.Source, report.BitLocker.State, report.BitLocker.ObservedAtUtc,
                report.BitLocker.Reason, Array.AsReadOnly(report.BitLocker.Volumes.Select(volume =>
                    new ViewBitLockerVolume(volume.DriveLetter, volume.State, volume.Reason,
                        volume.ProtectionStatus, volume.ConversionStatus, volume.EncryptionPercentage)).ToArray()))));
    }

    private static ViewTpmBitLockerStatus? At(ViewTpmBitLockerStatus? value, DateTimeOffset now)
    {
        if (value is null) return null;
        var tpm = Age(value.Tpm, now, TpmStatusEvidence.MaximumAge);
        var bitLocker = Age(value.BitLocker, now, BitLockerStatusEvidence.MaximumAge);
        return value with { Tpm = tpm, BitLocker = bitLocker };
    }

    private static ViewTpmStatus Age(ViewTpmStatus value, DateTimeOffset now, TimeSpan maximumAge)
    {
        if (value.ObservedAtUtc is not { } at) return value;
        return at > now || now - at > maximumAge
            ? value with { State = "stale", Reason = at > now ? "invalid_sample" : "sample_expired",
                Enabled = null, Activated = null, Owned = null, SpecVersion = null }
            : value;
    }

    private static ViewBitLockerStatus Age(ViewBitLockerStatus value, DateTimeOffset now, TimeSpan maximumAge)
    {
        if (value.ObservedAtUtc is not { } at) return value;
        return at > now || now - at > maximumAge
            ? value with { State = "stale", Reason = at > now ? "invalid_sample" : "sample_expired", Volumes = [] }
            : value;
    }
}

internal sealed class TpmBitLockerStatusWorker(
    TpmBitLockerStatusCache cache, WindowsTpmBitLockerStatusReader reader, TimeProvider clock) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var worker = new ResilientWorker(async token =>
        {
            cache.Publish(await reader.ReadAsync(clock.GetUtcNow(), token), token);
        }, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(10), clock, code =>
        {
            if (!stoppingToken.IsCancellationRequested && code is "cycle_timeout" or "cycle_failed")
                cache.Publish((
                    new(TpmStatusEvidence.WmiSource, "unavailable", clock.GetUtcNow(),
                        code == "cycle_timeout" ? "read_timeout" : "collector_unavailable", null, null, null, null),
                    new(BitLockerStatusEvidence.WmiSource, "unavailable", clock.GetUtcNow(),
                        code == "cycle_timeout" ? "read_timeout" : "collector_unavailable", [])),
                    CancellationToken.None);
        });
        await worker.StartAsync(stoppingToken);
        await worker.ExecuteTask!;
    }
}
