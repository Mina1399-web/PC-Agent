using HostAgent.Core.Models.Telemetry;
using HostAgent.Infrastructure.Collectors;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class WindowsDiskHealthTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_prediction_is_preserved_and_warned_without_claiming_an_unsupported_device_is_healthy(bool failure)
    {
        var reader = new HealthReader([new("PhysicalDrive0", failure ? "FailurePredicted" : "NoFailurePredicted", failure ? "smart_failure_predicted" : null)]);
        var result = await new WindowsDiskCollector(healthReader: reader).CollectAsync(CancellationToken.None);
        Assert.NotNull(result.Value);
        Assert.Single(result.Value.Health);
        Assert.Equal(DiskHealthCoverage.StoragePredictFailureSource, result.Value.HealthCoverage!.Source);
        Assert.Equal(DiskHealthCoverage.DeviceScoped, result.Value.HealthCoverage.Status);
        Assert.Equal(DiskHealthCoverage.CandidateIndexLimit, result.Value.HealthCoverage.CandidateIndexesChecked);
        Assert.Equal(1, result.Value.HealthCoverage.DevicesResponded);
        var observedAt = result.Value.Health[0].ObservedAtUtc;
        Assert.NotNull(observedAt);
        Assert.InRange(observedAt.Value, result.Value.HealthCoverage.RequestedAtUtc, result.Value.HealthCoverage.CompletedAtUtc!.Value);
        Assert.DoesNotContain("smart_health_unavailable", result.Warnings);
        Assert.Equal(failure, result.Warnings.Contains("smart_failure_predicted"));
    }

    [Fact]
    public async Task Missing_prediction_is_unavailable_and_cancellation_is_observed()
    {
        var result = await new WindowsDiskCollector(healthReader: new HealthReader([])).CollectAsync(CancellationToken.None);
        Assert.NotNull(result.Value);
        Assert.Empty(result.Value.Health);
        Assert.Equal(DiskHealthCoverage.Unavailable, result.Value.HealthCoverage!.Status);
        Assert.Equal(DiskHealthCoverage.NoSupportedResponses, result.Value.HealthCoverage.Reason);
        Assert.Equal(0, result.Value.HealthCoverage.DevicesResponded);
        Assert.Contains("smart_health_unavailable", result.Warnings);
        using var token = new CancellationTokenSource(); token.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await new WindowsDiskHealthReader().ReadAsync(token.Token));
    }

    [Fact]
    public async Task Bounded_scan_uses_the_declared_candidate_limit_and_read_only_native_arguments()
    {
        var query = new FakeNativeQuery();
        var now = DateTimeOffset.Parse("2026-12-27T10:00:00Z");
        var reader = new WindowsDiskHealthReader(query, () => now, TimeSpan.FromSeconds(3));

        var result = await reader.ReadAsync(CancellationToken.None);

        Assert.Equal(DiskHealthCoverage.CandidateIndexLimit, query.OpenCalls.Count);
        Assert.Equal(DiskHealthCoverage.CandidateIndexLimit, query.QueryCalls.Count);
        Assert.Equal(Enumerable.Range(0, DiskHealthCoverage.CandidateIndexLimit), query.OpenCalls.Select(call => call.CandidateIndex));
        Assert.All(query.OpenCalls, call =>
        {
            Assert.Equal($@"\\.\PhysicalDrive{call.CandidateIndex}", call.Path);
            Assert.Equal(0u, call.DesiredAccess);
            Assert.Equal(3u, call.ShareMode);
            Assert.Equal(IntPtr.Zero, call.SecurityAttributes);
            Assert.Equal(3u, call.CreationDisposition);
            Assert.Equal(0u, call.FlagsAndAttributes);
            Assert.Equal(IntPtr.Zero, call.TemplateFile);
        });
        Assert.All(query.QueryCalls, call =>
        {
            Assert.Equal(0x002D1100u, call.ControlCode);
            Assert.Equal(IntPtr.Zero, call.Input);
            Assert.Equal(0u, call.InputLength);
            Assert.Equal(516u, call.OutputLength);
            Assert.Equal(516, call.OutputBufferLength);
            Assert.Equal(IntPtr.Zero, call.Overlapped);
        });
        Assert.Equal(DiskHealthCoverage.DeviceScoped, result.Coverage.Status);
        Assert.Equal(DiskHealthCoverage.CandidateIndexLimit, result.Coverage.DevicesResponded);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(uint.MaxValue)]
    public async Task Full_valid_reply_distinguishes_failure_prediction_from_no_failure(uint prediction)
    {
        var query = new FakeNativeQuery(
            index => index == 0,
            new NativeProbeResponse(Succeeded: true, BytesReturned: 516, prediction));
        var now = DateTimeOffset.Parse("2026-12-27T10:00:00Z");
        var reader = new WindowsDiskHealthReader(query, () => now, TimeSpan.FromSeconds(3));

        var result = await reader.ReadAsync(CancellationToken.None);

        var device = Assert.Single(result.Devices);
        var failed = prediction != 0;
        Assert.Equal("PhysicalDrive0", device.DeviceId);
        Assert.Equal(failed ? "FailurePredicted" : "NoFailurePredicted", device.Status);
        Assert.Equal(failed ? "smart_failure_predicted" : null, device.FailureCode);
        Assert.Equal(now, device.ObservedAtUtc);
        Assert.Equal(1, result.Coverage.DevicesResponded);
    }

    [Fact]
    public async Task Invalid_handles_do_not_query_or_claim_health()
    {
        var query = new FakeNativeQuery(_ => false);
        var now = DateTimeOffset.Parse("2026-12-27T10:00:00Z");
        var reader = new WindowsDiskHealthReader(query, () => now, TimeSpan.FromSeconds(3));

        // A failed handle carries no explicit native error here, so the reader cannot prove access denial.
        // The reader stays conservative and reports no supported responses rather than guessing.
        var result = await reader.ReadAsync(CancellationToken.None);

        Assert.Equal(DiskHealthCoverage.CandidateIndexLimit, query.OpenCalls.Count);
        Assert.Empty(query.QueryCalls);
        Assert.Empty(result.Devices);
        Assert.Equal(DiskHealthCoverage.Unavailable, result.Coverage.Status);
        Assert.Equal(DiskHealthCoverage.NoSupportedResponses, result.Coverage.Reason);
        Assert.Equal(0, result.Coverage.DevicesResponded);
        Assert.Equal(DiskHealthCoverage.CandidateIndexLimit, result.Coverage.CandidateIndexesChecked);
    }

    [Fact]
    public async Task Access_denied_with_no_valid_responses_uses_the_specific_reason()
    {
        var query = new FakeNativeQuery(_ => false, _ => 5);
        var now = DateTimeOffset.Parse("2026-12-27T10:00:00Z");
        var reader = new WindowsDiskHealthReader(query, () => now, TimeSpan.FromSeconds(3));

        var result = await reader.ReadAsync(CancellationToken.None);

        Assert.Equal(DiskHealthCoverage.CandidateIndexLimit, query.OpenCalls.Count);
        Assert.Empty(query.QueryCalls);
        Assert.Empty(result.Devices);
        Assert.Equal(DiskHealthCoverage.Unavailable, result.Coverage.Status);
        Assert.Equal(DiskHealthCoverage.NoResponsesAccessDenied, result.Coverage.Reason);
        Assert.Equal(0, result.Coverage.DevicesResponded);
        Assert.Equal(DiskHealthCoverage.CandidateIndexLimit, result.Coverage.CandidateIndexesChecked);
    }

    [Fact]
    public async Task Device_io_access_denied_with_no_valid_responses_uses_the_specific_reason()
    {
        var query = new FakeNativeQuery(
            index => index == 0,
            new NativeProbeResponse(Succeeded: false, BytesReturned: 0, Prediction: 0, Error: 5));
        var now = DateTimeOffset.Parse("2026-12-27T10:00:00Z");
        var reader = new WindowsDiskHealthReader(query, () => now, TimeSpan.FromSeconds(3));

        var result = await reader.ReadAsync(CancellationToken.None);

        Assert.Single(query.QueryCalls);
        Assert.Empty(result.Devices);
        Assert.Equal(DiskHealthCoverage.Unavailable, result.Coverage.Status);
        Assert.Equal(DiskHealthCoverage.NoResponsesAccessDenied, result.Coverage.Reason);
        Assert.Equal(0, result.Coverage.DevicesResponded);
    }

    [Fact]
    public async Task Non_access_native_errors_keep_the_unknown_reason()
    {
        var query = new FakeNativeQuery(
            index => index == 0,
            new NativeProbeResponse(Succeeded: false, BytesReturned: 0, Prediction: 0, Error: 6));
        var now = DateTimeOffset.Parse("2026-12-27T10:00:00Z");
        var reader = new WindowsDiskHealthReader(query, () => now, TimeSpan.FromSeconds(3));

        var result = await reader.ReadAsync(CancellationToken.None);

        Assert.Empty(result.Devices);
        Assert.Equal(DiskHealthCoverage.Unavailable, result.Coverage.Status);
        Assert.Equal(DiskHealthCoverage.NoSupportedResponses, result.Coverage.Reason);
    }

    [Fact]
    public async Task Mixed_valid_successes_remain_device_scoped_when_other_opens_are_denied()
    {
        var query = new FakeNativeQuery(index => index == 0, _ => 5);
        var now = DateTimeOffset.Parse("2026-12-27T10:00:00Z");
        var reader = new WindowsDiskHealthReader(query, () => now, TimeSpan.FromSeconds(3));

        var result = await reader.ReadAsync(CancellationToken.None);

        Assert.Single(result.Devices);
        Assert.Equal("PhysicalDrive0", result.Devices[0].DeviceId);
        Assert.Equal(DiskHealthCoverage.DeviceScoped, result.Coverage.Status);
        Assert.Equal(DiskHealthCoverage.BoundedIndexScan, result.Coverage.Reason);
        Assert.Equal(1, result.Coverage.DevicesResponded);
    }

    [Theory]
    [InlineData(false, 0u, 1u)]
    [InlineData(true, 515u, 1u)]
    [InlineData(true, 517u, 1u)]
    public async Task Failed_short_and_overlong_replies_do_not_claim_health(bool succeeded, uint bytesReturned, uint prediction)
    {
        var query = new FakeNativeQuery(
            index => index == 0,
            new NativeProbeResponse(succeeded, bytesReturned, prediction));
        var now = DateTimeOffset.Parse("2026-12-27T10:00:00Z");
        var reader = new WindowsDiskHealthReader(query, () => now, TimeSpan.FromSeconds(3));

        var result = await reader.ReadAsync(CancellationToken.None);

        Assert.Single(query.QueryCalls);
        Assert.Empty(result.Devices);
        Assert.Equal(DiskHealthCoverage.Unavailable, result.Coverage.Status);
        Assert.Equal(DiskHealthCoverage.NoSupportedResponses, result.Coverage.Reason);
        Assert.Equal(0, result.Coverage.DevicesResponded);
    }

    [Fact]
    public async Task Mixed_partial_replies_only_count_full_valid_predictions()
    {
        var query = new FakeNativeQuery(
            index => index < 4,
            new NativeProbeResponse(true, 516, 1),
            new NativeProbeResponse(true, 516, 0),
            new NativeProbeResponse(true, 515, 1),
            new NativeProbeResponse(false, 0, 1));
        var now = DateTimeOffset.Parse("2026-12-27T10:00:00Z");
        var reader = new WindowsDiskHealthReader(query, () => now, TimeSpan.FromSeconds(3));

        var result = await reader.ReadAsync(CancellationToken.None);

        Assert.Equal(2, result.Devices.Count);
        Assert.Equal("PhysicalDrive0", result.Devices[0].DeviceId);
        Assert.Equal("FailurePredicted", result.Devices[0].Status);
        Assert.Equal("PhysicalDrive1", result.Devices[1].DeviceId);
        Assert.Equal("NoFailurePredicted", result.Devices[1].Status);
        Assert.Equal(DiskHealthCoverage.DeviceScoped, result.Coverage.Status);
        Assert.Equal(DiskHealthCoverage.CandidateIndexLimit, result.Coverage.CandidateIndexesChecked);
        Assert.Equal(2, result.Coverage.DevicesResponded);
    }

    [Fact]
    public async Task Timeout_returns_unavailable_while_native_query_is_still_pending()
    {
        var query = new FakeNativeQuery
        {
            Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var now = DateTimeOffset.Parse("2026-12-27T10:00:00Z");
        var reader = new WindowsDiskHealthReader(query, () => now, TimeSpan.Zero);

        var read = reader.ReadAsync(CancellationToken.None);
        await query.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var result = await read;

        Assert.Single(query.OpenCalls);
        Assert.Equal(DiskHealthCoverage.Unavailable, result.Coverage.Status);
        Assert.Equal(DiskHealthCoverage.ReadTimeout, result.Coverage.Reason);
        Assert.Null(result.Coverage.CompletedAtUtc);
        Assert.Empty(result.Devices);
        query.Release.SetResult();
    }

    [Fact]
    public async Task Pending_read_is_coalesced_into_one_native_scan()
    {
        var query = new FakeNativeQuery
        {
            Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var now = DateTimeOffset.Parse("2026-12-27T10:00:00Z");
        var reader = new WindowsDiskHealthReader(query, () => now, TimeSpan.FromMinutes(1));

        var first = reader.ReadAsync(CancellationToken.None);
        await query.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = reader.ReadAsync(CancellationToken.None);
        query.Release.SetResult();
        var firstResult = await first;
        var secondResult = await second;

        Assert.Same(firstResult, secondResult);
        Assert.Equal(DiskHealthCoverage.CandidateIndexLimit, query.OpenCalls.Count);
        Assert.Equal(DiskHealthCoverage.CandidateIndexLimit, query.QueryCalls.Count);
    }

    [Fact]
    public async Task Cancellation_is_observed_for_a_pending_native_read()
    {
        var query = new FakeNativeQuery
        {
            Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var now = DateTimeOffset.Parse("2026-12-27T10:00:00Z");
        var reader = new WindowsDiskHealthReader(query, () => now, TimeSpan.FromMinutes(1));
        using var cancellationSource = new CancellationTokenSource();

        var read = reader.ReadAsync(cancellationSource.Token);
        await query.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellationSource.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await read);

        query.Release.SetResult();
    }

    [Fact]
    public async Task Completed_read_is_cached_for_five_minutes_then_refreshed()
    {
        var query = new FakeNativeQuery();
        var now = DateTimeOffset.Parse("2026-12-27T10:00:00Z");
        var reader = new WindowsDiskHealthReader(query, () => now, TimeSpan.FromSeconds(3));

        var first = await reader.ReadAsync(CancellationToken.None);
        now += DiskHealthCoverage.MaximumAge;
        var cached = await reader.ReadAsync(CancellationToken.None);
        now += TimeSpan.FromSeconds(1);
        var refreshed = await reader.ReadAsync(CancellationToken.None);

        Assert.Same(first, cached);
        Assert.NotSame(first, refreshed);
        Assert.Equal(DiskHealthCoverage.CandidateIndexLimit, first.Coverage.DevicesResponded);
        Assert.Equal(DiskHealthCoverage.CandidateIndexLimit * 2, query.OpenCalls.Count);
    }

    private sealed class HealthReader(IReadOnlyList<DiskHealthTelemetry> values) : IDiskHealthReader
    {
        public ValueTask<DiskHealthReadResult> ReadAsync(CancellationToken cancellationToken)
        {
            var now = DateTimeOffset.UtcNow;
            var coverage = new DiskHealthCoverage(
                DiskHealthCoverage.StoragePredictFailureSource,
                now.AddSeconds(-1), now,
                values.Count == 0 ? DiskHealthCoverage.Unavailable : DiskHealthCoverage.DeviceScoped,
                values.Count == 0 ? DiskHealthCoverage.NoSupportedResponses : DiskHealthCoverage.BoundedIndexScan,
                DiskHealthCoverage.CandidateIndexLimit,
                values.Count);
            return ValueTask.FromResult(new DiskHealthReadResult(coverage, values.Select(value => value with { ObservedAtUtc = now }).ToArray()));
        }
    }

    private sealed record NativeOpenCall(
        string Path,
        uint DesiredAccess,
        uint ShareMode,
        IntPtr SecurityAttributes,
        uint CreationDisposition,
        uint FlagsAndAttributes,
        IntPtr TemplateFile,
        int CandidateIndex);

    private sealed record NativeQueryCall(
        uint ControlCode,
        IntPtr Input,
        uint InputLength,
        uint OutputLength,
        int OutputBufferLength,
        IntPtr Overlapped);

    private sealed record NativeProbeResponse(bool Succeeded, uint BytesReturned, uint Prediction, int Error = 0);

    private sealed class FakeNativeQuery : IWindowsDiskHealthNativeQuery
    {
        private readonly Queue<NativeProbeResponse> responses;
        private readonly Func<int, bool> canOpen;
        private readonly Func<int, int>? openError;

        public FakeNativeQuery(params NativeProbeResponse[] responses)
            : this(_ => true, responses)
        {
        }

        public FakeNativeQuery(Func<int, bool> canOpen, params NativeProbeResponse[] responses)
            : this(canOpen, null, responses)
        {
        }

        public FakeNativeQuery(Func<int, bool> canOpen, Func<int, int>? openError, params NativeProbeResponse[] responses)
        {
            this.canOpen = canOpen;
            this.openError = openError;
            this.responses = new Queue<NativeProbeResponse>(responses);
        }

        public TaskCompletionSource? Started { get; init; }

        public TaskCompletionSource? Release { get; init; }

        public List<NativeOpenCall> OpenCalls { get; } = [];

        public List<NativeQueryCall> QueryCalls { get; } = [];

        public SafeFileHandle CreateFile(
            string path,
            uint desiredAccess,
            uint shareMode,
            IntPtr securityAttributes,
            uint creationDisposition,
            uint flagsAndAttributes,
            IntPtr templateFile,
            out int error)
        {
            var candidateIndex = int.Parse(path[@"\\.\PhysicalDrive".Length..]);
            OpenCalls.Add(new(path, desiredAccess, shareMode, securityAttributes, creationDisposition, flagsAndAttributes, templateFile, candidateIndex));
            if (canOpen(candidateIndex))
            {
                error = 0;
                return new SafeFileHandle((IntPtr)(candidateIndex + 1), ownsHandle: false);
            }
            error = openError?.Invoke(candidateIndex) ?? 0;
            return new SafeFileHandle(IntPtr.Zero, ownsHandle: false);
        }

        public bool DeviceIoControl(
            SafeFileHandle handle,
            uint controlCode,
            IntPtr input,
            uint inputLength,
            byte[] output,
            uint outputLength,
            out uint bytesReturned,
            IntPtr overlapped,
            out int error)
        {
            QueryCalls.Add(new(controlCode, input, inputLength, outputLength, output.Length, overlapped));
            Started?.TrySetResult();
            if (Release is not null)
            {
                Release.Task.GetAwaiter().GetResult();
            }

            var response = responses.Count == 0
                ? new NativeProbeResponse(Succeeded: true, BytesReturned: 516, Prediction: 0)
                : responses.Dequeue();
            bytesReturned = response.BytesReturned;
            error = response.Succeeded ? 0 : response.Error;
            if (response.Succeeded)
            {
                BitConverter.GetBytes(response.Prediction).CopyTo(output, 0);
            }
            return response.Succeeded;
        }
    }
}
