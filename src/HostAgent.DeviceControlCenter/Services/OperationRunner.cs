using System.Runtime.InteropServices;
using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Services;

public sealed record OperationGuard(
    string ActionCode,
    string TargetId,
    string? ExpectedFingerprint,
    bool IsSimulated,
    bool RequiresConfirmation,
    bool Confirmed,
    TimeProvider Clock);

public sealed record OperationTargetLookup(
    bool Found,
    string? CurrentFingerprint = null,
    OperationOutcome FailureOutcome = OperationOutcome.StaleIdentity,
    string? FailureMessageCode = null);

internal interface IOperationCompletionLease : IDisposable
{
    bool NativeCompleted { get; }
}

public sealed record OperationWriteAttempt(
    OperationOutcome Outcome = OperationOutcome.Accepted,
    string? MessageCode = null,
    string? Detail = null,
    bool Uncertain = false)
{
    internal IOperationCompletionLease? CompletionLease { get; init; }
}

public sealed record OperationReadback(bool TargetFound, bool Matches, string? Summary = null, string? MessageCode = null, string? Detail = null);

public static class OperationRunner
{
    private const int AccessDeniedHResult = unchecked((int)0x80070005);
    private static readonly TimeSpan DefaultReadbackTimeout = TimeSpan.FromSeconds(5);

    public static OperationResult Result(
        OperationGuard guard,
        OperationOutcome outcome,
        string? messageCode = null,
        string? detail = null,
        string? readbackSummary = null,
        bool systemMayHaveChanged = false) =>
        new(outcome, guard.ActionCode, guard.TargetId, guard.Clock.GetUtcNow(), messageCode, detail, readbackSummary)
        {
            SystemMayHaveChanged = systemMayHaveChanged,
        };

    public static Task<OperationResult> ExecuteAsync<TSnapshot>(
        OperationGuard guard,
        Func<CancellationToken, Task<TSnapshot>> readSnapshot,
        Func<TSnapshot, OperationTargetLookup> locateTarget,
        Func<CancellationToken, Task<OperationWriteAttempt>> writeAsync,
        Func<TSnapshot, OperationReadback> verifyReadback,
        CancellationToken cancellationToken,
        TimeSpan? readbackTimeout = null)
        where TSnapshot : notnull
    {
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(readSnapshot);
        ArgumentNullException.ThrowIfNull(locateTarget);
        ArgumentNullException.ThrowIfNull(writeAsync);
        ArgumentNullException.ThrowIfNull(verifyReadback);
        return ExecuteCoreAsync(
            guard,
            readSnapshot,
            locateTarget,
            (_, _, token) => writeAsync(token),
            (snapshot, _) => verifyReadback(snapshot),
            cancellationToken,
            readbackTimeout);
    }

    public static Task<OperationResult> ExecuteAsync<TSnapshot>(
        OperationGuard guard,
        Func<CancellationToken, Task<TSnapshot>> readSnapshot,
        Func<TSnapshot, OperationTargetLookup> locateTarget,
        Func<TSnapshot, OperationTargetLookup, CancellationToken, Task<OperationWriteAttempt>> writeAsync,
        Func<TSnapshot, OperationTargetLookup, OperationReadback> verifyReadback,
        CancellationToken cancellationToken,
        TimeSpan? readbackTimeout = null)
        where TSnapshot : notnull =>
        ExecuteCoreAsync(guard, readSnapshot, locateTarget, writeAsync, verifyReadback, cancellationToken, readbackTimeout);

    private static async Task<OperationResult> ExecuteCoreAsync<TSnapshot>(
        OperationGuard guard,
        Func<CancellationToken, Task<TSnapshot>> readSnapshot,
        Func<TSnapshot, OperationTargetLookup> locateTarget,
        Func<TSnapshot, OperationTargetLookup, CancellationToken, Task<OperationWriteAttempt>> writeAsync,
        Func<TSnapshot, OperationTargetLookup, OperationReadback> verifyReadback,
        CancellationToken cancellationToken,
        TimeSpan? readbackTimeout)
        where TSnapshot : notnull
    {
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(readSnapshot);
        ArgumentNullException.ThrowIfNull(locateTarget);
        ArgumentNullException.ThrowIfNull(writeAsync);
        ArgumentNullException.ThrowIfNull(verifyReadback);

        if (guard.IsSimulated)
        {
            return Result(guard, OperationOutcome.SimulationBlocked, "ErrSimulationBlocked");
        }

        if (guard.RequiresConfirmation && !guard.Confirmed)
        {
            return Result(guard, OperationOutcome.ConfirmationRequired, "ErrConfirmationRequired");
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Result(guard, OperationOutcome.Cancelled, "OpCancelled");
        }

        TSnapshot before;
        OperationTargetLookup target;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            before = await readSnapshot(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            target = locateTarget(before);
        }
        catch (OperationCanceledException)
        {
            return Result(guard, OperationOutcome.Cancelled, "OpCancelled");
        }
        catch (UnauthorizedAccessException)
        {
            return Result(guard, OperationOutcome.Failed, "ErrAccessDenied");
        }
        catch (COMException exception) when (exception.HResult == AccessDeniedHResult)
        {
            return Result(guard, OperationOutcome.Failed, "ErrAccessDenied");
        }
        catch (Exception exception)
        {
            return Result(guard, OperationOutcome.Failed, "ErrApiFailure", exception.GetType().Name);
        }

        if (!target.Found)
        {
            return Result(guard, target.FailureOutcome, target.FailureMessageCode ?? "ErrIdentityMismatch");
        }

        if (FingerprintMismatch(guard.ExpectedFingerprint, target.CurrentFingerprint))
        {
            return Result(guard, OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        }

        OperationWriteAttempt write;
        try
        {
            write = await writeAsync(before, target, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Result(guard, OperationOutcome.Cancelled, "OpCancelled", "write_cancelled_uncertain", systemMayHaveChanged: true);
        }
        catch (UnauthorizedAccessException)
        {
            return Result(guard, OperationOutcome.Failed, "ErrAccessDenied", "write_failed_uncertain", systemMayHaveChanged: true);
        }
        catch (COMException exception) when (exception.HResult == AccessDeniedHResult)
        {
            return Result(guard, OperationOutcome.Failed, "ErrAccessDenied", "write_failed_uncertain", systemMayHaveChanged: true);
        }
        catch (Exception exception)
        {
            return Result(guard, OperationOutcome.Failed, "ErrApiFailure", exception.GetType().Name, systemMayHaveChanged: true);
        }

        using var completionLease = write.CompletionLease;
        if (!write.Uncertain && write.Outcome is not (OperationOutcome.Accepted or OperationOutcome.Confirmed))
        {
            return Result(guard, write.Outcome, write.MessageCode, write.Detail);
        }

        var callerCancelled = cancellationToken.IsCancellationRequested;
        var nativeWasIncompleteBeforeReadback = write.Uncertain && completionLease is { NativeCompleted: false };
        var effectiveTimeout = readbackTimeout is { } requested && requested > TimeSpan.Zero
            ? requested
            : DefaultReadbackTimeout;
        OperationReadback readback;
        try
        {
            using var readbackCts = new CancellationTokenSource(effectiveTimeout);
            var after = await readSnapshot(readbackCts.Token).WaitAsync(readbackCts.Token).ConfigureAwait(false);
            readback = verifyReadback(after, target);
        }
        catch (OperationCanceledException)
        {
            return Result(
                guard,
                OperationOutcome.ReadbackFailed,
                "ErrReadbackUnverified",
                "readback_timeout",
                "unverified",
                systemMayHaveChanged: true);
        }
        catch (UnauthorizedAccessException)
        {
            return Result(
                guard,
                OperationOutcome.ReadbackFailed,
                "ErrAccessDenied",
                "readback_access_denied",
                "unverified",
                systemMayHaveChanged: true);
        }
        catch (COMException exception) when (exception.HResult == AccessDeniedHResult)
        {
            return Result(
                guard,
                OperationOutcome.ReadbackFailed,
                "ErrAccessDenied",
                "readback_access_denied",
                "unverified",
                systemMayHaveChanged: true);
        }
        catch (Exception exception)
        {
            return Result(
                guard,
                OperationOutcome.ReadbackFailed,
                "ErrReadbackUnverified",
                exception.GetType().Name,
                "unverified",
                systemMayHaveChanged: true);
        }

        if (!readback.TargetFound)
        {
            return Result(
                guard,
                OperationOutcome.ReadbackFailed,
                readback.MessageCode ?? "ErrDeviceDisconnected",
                readback.Detail ?? write.Detail,
                readback.Summary ?? "unverified",
                systemMayHaveChanged: true);
        }

        if (!readback.Matches)
        {
            return Result(
                guard,
                OperationOutcome.ReadbackFailed,
                readback.MessageCode ?? "ErrReadbackMismatch",
                readback.Detail ?? write.Detail,
                readback.Summary,
                systemMayHaveChanged: true);
        }

        if (nativeWasIncompleteBeforeReadback)
        {
            return Result(
                guard,
                OperationOutcome.ReadbackFailed,
                "ErrReadbackUnverified",
                write.Detail ?? "native_operation_pending",
                readback.Summary,
                systemMayHaveChanged: true);
        }

        return Result(
            guard,
            OperationOutcome.Confirmed,
            readback.MessageCode,
            callerCancelled ? "write_confirmed_after_cancel" : readback.Detail,
            readback.Summary,
            systemMayHaveChanged: true);
    }

    public static bool FingerprintMismatch(string? expected, string? current)
    {
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(current))
        {
            return true;
        }

        return !string.Equals(expected, current, StringComparison.Ordinal);
    }
}
