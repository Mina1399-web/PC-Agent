using System.Printing;
using System.Runtime.InteropServices;
using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Services;

namespace HostAgent.DeviceControlCenter.Providers.Live;

public sealed partial class WindowsPrinterProvider
{
    public Task<OperationResult> SetDefaultPrinterAsync(string printerFullName, string? expectedFingerprint, bool confirmed, CancellationToken cancellationToken)
    {
        var guard = new OperationGuard("ActionPrinterDefaultSet", printerFullName, expectedFingerprint, IsSimulated, true, confirmed, timeProvider);
        return OperationRunner.ExecuteAsync(
            guard,
            token => Task.Run(() => ReadCore(token, includeScanners: false), token),
            snapshot => LocatePrinter(snapshot, printerFullName),
            (snapshot, lookup, token) => Task.Run(() => WriteDefaultPrinter(printerFullName, lookup.CurrentFingerprint), token),
            (snapshot, lookup) => VerifyDefaultPrinter(snapshot, printerFullName, lookup.CurrentFingerprint),
            cancellationToken);
    }

    public Task<OperationResult> PauseJobAsync(string printerFullName, string? expectedJobFingerprint, int jobId, bool confirmed, CancellationToken cancellationToken) =>
        ExecuteJobActionAsync("ActionPrinterJobPaused", printerFullName, expectedJobFingerprint, jobId, confirmed, JobAction.Pause, cancellationToken);

    public Task<OperationResult> ResumeJobAsync(string printerFullName, string? expectedJobFingerprint, int jobId, bool confirmed, CancellationToken cancellationToken) =>
        ExecuteJobActionAsync("ActionPrinterJobResumed", printerFullName, expectedJobFingerprint, jobId, confirmed, JobAction.Resume, cancellationToken);

    public Task<OperationResult> CancelJobAsync(string printerFullName, string? expectedJobFingerprint, int jobId, bool confirmed, CancellationToken cancellationToken) =>
        ExecuteJobActionAsync("ActionPrinterJobCancelled", printerFullName, expectedJobFingerprint, jobId, confirmed, JobAction.Cancel, cancellationToken);

    public async Task<OperationResult> OpenPrinterQueueAsync(string printerFullName, string? expectedFingerprint, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        if (IsSimulated)
        {
            return new OperationResult(OperationOutcome.SimulationBlocked, "ActionOpenSystemDialog", printerFullName, now, "ErrSimulationBlocked");
        }

        try
        {
            var snapshot = await Task.Run(() => ReadCore(cancellationToken, includeScanners: false), cancellationToken).ConfigureAwait(false);
            var lookup = LocatePrinter(snapshot, printerFullName);
            if (!lookup.Found)
            {
                return new OperationResult(
                    lookup.FailureOutcome,
                    "ActionOpenSystemDialog",
                    printerFullName,
                    now,
                    lookup.FailureMessageCode ?? "ErrIdentityMismatch");
            }

            if (OperationRunner.FingerprintMismatch(expectedFingerprint, lookup.CurrentFingerprint))
            {
                return new OperationResult(OperationOutcome.StaleIdentity, "ActionOpenSystemDialog", printerFullName, now, "ErrIdentityMismatch");
            }

            return await systemLauncher
                .OpenAsync("ActionOpenSystemDialog", printerFullName, SystemLaunchTarget.PrintQueue, printerFullName, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new OperationResult(OperationOutcome.Cancelled, "ActionOpenSystemDialog", printerFullName, timeProvider.GetUtcNow(), "OpCancelled");
        }
        catch (Exception exception)
        {
            return new OperationResult(
                OperationOutcome.Failed,
                "ActionOpenSystemDialog",
                printerFullName,
                timeProvider.GetUtcNow(),
                IsAccessDenied(exception) ? "ErrAccessDenied" : "ErrApiFailure",
                exception.GetType().Name);
        }
    }

    public Task<OperationResult> OpenPrinterSettingsAsync(string? printerFullName, CancellationToken cancellationToken) =>
        systemLauncher.OpenAsync("ActionOpenSystemDialog", printerFullName ?? "printers-settings", SystemLaunchTarget.PrintersSettings, null, cancellationToken);

    private Task<OperationResult> ExecuteJobActionAsync(
        string actionCode,
        string printerFullName,
        string? expectedJobFingerprint,
        int jobId,
        bool confirmed,
        JobAction action,
        CancellationToken cancellationToken)
    {
        var guard = new OperationGuard(actionCode, $"{printerFullName}#{jobId}", expectedJobFingerprint, IsSimulated, true, confirmed, timeProvider);
        return OperationRunner.ExecuteAsync(
            guard,
            token => Task.Run(() => ReadCore(token, includeScanners: false), token),
            snapshot => LocateJob(snapshot, printerFullName, jobId, action),
            (snapshot, lookup, token) =>
            {
                var printer = snapshot.Printers.FirstOrDefault(candidate =>
                    string.Equals(candidate.Identity.StableId, printerFullName, StringComparison.Ordinal));
                var printerFingerprint = printer?.IdentityFingerprint;
                return Task.Run(
                    () => WriteJob(printerFullName, printerFingerprint, jobId, lookup.CurrentFingerprint, action, token),
                    token);
            },
            (snapshot, lookup) => VerifyJob(snapshot, printerFullName, jobId, lookup.CurrentFingerprint, action),
            cancellationToken);
    }

    internal static OperationTargetLookup LocatePrinter(PrinterSnapshot snapshot, string printerFullName)
    {
        if (string.IsNullOrWhiteSpace(printerFullName))
        {
            return new OperationTargetLookup(false);
        }

        var matches = snapshot.Printers
            .Where(candidate => string.Equals(candidate.Identity.StableId, printerFullName, StringComparison.Ordinal))
            .ToArray();
        return matches.Length switch
        {
            0 => new OperationTargetLookup(false),
            > 1 => new OperationTargetLookup(false, FailureOutcome: OperationOutcome.Rejected, FailureMessageCode: "ErrAmbiguousIdentity"),
            _ => new OperationTargetLookup(true, matches[0].IdentityFingerprint),
        };
    }

    internal static OperationTargetLookup LocateJob(PrinterSnapshot snapshot, string printerFullName, int jobId, JobAction action)
    {
        if (jobId <= 0)
        {
            return new OperationTargetLookup(false);
        }

        var printerLookup = LocatePrinter(snapshot, printerFullName);
        if (!printerLookup.Found)
        {
            return printerLookup;
        }

        var printer = snapshot.Printers.First(candidate =>
            string.Equals(candidate.Identity.StableId, printerFullName, StringComparison.Ordinal));
        if (!printer.JobsComplete)
        {
            return new OperationTargetLookup(false, FailureOutcome: OperationOutcome.Rejected, FailureMessageCode: "ErrEnumerationIncomplete");
        }

        var matches = printer.Jobs
            .Where(candidate => candidate.JobId == jobId)
            .ToArray();
        if (matches.Length == 0)
        {
            return new OperationTargetLookup(false);
        }

        if (matches.Length > 1)
        {
            return new OperationTargetLookup(false, FailureOutcome: OperationOutcome.Rejected, FailureMessageCode: "ErrAmbiguousIdentity");
        }

        var job = matches[0];
        if (!job.IsOwnedByCurrentUser)
        {
            return new OperationTargetLookup(false, FailureOutcome: OperationOutcome.Rejected, FailureMessageCode: "ErrAccessDenied");
        }

        if (string.IsNullOrWhiteSpace(job.IdentityFingerprint) || job.SubmittedAt is null)
        {
            return new OperationTargetLookup(false, FailureOutcome: OperationOutcome.Rejected, FailureMessageCode: "ErrIdentityIncomplete");
        }

        if (job.State == PrintJobState.Completed)
        {
            return new OperationTargetLookup(false, FailureOutcome: OperationOutcome.Rejected, FailureMessageCode: "ErrJobAlreadyCompleted");
        }

        if (action == JobAction.Resume && job.State != PrintJobState.Paused)
        {
            return new OperationTargetLookup(false, FailureOutcome: OperationOutcome.Rejected, FailureMessageCode: "ErrJobNotResumable");
        }

        _ = action;
        return new OperationTargetLookup(true, job.IdentityFingerprint);
    }

    private static OperationWriteAttempt WriteDefaultPrinter(string printerFullName, string? expectedFingerprint)
    {
        if (string.IsNullOrWhiteSpace(expectedFingerprint))
        {
            return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        }

        try
        {
            using var server = new LocalPrintServer();
            using var queue = server.GetPrintQueue(printerFullName);
            if (queue is null || !string.Equals(queue.FullName, printerFullName, StringComparison.OrdinalIgnoreCase))
            {
                return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
            }

            var currentFingerprint = $"{queue.FullName}|{queue.QueuePort?.Name}";
            if (!string.Equals(currentFingerprint, expectedFingerprint, StringComparison.Ordinal))
            {
                return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return IsAccessDenied(exception)
                ? new OperationWriteAttempt(OperationOutcome.Rejected, "ErrAccessDenied")
                : new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        }

        if (SetDefaultPrinterW(printerFullName))
        {
            return new OperationWriteAttempt(OperationOutcome.Accepted);
        }

        var error = Marshal.GetLastWin32Error();
        return error == 5
            ? new OperationWriteAttempt(OperationOutcome.Rejected, "ErrAccessDenied")
            : new OperationWriteAttempt(OperationOutcome.Failed, "ErrApiFailure");
    }

    private static OperationWriteAttempt WriteJob(
        string printerFullName,
        string? expectedPrinterFingerprint,
        int jobId,
        string? expectedJobFingerprint,
        JobAction action,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(expectedPrinterFingerprint) ||
            string.IsNullOrWhiteSpace(expectedJobFingerprint) ||
            jobId <= 0)
        {
            return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
        }

        LocalPrintServer? server = null;
        PrintQueue? queue = null;
        PrintSystemJobInfo? job = null;
        var actionStarted = false;
        try
        {
            server = new LocalPrintServer();
            queue = server.GetPrintQueue(printerFullName);
            if (queue is null || !string.Equals(queue.FullName, printerFullName, StringComparison.OrdinalIgnoreCase))
            {
                return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
            }

            var currentPrinterFingerprint = $"{queue.FullName}|{queue.QueuePort?.Name}";
            if (!string.Equals(currentPrinterFingerprint, expectedPrinterFingerprint, StringComparison.Ordinal))
            {
                return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
            }

            job = queue.GetJob(jobId);
            if (job is null || job.JobIdentifier != jobId)
            {
                return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
            }

            var queueScope = WindowsPrinterProvider.ClassifyConnection(
                printerFullName,
                queue.Name,
                queue.QueueDriver?.Name,
                queue.QueuePort?.Name);
            if (!WindowsPrinterProvider.IsOwnedByCurrentUser(job.Submitter, EnvironmentQualifiedUserName(), queueScope))
            {
                return new OperationWriteAttempt(OperationOutcome.Rejected, "ErrAccessDenied", "job_not_owned");
            }

            var submitted = job.TimeJobSubmitted;
            DateTimeOffset? submittedAt = submitted > DateTime.MinValue ? new DateTimeOffset(submitted) : null;
            var currentJobFingerprint = PrintJobIdentity.ComputeFingerprint(printerFullName, jobId, submittedAt, job.Submitter);
            if (string.IsNullOrWhiteSpace(currentJobFingerprint))
            {
                return new OperationWriteAttempt(OperationOutcome.Rejected, "ErrIdentityIncomplete");
            }

            if (!string.Equals(currentJobFingerprint, expectedJobFingerprint, StringComparison.Ordinal))
            {
                return new OperationWriteAttempt(OperationOutcome.StaleIdentity, "ErrIdentityMismatch");
            }

            var currentJobState = DetermineJobState(job);
            if (currentJobState == PrintJobState.Completed)
            {
                return new OperationWriteAttempt(OperationOutcome.Rejected, "ErrJobAlreadyCompleted");
            }

            if (action == JobAction.Resume && currentJobState != PrintJobState.Paused)
            {
                return new OperationWriteAttempt(OperationOutcome.Rejected, "ErrJobNotResumable");
            }

            actionStarted = true;
            switch (action)
            {
                case JobAction.Pause:
                    job.Pause();
                    break;
                case JobAction.Resume:
                    job.Resume();
                    break;
                case JobAction.Cancel:
                    job.Cancel();
                    break;
                default:
                    return new OperationWriteAttempt(OperationOutcome.Rejected, "ErrUnsupportedAction");
            }

            return new OperationWriteAttempt(OperationOutcome.Accepted);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (!actionStarted)
        {
            return IsAccessDenied(exception)
                ? new OperationWriteAttempt(OperationOutcome.Rejected, "ErrAccessDenied")
                : new OperationWriteAttempt(OperationOutcome.Rejected, "ErrDeviceDisconnected");
        }
        finally
        {
            job?.Dispose();
            queue?.Dispose();
            server?.Dispose();
        }
    }

    internal static OperationReadback VerifyDefaultPrinter(
        PrinterSnapshot snapshot,
        string printerFullName,
        string? expectedFingerprint)
    {
        var lookup = LocatePrinter(snapshot, printerFullName);
        if (!lookup.Found)
        {
            return new OperationReadback(false, false, Summary: "missing", MessageCode: lookup.FailureMessageCode ?? "ErrDeviceDisconnected");
        }

        var printer = snapshot.Printers.First(candidate =>
            string.Equals(candidate.Identity.StableId, printerFullName, StringComparison.Ordinal));
        if (string.IsNullOrWhiteSpace(expectedFingerprint) ||
            string.IsNullOrWhiteSpace(printer.IdentityFingerprint) ||
            !string.Equals(printer.IdentityFingerprint, expectedFingerprint, StringComparison.Ordinal))
        {
            return new OperationReadback(true, false, Summary: "identity_mismatch", MessageCode: "ErrIdentityMismatch");
        }

        return new OperationReadback(
            true,
            printer.IsDefault,
            Summary: printer.IsDefault ? "default" : "not_default",
            MessageCode: printer.IsDefault ? null : "ErrReadbackMismatch");
    }

    internal static OperationReadback VerifyJob(
        PrinterSnapshot snapshot,
        string printerFullName,
        int jobId,
        string? expectedJobFingerprint,
        JobAction action)
    {
        var printerLookup = LocatePrinter(snapshot, printerFullName);
        if (!printerLookup.Found)
        {
            return new OperationReadback(
                false,
                false,
                Summary: "printer_missing",
                MessageCode: printerLookup.FailureMessageCode ?? "ErrDeviceDisconnected");
        }

        var printer = snapshot.Printers.First(candidate =>
            string.Equals(candidate.Identity.StableId, printerFullName, StringComparison.Ordinal));
        if (!printer.JobsComplete)
        {
            return new OperationReadback(true, false, Summary: "unverified", MessageCode: "ErrEnumerationIncomplete");
        }

        var matches = printer.Jobs
            .Where(candidate => candidate.JobId == jobId)
            .ToArray();
        if (matches.Length > 1)
        {
            return new OperationReadback(true, false, Summary: "ambiguous", MessageCode: "ErrAmbiguousIdentity");
        }

        var job = matches.FirstOrDefault();
        if (action == JobAction.Cancel)
        {
            if (job is null)
            {
                return new OperationReadback(true, true, Summary: "removed");
            }

            if (string.IsNullOrWhiteSpace(expectedJobFingerprint) ||
                string.IsNullOrWhiteSpace(job.IdentityFingerprint) ||
                !string.Equals(job.IdentityFingerprint, expectedJobFingerprint, StringComparison.Ordinal))
            {
                return new OperationReadback(true, false, Summary: "identity_mismatch", MessageCode: "ErrIdentityMismatch");
            }

            if (job.State == PrintJobState.Completed)
            {
                return new OperationReadback(true, false, Summary: "completed", MessageCode: "ErrJobAlreadyCompleted");
            }

            return new OperationReadback(true, false, Summary: job.State.ToString(), MessageCode: "ErrReadbackMismatch");
        }

        if (job is null)
        {
            return new OperationReadback(false, false, Summary: "missing", MessageCode: "ErrDeviceDisconnected");
        }

        if (string.IsNullOrWhiteSpace(expectedJobFingerprint) ||
            string.IsNullOrWhiteSpace(job.IdentityFingerprint) ||
            !string.Equals(job.IdentityFingerprint, expectedJobFingerprint, StringComparison.Ordinal))
        {
            return new OperationReadback(true, false, Summary: "identity_mismatch", MessageCode: "ErrIdentityMismatch");
        }

        var matchesState = action switch
        {
            JobAction.Pause => job.State == PrintJobState.Paused,
            JobAction.Resume => job.State is PrintJobState.Normal or PrintJobState.Spooling or PrintJobState.Printing,
            _ => false,
        };
        return new OperationReadback(
            true,
            matchesState,
            Summary: job.State.ToString(),
            MessageCode: matchesState ? null : "ErrReadbackMismatch");
    }

    internal enum JobAction
    {
        Pause,
        Resume,
        Cancel,
    }

    private static string EnvironmentQualifiedUserName() =>
        string.IsNullOrWhiteSpace(Environment.UserDomainName)
            ? Environment.UserName
            : $"{Environment.UserDomainName}\\{Environment.UserName}";

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDefaultPrinterW(string printerName);
}
