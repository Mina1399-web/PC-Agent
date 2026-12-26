using System.IO;
using System.Runtime.InteropServices;
using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Services;
using Xunit;

namespace HostAgent.DeviceControlCenter.Tests;

public sealed class OperationRunnerTests
{
    [Fact]
    public async Task Simulation_BlocksWrite_WithoutReadingOrWriting()
    {
        var reads = 0;
        var writes = 0;
        var guard = TestSnapshots.Guard(simulated: true, requiresConfirmation: true, confirmed: true);

        var result = await OperationRunner.ExecuteAsync(
            guard,
            _ => { reads++; return Task.FromResult("snapshot"); },
            _ => new OperationTargetLookup(true, "fp-current"),
            _ => { writes++; return Task.FromResult(new OperationWriteAttempt()); },
            _ => new OperationReadback(true, true),
            CancellationToken.None);

        Assert.Equal(OperationOutcome.SimulationBlocked, result.Outcome);
        Assert.Equal("ErrSimulationBlocked", result.MessageCode);
        Assert.Equal(0, reads);
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task ConfirmationRequired_BlocksBeforeRead()
    {
        var reads = 0;
        var guard = TestSnapshots.Guard(requiresConfirmation: true, confirmed: false);

        var result = await OperationRunner.ExecuteAsync(
            guard,
            _ => { reads++; return Task.FromResult("snapshot"); },
            _ => new OperationTargetLookup(true, "fp-current"),
            _ => Task.FromResult(new OperationWriteAttempt()),
            _ => new OperationReadback(true, true),
            CancellationToken.None);

        Assert.Equal(OperationOutcome.ConfirmationRequired, result.Outcome);
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task CancelledToken_ReturnsCancelled_WithoutWork()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var writes = 0;

        var result = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(),
            _ => Task.FromResult("snapshot"),
            _ => new OperationTargetLookup(true, "fp-current"),
            _ => { writes++; return Task.FromResult(new OperationWriteAttempt()); },
            _ => new OperationReadback(true, true),
            source.Token);

        Assert.Equal(OperationOutcome.Cancelled, result.Outcome);
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task MissingTarget_OrFingerprintMismatch_ReturnsStaleIdentity_WithoutWrite()
    {
        var writes = 0;
        var missing = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(),
            _ => Task.FromResult("snapshot"),
            _ => new OperationTargetLookup(false, "fp-current"),
            _ => { writes++; return Task.FromResult(new OperationWriteAttempt()); },
            _ => new OperationReadback(true, true),
            CancellationToken.None);
        Assert.Equal(OperationOutcome.StaleIdentity, missing.Outcome);
        Assert.Equal("ErrIdentityMismatch", missing.MessageCode);

        var mismatch = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(fingerprint: "fp-expected"),
            _ => Task.FromResult("snapshot"),
            _ => new OperationTargetLookup(true, "fp-changed"),
            _ => { writes++; return Task.FromResult(new OperationWriteAttempt()); },
            _ => new OperationReadback(true, true),
            CancellationToken.None);
        Assert.Equal(OperationOutcome.StaleIdentity, mismatch.Outcome);
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task AcceptedWrite_RequiresIndependentReadback()
    {
        var readCount = 0;
        var writeCount = 0;
        var result = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(requiresConfirmation: true, confirmed: true),
            _ => { readCount++; return Task.FromResult("snapshot"); },
            _ => new OperationTargetLookup(true, "fp-current"),
            _ =>
            {
                writeCount++;
                return Task.FromResult(new OperationWriteAttempt(OperationOutcome.Accepted, "OpAccepted"));
            },
            _ => new OperationReadback(true, true, "volume=0.5"),
            CancellationToken.None);

        Assert.Equal(OperationOutcome.Confirmed, result.Outcome);
        Assert.Equal("volume=0.5", result.ReadbackSummary);
        Assert.True(result.SystemMayHaveChanged);
        Assert.Equal(2, readCount);
        Assert.Equal(1, writeCount);
    }

    [Fact]
    public async Task ReadbackMismatch_OrDisconnect_FailsWithSpecificCode()
    {
        var mismatch = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(),
            _ => Task.FromResult("snapshot"),
            _ => new OperationTargetLookup(true, "fp-current"),
            _ => Task.FromResult(new OperationWriteAttempt(OperationOutcome.Accepted)),
            _ => new OperationReadback(true, false),
            CancellationToken.None);
        Assert.Equal(OperationOutcome.ReadbackFailed, mismatch.Outcome);
        Assert.Equal("ErrReadbackMismatch", mismatch.MessageCode);
        Assert.True(mismatch.SystemMayHaveChanged);

        var disconnected = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(),
            _ => Task.FromResult("snapshot"),
            _ => new OperationTargetLookup(true, "fp-current"),
            _ => Task.FromResult(new OperationWriteAttempt(OperationOutcome.Accepted)),
            _ => new OperationReadback(false, false),
            CancellationToken.None);
        Assert.Equal(OperationOutcome.ReadbackFailed, disconnected.Outcome);
        Assert.Equal("ErrDeviceDisconnected", disconnected.MessageCode);
        Assert.True(disconnected.SystemMayHaveChanged);
    }

    [Fact]
    public async Task WriteFailure_IsPassedThrough()
    {
        var result = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(),
            _ => Task.FromResult("snapshot"),
            _ => new OperationTargetLookup(true, "fp-current"),
            _ => Task.FromResult(new OperationWriteAttempt(OperationOutcome.Unsupported, "ErrUnsupportedAction")),
            _ => new OperationReadback(true, true),
            CancellationToken.None);

        Assert.Equal(OperationOutcome.Unsupported, result.Outcome);
        Assert.Equal("ErrUnsupportedAction", result.MessageCode);
    }

    [Fact]
    public async Task ApiExceptions_AreMappedWithoutLeakingMessages()
    {
        var denied = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(),
            _ => Task.FromException<string>(new UnauthorizedAccessException("secret detail")),
            _ => new OperationTargetLookup(true, "fp-current"),
            _ => Task.FromResult(new OperationWriteAttempt()),
            _ => new OperationReadback(true, true),
            CancellationToken.None);
        Assert.Equal(OperationOutcome.Failed, denied.Outcome);
        Assert.Equal("ErrAccessDenied", denied.MessageCode);
        Assert.Null(denied.Detail);

        var comDenied = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(),
            _ => Task.FromException<string>(new COMException("denied", unchecked((int)0x80070005))),
            _ => new OperationTargetLookup(true, "fp-current"),
            _ => Task.FromResult(new OperationWriteAttempt()),
            _ => new OperationReadback(true, true),
            CancellationToken.None);
        Assert.Equal("ErrAccessDenied", comDenied.MessageCode);

        var api = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(),
            _ => Task.FromException<string>(new InvalidOperationException("sensitive message")),
            _ => new OperationTargetLookup(true, "fp-current"),
            _ => Task.FromResult(new OperationWriteAttempt()),
            _ => new OperationReadback(true, true),
            CancellationToken.None);
        Assert.Equal(OperationOutcome.Failed, api.Outcome);
        Assert.Equal("ErrApiFailure", api.MessageCode);
        Assert.Equal(nameof(InvalidOperationException), api.Detail);
        Assert.DoesNotContain("sensitive", api.Detail ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DisconnectDuringOperation_ReturnsReadbackFailed()
    {
        var readCount = 0;
        var result = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(),
            _ =>
            {
                readCount++;
                return readCount == 1
                    ? Task.FromResult("snapshot")
                    : Task.FromException<string>(new IOException("device disconnected"));
            },
            _ => new OperationTargetLookup(true, "fp-current"),
            _ => Task.FromResult(new OperationWriteAttempt(OperationOutcome.Accepted)),
            _ => new OperationReadback(true, true),
            CancellationToken.None);

        Assert.Equal(OperationOutcome.ReadbackFailed, result.Outcome);
        Assert.Equal("ErrReadbackUnverified", result.MessageCode);
        Assert.Equal("unverified", result.ReadbackSummary);
        Assert.True(result.SystemMayHaveChanged);
    }

    [Fact]
    public async Task CancellationAfterAcceptedWrite_StillPerformsSafeReadback()
    {
        using var source = new CancellationTokenSource();
        var readCount = 0;
        var result = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(),
            _ =>
            {
                readCount++;
                return Task.FromResult("snapshot");
            },
            _ => new OperationTargetLookup(true, "fp-current"),
            _ =>
            {
                source.Cancel();
                return Task.FromResult(new OperationWriteAttempt(OperationOutcome.Accepted));
            },
            _ => new OperationReadback(true, true),
            source.Token);

        Assert.Equal(OperationOutcome.Confirmed, result.Outcome);
        Assert.Equal("write_confirmed_after_cancel", result.Detail);
        Assert.True(result.SystemMayHaveChanged);
        Assert.Equal(2, readCount);
    }

    [Fact]
    public async Task ReadbackTimeoutAfterAcceptedWrite_IsUnverifiedAndMayHaveChanged()
    {
        var readCount = 0;
        var result = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(),
            async token =>
            {
                readCount++;
                if (readCount == 1)
                {
                    return "snapshot";
                }

                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return "snapshot";
            },
            _ => new OperationTargetLookup(true, "fp-current"),
            _ => Task.FromResult(new OperationWriteAttempt(OperationOutcome.Accepted)),
            _ => new OperationReadback(true, true),
            CancellationToken.None,
            TimeSpan.FromMilliseconds(50));

        Assert.Equal(OperationOutcome.ReadbackFailed, result.Outcome);
        Assert.Equal("ErrReadbackUnverified", result.MessageCode);
        Assert.Equal("readback_timeout", result.Detail);
        Assert.Equal("unverified", result.ReadbackSummary);
        Assert.True(result.SystemMayHaveChanged);
        Assert.Equal(2, readCount);
    }

    [Fact]
    public async Task MissingCurrentFingerprint_RejectsWrite()
    {
        var writes = 0;
        var result = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(fingerprint: "fp-expected"),
            _ => Task.FromResult("snapshot"),
            _ => new OperationTargetLookup(true, null),
            _ => { writes++; return Task.FromResult(new OperationWriteAttempt()); },
            _ => new OperationReadback(true, true),
            CancellationToken.None);

        Assert.Equal(OperationOutcome.StaleIdentity, result.Outcome);
        Assert.Equal("ErrIdentityMismatch", result.MessageCode);
        Assert.Equal(0, writes);
        Assert.False(result.SystemMayHaveChanged);
    }

    [Fact]
    public async Task SnapshotAwareOverload_PassesVerifiedIdentityToWriteAndReadback()
    {
        string? writeSnapshot = null;
        string? writeFingerprint = null;
        string? verifyFingerprint = null;
        var result = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(fingerprint: "job-fp"),
            _ => Task.FromResult("before-snapshot"),
            _ => new OperationTargetLookup(true, "job-fp"),
            (snapshot, lookup, _) =>
            {
                writeSnapshot = snapshot;
                writeFingerprint = lookup.CurrentFingerprint;
                return Task.FromResult(new OperationWriteAttempt(OperationOutcome.Accepted));
            },
            (_, lookup) =>
            {
                verifyFingerprint = lookup.CurrentFingerprint;
                return new OperationReadback(true, true, "ok");
            },
            CancellationToken.None);

        Assert.Equal(OperationOutcome.Confirmed, result.Outcome);
        Assert.Equal("before-snapshot", writeSnapshot);
        Assert.Equal("job-fp", writeFingerprint);
        Assert.Equal("job-fp", verifyFingerprint);
    }

    [Fact]
    public async Task LookupFailureOutcome_IsPreservedWithoutWrite()
    {
        var writes = 0;
        var result = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(),
            _ => Task.FromResult("snapshot"),
            _ => new OperationTargetLookup(false, FailureOutcome: OperationOutcome.Rejected, FailureMessageCode: "ErrEnumerationIncomplete"),
            _ => { writes++; return Task.FromResult(new OperationWriteAttempt()); },
            _ => new OperationReadback(true, true),
            CancellationToken.None);

        Assert.Equal(OperationOutcome.Rejected, result.Outcome);
        Assert.Equal("ErrEnumerationIncomplete", result.MessageCode);
        Assert.Equal(0, writes);
        Assert.False(result.SystemMayHaveChanged);
    }

    [Fact]
    public async Task UncertainWriteAttempt_PreservesMayHaveChangedAndUsesBoundedReadback()
    {
        var readCount = 0;
        var mismatch = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(),
            _ =>
            {
                readCount++;
                return Task.FromResult("snapshot");
            },
            _ => new OperationTargetLookup(true, "fp-current"),
            _ => Task.FromResult(new OperationWriteAttempt(OperationOutcome.Cancelled, "OpCancelled", "write_cancelled_uncertain", Uncertain: true)),
            _ => new OperationReadback(true, false, "False"),
            CancellationToken.None);

        Assert.Equal(OperationOutcome.ReadbackFailed, mismatch.Outcome);
        Assert.Equal("ErrReadbackMismatch", mismatch.MessageCode);
        Assert.Equal("write_cancelled_uncertain", mismatch.Detail);
        Assert.True(mismatch.SystemMayHaveChanged);
        Assert.False(mismatch.IsConfirmed);
        Assert.Equal(2, readCount);

        var confirmedReads = 0;
        var confirmed = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(),
            _ =>
            {
                confirmedReads++;
                return Task.FromResult("snapshot");
            },
            _ => new OperationTargetLookup(true, "fp-current"),
            _ => Task.FromResult(new OperationWriteAttempt(OperationOutcome.Failed, "ErrApiFailure", nameof(InvalidOperationException), Uncertain: true)),
            _ => new OperationReadback(true, true, "True"),
            CancellationToken.None);

        Assert.Equal(OperationOutcome.Confirmed, confirmed.Outcome);
        Assert.Equal("True", confirmed.ReadbackSummary);
        Assert.True(confirmed.SystemMayHaveChanged);
        Assert.True(confirmed.IsConfirmed);
        Assert.Equal(2, confirmedReads);

        var timeoutReads = 0;
        var timeout = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(),
            async token =>
            {
                timeoutReads++;
                if (timeoutReads == 1)
                {
                    return "snapshot";
                }

                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return "snapshot";
            },
            _ => new OperationTargetLookup(true, "fp-current"),
            _ => Task.FromResult(new OperationWriteAttempt(OperationOutcome.Failed, "ErrApiFailure", nameof(InvalidOperationException), Uncertain: true)),
            _ => new OperationReadback(true, true),
            CancellationToken.None,
            TimeSpan.FromMilliseconds(50));

        Assert.Equal(OperationOutcome.ReadbackFailed, timeout.Outcome);
        Assert.Equal("ErrReadbackUnverified", timeout.MessageCode);
        Assert.Equal("readback_timeout", timeout.Detail);
        Assert.True(timeout.SystemMayHaveChanged);
        Assert.Equal(2, timeoutReads);
    }

    [Fact]
    public async Task UncertainWriteAttempt_RemainsUnverifiedWhenNativeCompletesAfterReadbackSample()
    {
        var completionLease = new FakeCompletionLease();
        var readCount = 0;
        var result = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(),
            _ =>
            {
                if (Interlocked.Increment(ref readCount) == 1)
                {
                    return Task.FromResult("before");
                }

                // Capture the matching sample while native work is still pending,
                // then complete native work before OperationRunner classifies it.
                var sample = "paired";
                Assert.False(completionLease.NativeCompleted);
                completionLease.CompleteNative();
                return Task.FromResult(sample);
            },
            _ => new OperationTargetLookup(true, "fp-current"),
            _ => Task.FromResult(new OperationWriteAttempt(
                OperationOutcome.Cancelled,
                "OpCancelled",
                "write_cancelled_uncertain",
                Uncertain: true)
            {
                CompletionLease = completionLease,
            }),
            snapshot => new OperationReadback(true, true, snapshot == "paired" ? "Paired" : "Unexpected"),
            CancellationToken.None);

        Assert.Equal(OperationOutcome.ReadbackFailed, result.Outcome);
        Assert.Equal("ErrReadbackUnverified", result.MessageCode);
        Assert.Equal("Paired", result.ReadbackSummary);
        Assert.Equal("write_cancelled_uncertain", result.Detail);
        Assert.True(result.SystemMayHaveChanged);
        Assert.False(result.IsConfirmed);
        Assert.Equal(2, Volatile.Read(ref readCount));
        Assert.True(completionLease.NativeCompleted);
        Assert.True(completionLease.IsDisposed);
    }

    [Fact]
    public void FingerprintComparison_RequiresBothFingerprints()
    {
        Assert.True(OperationRunner.FingerprintMismatch(null, "current"));
        Assert.True(OperationRunner.FingerprintMismatch("expected", null));
        Assert.True(OperationRunner.FingerprintMismatch(null, null));
        Assert.True(OperationRunner.FingerprintMismatch("", "current"));
        Assert.True(OperationRunner.FingerprintMismatch("expected", "  "));
        Assert.False(OperationRunner.FingerprintMismatch("same", "same"));
        Assert.True(OperationRunner.FingerprintMismatch("expected", "current"));
        Assert.True(OperationRunner.FingerprintMismatch("Same", "same"));
    }

    private sealed class FakeCompletionLease : IOperationCompletionLease
    {
        public bool NativeCompleted { get; private set; }

        public bool IsDisposed { get; private set; }

        public void CompleteNative() => NativeCompleted = true;

        public void Dispose() => IsDisposed = true;
    }
}
