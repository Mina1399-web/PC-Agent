using System.Runtime.InteropServices;
using System.Text.Json;
using HostAgent.Core.Dashboard;
using HostAgent.Core.Models.Security;
using HostAgent.Infrastructure.Collectors;
using HostAgent.Infrastructure.Dashboard;
using HostAgent.Infrastructure.Pipes;
using HostAgent.Service;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class WindowsTpmBitLockerStatusTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 17, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Fake_provider_projects_bounded_TPM_and_BitLocker_signals()
    {
        var provider = new FakeProvider
        {
            TpmRows = [new(true, true, false, "2.0, 0, 1.59")],
            BitLocker = ([new("C:", 0, 1, 0, 2, 42)], false)
        };

        var (tpm, bitLocker) = new WindowsTpmBitLockerStatusReader(provider).Read(Now);

        Assert.Equal("available", tpm.State);
        Assert.True(tpm.Enabled);
        Assert.True(tpm.Activated);
        Assert.False(tpm.Owned);
        Assert.Equal("2.0, 0, 1.59", tpm.SpecVersion);
        Assert.Equal(Now, tpm.ObservedAtUtc);
        Assert.Equal("available", bitLocker.State);
        var volume = Assert.Single(bitLocker.Volumes);
        Assert.Equal("C:", volume.DriveLetter);
        Assert.Equal(1, volume.ProtectionStatus);
        Assert.Equal(2, volume.ConversionStatus);
        Assert.Equal(42, volume.EncryptionPercentage);
        Assert.Equal(1, provider.TpmCalls);
        Assert.Equal(1, provider.BitLockerCalls);
    }

    [Fact]
    public void Fake_provider_preserves_denied_and_partial_states_without_inventing_values()
    {
        var provider = new FakeProvider
        {
            TpmError = new UnauthorizedAccessException(),
            BitLocker = ([new("C:", 0, 1, 0, 2, 100),
                new("D:", null, null, null, null, null, "access_denied")], false)
        };

        var (tpm, bitLocker) = new WindowsTpmBitLockerStatusReader(provider).Read(Now);

        Assert.Equal("access_denied", tpm.State);
        Assert.Null(tpm.Enabled);
        Assert.Equal("partial", bitLocker.State);
        Assert.Equal(2, bitLocker.Volumes.Count);
        Assert.Equal("access_denied", bitLocker.Volumes[1].State);
        Assert.Null(bitLocker.Volumes[1].ProtectionStatus);
    }

    [Fact]
    public void Projection_keeps_invalid_values_unknown_and_marks_truncation_partial()
    {
        var tpm = WindowsTpmBitLockerStatusReader.ProjectTpm(Now,
            [new("true", null, 2, new string('x', 65))]);
        Assert.Equal("unknown", tpm.State);
        Assert.Null(tpm.Enabled);
        Assert.Null(tpm.Activated);

        var volumes = Enumerable.Range(0, 65)
            .Select(index => new BitLockerVolumeProperties($"{(char)('A' + index % 26)}:", 0, 1, 0, 1, 100))
            .ToArray();
        var bitLocker = WindowsTpmBitLockerStatusReader.ProjectBitLocker(Now, volumes, truncated: true);
        Assert.Equal("partial", bitLocker.State);
        Assert.Equal("volume_limit_reached", bitLocker.Reason);
        Assert.Equal(64, bitLocker.Volumes.Count);
    }

    [Fact]
    public void Mixed_denied_and_unavailable_volume_results_are_partial_while_all_denied_stays_denied()
    {
        var mixed = WindowsTpmBitLockerStatusReader.ProjectBitLocker(Now,
            [new("C:", null, null, null, null, null, "access_denied"),
             new("D:", null, null, null, null, null, "status_query_failed")]);
        var denied = WindowsTpmBitLockerStatusReader.ProjectBitLocker(Now,
            [new("C:", null, null, null, null, null, "access_denied")]);

        Assert.Equal("partial", mixed.State);
        Assert.Equal("access_denied", denied.State);
    }

    [Theory]
    [InlineData(unchecked((int)0x80070005), "access_denied")]
    [InlineData(unchecked((int)0x8004100E), "unsupported")]
    public void Provider_failures_keep_access_denied_distinct_from_unsupported(int hresult, string reason)
    {
        var actual = WindowsTpmBitLockerStatusReader.FailureReason(new COMException(null, hresult));
        Assert.Equal(reason, actual);
    }

    [Fact]
    public void Missing_provider_is_reported_as_unsupported_not_access_denied_or_empty()
    {
        var (tpm, bitLocker) = new WindowsTpmBitLockerStatusReader(new FakeProvider
        {
            TpmError = new COMException(null, unchecked((int)0x80041010)),
            BitLockerError = new COMException(null, unchecked((int)0x8004100E))
        }).Read(Now);

        Assert.Equal("unsupported", tpm.State);
        Assert.Null(tpm.Enabled);
        Assert.Equal("unsupported", bitLocker.State);
        Assert.Empty(bitLocker.Volumes);
    }

    [Fact]
    public void Service_cache_redacts_expired_and_future_evidence()
    {
        var cache = new TpmBitLockerStatusCache();
        cache.Publish((
            new(TpmStatusEvidence.WmiSource, "available", Now, null, true, true, false, "2.0"),
            new(BitLockerStatusEvidence.WmiSource, "available", Now,
                null, [new("C:", "available", null, 1, 1, 100)])), default);

        var stale = cache.Read(Now.AddMinutes(16));
        Assert.Equal("stale", stale.Tpm.State);
        Assert.Null(stale.Tpm.Enabled);
        Assert.Empty(stale.BitLocker.Volumes);
        Assert.Equal("stale", stale.BitLocker.State);

        cache.Publish((new(TpmStatusEvidence.WmiSource, "available", Now.AddMinutes(1), null,
                true, true, true, "2.0"),
            new(BitLockerStatusEvidence.WmiSource, "available", Now.AddMinutes(1), null, [])), default);
        var future = cache.Read(Now);
        Assert.Equal("stale", future.Tpm.State);
        Assert.Null(future.Tpm.SpecVersion);
        Assert.Empty(future.BitLocker.Volumes);
    }

    [Fact]
    public async Task Service_worker_publishes_fake_provider_sample_into_the_shared_cache()
    {
        var cache = new TpmBitLockerStatusCache();
        var reader = new WindowsTpmBitLockerStatusReader(new FakeProvider
        {
            TpmRows = [new(true, false, false, "2.0")],
            BitLocker = ([new("C:", 0, 0, 0, 0, 0)], false)
        });
        using var worker = new TpmBitLockerStatusWorker(cache, reader, new FixedClock());

        await worker.StartAsync(CancellationToken.None);
        try
        {
            var published = await Task.Run(() => SpinWait.SpinUntil(
                () => cache.Read(Now).Tpm.State == "available" && cache.Read(Now).BitLocker.State == "available",
                TimeSpan.FromSeconds(3)));
            Assert.True(published);
            Assert.Equal("2.0", cache.Read(Now).Tpm.SpecVersion);
            Assert.Equal("C:", Assert.Single(cache.Read(Now).BitLocker.Volumes).DriveLetter);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task Dashboard_dispatch_returns_cached_status_from_fixed_read_only_command()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        var cache = new TpmBitLockerStatusCache();
        cache.Publish((
            new(TpmStatusEvidence.WmiSource, "access_denied", Now, "access_denied", null, null, null, null),
            new(BitLockerStatusEvidence.WmiSource, "unavailable", Now,
                "status_source_missing", [])), default);
        var dispatcher = new DashboardDispatcher(fixture.Store, new(), new(), new FixedClock(),
            tpmBitLockerStatus: cache);

        var response = await dispatcher.DispatchAsync(ViewProtocol.Request("tpm-bitlocker-status", new { }), default);

        using var json = JsonDocument.Parse(response);
        var data = json.RootElement.GetProperty("data");
        Assert.Equal("access_denied", data.GetProperty("Tpm").GetProperty("State").GetString());
        Assert.Equal("unavailable", data.GetProperty("BitLocker").GetProperty("State").GetString());
        Assert.Throws<InvalidDataException>(() => ViewProtocol.Request("tpm-bitlocker-status", new { volume = "C:" }));
    }

    private sealed class FakeProvider : IWindowsTpmBitLockerProvider
    {
        public IReadOnlyList<TpmStatusProperties> TpmRows { get; init; } = [];
        public Exception? TpmError { get; init; }
        public Exception? BitLockerError { get; init; }
        public (IReadOnlyList<BitLockerVolumeProperties> Volumes, bool Truncated) BitLocker { get; init; } = ([], false);
        public int TpmCalls { get; private set; }
        public int BitLockerCalls { get; private set; }

        public IReadOnlyList<TpmStatusProperties> ReadTpm()
        {
            TpmCalls++;
            if (TpmError is not null) throw TpmError;
            return TpmRows;
        }

        public (IReadOnlyList<BitLockerVolumeProperties> Volumes, bool Truncated) ReadBitLocker(int maximumVolumes)
        {
            BitLockerCalls++;
            Assert.Equal(64, maximumVolumes);
            if (BitLockerError is not null) throw BitLockerError;
            return BitLocker;
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
