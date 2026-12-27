using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Providers.Live;
using HostAgent.DeviceControlCenter.Providers.Simulated;
using HostAgent.DeviceControlCenter.Services;
using Xunit;

namespace HostAgent.DeviceControlCenter.Tests;

public sealed class PrinterRegressionTests
{
    private static PrintJobRecord Job(
        int jobId = 42,
        bool owned = true,
        PrintJobState state = PrintJobState.Normal,
        DateTimeOffset? submittedAt = null,
        string? fingerprint = null,
        string printer = "Printer A",
        string submitter = "user-a")
    {
        var submitted = submittedAt ?? TestSnapshots.MeasuredAt.AddMinutes(-5);
        return new PrintJobRecord
        {
            JobId = jobId,
            IdentityFingerprint = fingerprint ?? PrintJobIdentity.ComputeFingerprint(printer, jobId, submitted, submitter),
            IsOwnedByCurrentUser = owned,
            State = state,
            PageCount = 2,
            SubmittedAt = submitted,
        };
    }

    private static PrinterRecord Printer(
        string id = "Printer A",
        IReadOnlyList<PrintJobRecord>? jobs = null,
        bool jobsComplete = true,
        bool isDefault = false,
        string? fingerprint = null) =>
        TestSnapshots.Printer(
            id,
            isDefault: isDefault,
            jobCount: jobs?.Count ?? 0,
            jobs: jobs) with
        {
            JobsComplete = jobsComplete,
            IdentityFingerprint = fingerprint ?? $"{id}|fingerprint",
        };

    [Fact]
    public void PrintJobIdentity_IsDeterministicAndUsesAllStableComponents()
    {
        var timestamp = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var baseline = PrintJobIdentity.ComputeFingerprint("Queue", 7, timestamp, "DOMAIN\\user");

        Assert.NotNull(baseline);
        Assert.StartsWith("Queue|7|", baseline, StringComparison.Ordinal);
        Assert.DoesNotContain("DOMAIN", baseline!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("user", baseline!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(baseline, PrintJobIdentity.ComputeFingerprint("Queue", 7, timestamp, "DOMAIN\\user"));
        Assert.Equal(
            baseline,
            PrintJobIdentity.ComputeFingerprint("Queue", 7, new DateTimeOffset(2026, 1, 2, 4, 4, 5, TimeSpan.FromHours(1)), "domain\\USER"));

        Assert.NotEqual(baseline, PrintJobIdentity.ComputeFingerprint("Queue2", 7, timestamp, "DOMAIN\\user"));
        Assert.NotEqual(baseline, PrintJobIdentity.ComputeFingerprint("Queue", 8, timestamp, "DOMAIN\\user"));
        Assert.NotEqual(baseline, PrintJobIdentity.ComputeFingerprint("Queue", 7, timestamp.AddSeconds(1), "DOMAIN\\user"));
        Assert.NotEqual(baseline, PrintJobIdentity.ComputeFingerprint("Queue", 7, timestamp, "DOMAIN\\other"));

        Assert.Null(PrintJobIdentity.ComputeFingerprint(null, 7, timestamp, "user"));
        Assert.Null(PrintJobIdentity.ComputeFingerprint("Queue", 0, timestamp, "user"));
        Assert.Null(PrintJobIdentity.ComputeFingerprint("Queue", 7, null, "user"));
        Assert.Null(PrintJobIdentity.ComputeFingerprint("Queue", 7, timestamp, " "));
    }

    [Fact]
    public void LocateJob_RequiresOwnershipTimeFingerprintAndUniqueness()
    {
        var valid = Job();
        var snapshot = PrintSnapshot(Printer(jobs: [valid]));
        var found = WindowsPrinterProvider.LocateJob(snapshot, "Printer A", valid.JobId, WindowsPrinterProvider.JobAction.Cancel);

        var duplicate = WindowsPrinterProvider.LocateJob(
            PrintSnapshot(Printer(jobs: [valid, valid with { PageCount = 3 }])),
            "Printer A",
            valid.JobId,
            WindowsPrinterProvider.JobAction.Pause);
        var notOwned = WindowsPrinterProvider.LocateJob(
            PrintSnapshot(Printer(jobs: [valid with { IsOwnedByCurrentUser = false }])),
            "Printer A",
            valid.JobId,
            WindowsPrinterProvider.JobAction.Pause);
        var missingTime = WindowsPrinterProvider.LocateJob(
            PrintSnapshot(Printer(jobs: [valid with { SubmittedAt = null }])),
            "Printer A",
            valid.JobId,
            WindowsPrinterProvider.JobAction.Pause);
        var missingFingerprint = WindowsPrinterProvider.LocateJob(
            PrintSnapshot(Printer(jobs: [valid with { IdentityFingerprint = null }])),
            "Printer A",
            valid.JobId,
            WindowsPrinterProvider.JobAction.Pause);
        var completed = WindowsPrinterProvider.LocateJob(
            PrintSnapshot(Printer(jobs: [valid with { State = PrintJobState.Completed }])),
            "Printer A",
            valid.JobId,
            WindowsPrinterProvider.JobAction.Cancel);
        var incomplete = WindowsPrinterProvider.LocateJob(
            PrintSnapshot(Printer(jobs: [valid], jobsComplete: false)),
            "Printer A",
            valid.JobId,
            WindowsPrinterProvider.JobAction.Cancel);

        Assert.True(found.Found);
        Assert.Equal(valid.IdentityFingerprint, found.CurrentFingerprint);
        Assert.False(duplicate.Found);
        Assert.Equal("ErrAmbiguousIdentity", duplicate.FailureMessageCode);
        Assert.False(notOwned.Found);
        Assert.Equal("ErrAccessDenied", notOwned.FailureMessageCode);
        Assert.False(missingTime.Found);
        Assert.Equal("ErrIdentityIncomplete", missingTime.FailureMessageCode);
        Assert.False(missingFingerprint.Found);
        Assert.Equal("ErrIdentityIncomplete", missingFingerprint.FailureMessageCode);
        Assert.False(completed.Found);
        Assert.Equal("ErrJobAlreadyCompleted", completed.FailureMessageCode);
        Assert.False(incomplete.Found);
        Assert.Equal("ErrEnumerationIncomplete", incomplete.FailureMessageCode);
    }

    [Fact]
    public async Task RecycledJobId_WithDifferentTimeOrOwner_IsRejectedBeforeWrite()
    {
        var original = Job(jobId: 42, submittedAt: TestSnapshots.MeasuredAt.AddMinutes(-10), submitter: "user-a");
        var recycledTime = Job(jobId: 42, submittedAt: TestSnapshots.MeasuredAt.AddMinutes(-1), submitter: "user-a");
        var recycledOwner = Job(jobId: 42, submittedAt: TestSnapshots.MeasuredAt.AddMinutes(-10), submitter: "user-b");
        var snapshot = PrintSnapshot(Printer(jobs: [recycledTime]));

        Assert.NotEqual(original.IdentityFingerprint, recycledTime.IdentityFingerprint);
        Assert.NotEqual(original.IdentityFingerprint, recycledOwner.IdentityFingerprint);

        var writes = 0;
        var result = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(fingerprint: original.IdentityFingerprint),
            _ => Task.FromResult(snapshot),
            current => WindowsPrinterProvider.LocateJob(current, "Printer A", 42, WindowsPrinterProvider.JobAction.Pause),
            (_, _, _) =>
            {
                writes++;
                return Task.FromResult(new OperationWriteAttempt(OperationOutcome.Accepted));
            },
            (current, _) => WindowsPrinterProvider.VerifyJob(current, "Printer A", 42, original.IdentityFingerprint, WindowsPrinterProvider.JobAction.Pause),
            CancellationToken.None);

        Assert.Equal(0, writes);
        Assert.Equal(OperationOutcome.StaleIdentity, result.Outcome);
        Assert.Equal("ErrIdentityMismatch", result.MessageCode);
        Assert.False(result.SystemMayHaveChanged);
    }

    [Fact]
    public async Task CancelReadback_AbsenceInPartialList_IsNotConfirmation()
    {
        var job = Job(jobId: 42);
        var before = PrintSnapshot(Printer(jobs: [job]));
        var partialAfter = PrintSnapshot(Printer(jobs: [], jobsComplete: false));
        var writes = 0;

        var result = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(fingerprint: job.IdentityFingerprint),
            _ => Task.FromResult(before),
            current => WindowsPrinterProvider.LocateJob(current, "Printer A", 42, WindowsPrinterProvider.JobAction.Cancel),
            (_, _, _) =>
            {
                writes++;
                return Task.FromResult(new OperationWriteAttempt(OperationOutcome.Accepted));
            },
            (_, _) => WindowsPrinterProvider.VerifyJob(partialAfter, "Printer A", 42, job.IdentityFingerprint, WindowsPrinterProvider.JobAction.Cancel),
            CancellationToken.None);

        Assert.Equal(1, writes);
        Assert.Equal(OperationOutcome.ReadbackFailed, result.Outcome);
        Assert.Equal("ErrEnumerationIncomplete", result.MessageCode);
        Assert.True(result.SystemMayHaveChanged);
    }

    [Fact]
    public async Task CancelReadback_CompletedOrPrintedState_IsNotConfirmation()
    {
        var job = Job(jobId: 42);
        var before = PrintSnapshot(Printer(jobs: [job]));
        var completedAfter = PrintSnapshot(Printer(jobs: [job with { State = PrintJobState.Completed }]));

        var completedResult = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(fingerprint: job.IdentityFingerprint),
            _ => Task.FromResult(before),
            current => WindowsPrinterProvider.LocateJob(current, "Printer A", 42, WindowsPrinterProvider.JobAction.Cancel),
            (_, _, _) => Task.FromResult(new OperationWriteAttempt(OperationOutcome.Accepted)),
            (_, _) => WindowsPrinterProvider.VerifyJob(completedAfter, "Printer A", 42, job.IdentityFingerprint, WindowsPrinterProvider.JobAction.Cancel),
            CancellationToken.None);

        var removedResult = await OperationRunner.ExecuteAsync(
            TestSnapshots.Guard(fingerprint: job.IdentityFingerprint),
            _ => Task.FromResult(before),
            current => WindowsPrinterProvider.LocateJob(current, "Printer A", 42, WindowsPrinterProvider.JobAction.Cancel),
            (_, _, _) => Task.FromResult(new OperationWriteAttempt(OperationOutcome.Accepted)),
            (_, _) => WindowsPrinterProvider.VerifyJob(PrintSnapshot(Printer(jobs: [])), "Printer A", 42, job.IdentityFingerprint, WindowsPrinterProvider.JobAction.Cancel),
            CancellationToken.None);

        Assert.Equal(OperationOutcome.ReadbackFailed, completedResult.Outcome);
        Assert.Equal("ErrJobAlreadyCompleted", completedResult.MessageCode);
        Assert.True(completedResult.SystemMayHaveChanged);
        Assert.Equal(OperationOutcome.Confirmed, removedResult.Outcome);
        Assert.True(removedResult.SystemMayHaveChanged);
    }

    [Fact]
    public void VerifyJob_UsesJobFingerprint_NotPrinterFingerprint()
    {
        var job = Job(jobId: 42, state: PrintJobState.Paused);
        var printer = Printer(jobs: [job]);
        var snapshot = PrintSnapshot(printer);

        var wrongFingerprint = WindowsPrinterProvider.VerifyJob(
            snapshot,
            printer.Identity.StableId,
            job.JobId,
            printer.IdentityFingerprint,
            WindowsPrinterProvider.JobAction.Pause);
        var correctFingerprint = WindowsPrinterProvider.VerifyJob(
            snapshot,
            printer.Identity.StableId,
            job.JobId,
            job.IdentityFingerprint,
            WindowsPrinterProvider.JobAction.Pause);

        Assert.False(wrongFingerprint.Matches);
        Assert.Equal("ErrIdentityMismatch", wrongFingerprint.MessageCode);
        Assert.True(correctFingerprint.Matches);
        Assert.True(OperationRunner.FingerprintMismatch(printer.IdentityFingerprint, job.IdentityFingerprint));
    }

    [Fact]
    public void PauseResumeAndCancelReadbacks_RequireMatchingStateAndIdentity()
    {
        var normal = Job(jobId: 42, state: PrintJobState.Normal);
        var paused = normal with { State = PrintJobState.Paused };
        var recycled = normal with { IdentityFingerprint = "recycled-fingerprint" };

        var pauseConfirmed = WindowsPrinterProvider.VerifyJob(
            PrintSnapshot(Printer(jobs: [paused])), "Printer A", 42, normal.IdentityFingerprint, WindowsPrinterProvider.JobAction.Pause);
        var pauseMismatch = WindowsPrinterProvider.VerifyJob(
            PrintSnapshot(Printer(jobs: [normal])), "Printer A", 42, normal.IdentityFingerprint, WindowsPrinterProvider.JobAction.Pause);
        var resumeConfirmed = WindowsPrinterProvider.VerifyJob(
            PrintSnapshot(Printer(jobs: [normal])), "Printer A", 42, normal.IdentityFingerprint, WindowsPrinterProvider.JobAction.Resume);
        var resumeMismatch = WindowsPrinterProvider.VerifyJob(
            PrintSnapshot(Printer(jobs: [paused])), "Printer A", 42, normal.IdentityFingerprint, WindowsPrinterProvider.JobAction.Resume);
        var cancelStillPresent = WindowsPrinterProvider.VerifyJob(
            PrintSnapshot(Printer(jobs: [normal])), "Printer A", 42, normal.IdentityFingerprint, WindowsPrinterProvider.JobAction.Cancel);
        var cancelRecycled = WindowsPrinterProvider.VerifyJob(
            PrintSnapshot(Printer(jobs: [recycled])), "Printer A", 42, normal.IdentityFingerprint, WindowsPrinterProvider.JobAction.Cancel);

        Assert.True(pauseConfirmed.Matches);
        Assert.False(pauseMismatch.Matches);
        Assert.Equal("ErrReadbackMismatch", pauseMismatch.MessageCode);
        Assert.True(resumeConfirmed.Matches);
        Assert.False(resumeMismatch.Matches);
        Assert.False(cancelStillPresent.Matches);
        Assert.Equal("ErrReadbackMismatch", cancelStillPresent.MessageCode);
        Assert.False(cancelRecycled.Matches);
        Assert.Equal("ErrIdentityMismatch", cancelRecycled.MessageCode);
    }

    [Theory]
    [InlineData(PrintJobState.Normal, true)]
    [InlineData(PrintJobState.Spooling, true)]
    [InlineData(PrintJobState.Printing, true)]
    [InlineData(PrintJobState.Paused, false)]
    [InlineData(PrintJobState.Error, false)]
    [InlineData(PrintJobState.Deleting, false)]
    [InlineData(PrintJobState.Completed, false)]
    [InlineData(PrintJobState.Unknown, false)]
    public void ResumeReadback_ConfirmsOnlyExplicitActiveSameJobStates(PrintJobState state, bool expected)
    {
        var job = Job(jobId: 42, state: state);
        var result = WindowsPrinterProvider.VerifyJob(
            PrintSnapshot(Printer(jobs: [job])),
            "Printer A",
            42,
            job.IdentityFingerprint,
            WindowsPrinterProvider.JobAction.Resume);

        Assert.Equal(expected, result.Matches);
        Assert.Equal(state.ToString(), result.Summary);
        if (expected) Assert.Null(result.MessageCode);
        else Assert.Equal("ErrReadbackMismatch", result.MessageCode);
    }

    [Fact]
    public void ResumeTarget_IsAcceptedOnlyWhenSameJobIsPaused()
    {
        var paused = Job(jobId: 42, state: PrintJobState.Paused);
        var ready = WindowsPrinterProvider.LocateJob(
            PrintSnapshot(Printer(jobs: [paused])),
            "Printer A",
            42,
            WindowsPrinterProvider.JobAction.Resume);
        var error = WindowsPrinterProvider.LocateJob(
            PrintSnapshot(Printer(jobs: [paused with { State = PrintJobState.Error }])),
            "Printer A",
            42,
            WindowsPrinterProvider.JobAction.Resume);

        Assert.True(ready.Found);
        Assert.False(error.Found);
        Assert.Equal(OperationOutcome.Rejected, error.FailureOutcome);
        Assert.Equal("ErrJobNotResumable", error.FailureMessageCode);
    }

    [Fact]
    public void RemoteQueueJobWrites_FailClosedWithoutVerifiedLocalOwnership()
    {
        const string current = "CORP\\operator";

        Assert.False(WindowsPrinterProvider.IsOwnedByCurrentUser(current, current, PrinterConnectionType.Network));
        Assert.False(WindowsPrinterProvider.IsOwnedByCurrentUser("operator", current, PrinterConnectionType.Network));
        Assert.False(WindowsPrinterProvider.IsOwnedByCurrentUser("OTHER\\operator", current, PrinterConnectionType.Network));
        Assert.False(WindowsPrinterProvider.IsOwnedByCurrentUser(current, current, PrinterConnectionType.Local));
        Assert.False(WindowsPrinterProvider.IsOwnedByCurrentUser("operator", current, PrinterConnectionType.Local));
        Assert.False(WindowsPrinterProvider.IsOwnedByCurrentUser("OTHER\\operator", current, PrinterConnectionType.Local));
        Assert.False(WindowsPrinterProvider.IsOwnedByCurrentUser(null, current, PrinterConnectionType.Network));

        var exactLookingRemoteJob = Job() with
        {
            IsOwnedByCurrentUser = WindowsPrinterProvider.IsOwnedByCurrentUser(current, current, PrinterConnectionType.Network),
        };
        var blockedWrite = WindowsPrinterProvider.LocateJob(
            PrintSnapshot(Printer(jobs: [exactLookingRemoteJob]) with { ConnectionType = PrinterConnectionType.Network }),
            "Printer A",
            exactLookingRemoteJob.JobId,
            WindowsPrinterProvider.JobAction.Pause);

        Assert.False(blockedWrite.Found);
        Assert.Equal(OperationOutcome.Rejected, blockedWrite.FailureOutcome);
        Assert.Equal("ErrAccessDenied", blockedWrite.FailureMessageCode);
    }

    [Theory]
    [InlineData("192.0.2.10", PrinterConnectionType.Unknown)]
    [InlineData("CustomTcpMonitor", PrinterConnectionType.Unknown)]
    [InlineData("USBRemote", PrinterConnectionType.Unknown)]
    [InlineData("USB 1", PrinterConnectionType.Unknown)]
    [InlineData("COM 1", PrinterConnectionType.Unknown)]
    [InlineData("COM+1", PrinterConnectionType.Unknown)]
    [InlineData("LPT-1", PrinterConnectionType.Unknown)]
    [InlineData("USB001", PrinterConnectionType.Local)]
    public void PrinterPortAndSubmitterNames_CannotAuthorizeJobMutation(
        string port,
        PrinterConnectionType expectedScope)
    {
        const string current = "CORP\\operator";
        var scope = WindowsPrinterProvider.ClassifyConnection("Printer A", "Printer A", "Driver", port);

        Assert.Equal(expectedScope, scope);
        Assert.False(WindowsPrinterProvider.IsOwnedByCurrentUser(current, current, scope));

        var exactLookingJob = Job() with
        {
            IsOwnedByCurrentUser = WindowsPrinterProvider.IsOwnedByCurrentUser(current, current, scope),
        };
        foreach (var action in Enum.GetValues<WindowsPrinterProvider.JobAction>())
        {
            var blockedWrite = WindowsPrinterProvider.LocateJob(
                PrintSnapshot(Printer(jobs: [exactLookingJob]) with { ConnectionType = scope }),
                "Printer A",
                exactLookingJob.JobId,
                action);

            Assert.False(blockedWrite.Found);
            Assert.Equal(OperationOutcome.Rejected, blockedWrite.FailureOutcome);
            Assert.Equal("ErrAccessDenied", blockedWrite.FailureMessageCode);
        }
    }

    [Fact]
    public void LocalQueueNameAndPortDoNotVerifyJobOwner()
    {
        const string current = "CORP\\operator";
        var scope = WindowsPrinterProvider.ClassifyConnection("Printer A", "Printer A", "Driver", "USB001");

        Assert.Equal(PrinterConnectionType.Local, scope);
        Assert.False(WindowsPrinterProvider.IsOwnedByCurrentUser(current, current, scope));
        Assert.False(WindowsPrinterProvider.IsOwnedByCurrentUser("operator", current, scope));
        Assert.False(WindowsPrinterProvider.IsOwnedByCurrentUser("OTHER\\operator", current, scope));
    }

    [Fact]
    public void VerifyDefaultPrinter_RequiresIdentityAndDefaultState()
    {
        var printer = Printer(isDefault: true);
        var snapshot = PrintSnapshot(printer);

        var confirmed = WindowsPrinterProvider.VerifyDefaultPrinter(snapshot, printer.Identity.StableId, printer.IdentityFingerprint);
        var wrongIdentity = WindowsPrinterProvider.VerifyDefaultPrinter(snapshot, printer.Identity.StableId, "other-fingerprint");
        var notDefault = WindowsPrinterProvider.VerifyDefaultPrinter(
            PrintSnapshot(printer with { IsDefault = false }),
            printer.Identity.StableId,
            printer.IdentityFingerprint);
        var missing = WindowsPrinterProvider.VerifyDefaultPrinter(
            PrintSnapshot(),
            printer.Identity.StableId,
            printer.IdentityFingerprint);

        Assert.True(confirmed.Matches);
        Assert.False(wrongIdentity.Matches);
        Assert.Equal("ErrIdentityMismatch", wrongIdentity.MessageCode);
        Assert.False(notDefault.Matches);
        Assert.Equal("ErrReadbackMismatch", notDefault.MessageCode);
        Assert.False(missing.TargetFound);
        Assert.False(missing.Matches);
    }

    [Fact]
    public void WiaScannerIdentity_UsesDeviceIdAndProperties_WithoutIndexFallback()
    {
        Assert.Equal(7, WindowsPrinterProvider.WiaDipDevName);
        Assert.Equal(4, WindowsPrinterProvider.WiaDipDevDesc);
        Assert.Null(WindowsPrinterProvider.CreateScannerRecord(null, "Name", TestSnapshots.MeasuredAt));
        Assert.Null(WindowsPrinterProvider.CreateScannerRecord("  ", "Name", TestSnapshots.MeasuredAt));

        var first = WindowsPrinterProvider.CreateScannerRecord("wia-device-a", "Flatbed", TestSnapshots.MeasuredAt);
        var second = WindowsPrinterProvider.CreateScannerRecord("wia-device-b", "Flatbed", TestSnapshots.MeasuredAt);
        var unnamed = WindowsPrinterProvider.CreateScannerRecord("wia-device-c", null, TestSnapshots.MeasuredAt);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotNull(unnamed);
        Assert.Equal("wia-device-a", first!.Identity.StableId);
        Assert.Equal("wia-device-a|Flatbed", first.IdentityFingerprint);
        Assert.Equal("Flatbed", first.DisplayName);
        Assert.NotEqual(first.Identity.StableId, second!.Identity.StableId);
        Assert.NotEqual(first.IdentityFingerprint, second.IdentityFingerprint);
        Assert.Equal("Scanner", unnamed!.DisplayName);
        Assert.Equal("wia-device-c|Scanner", unnamed.IdentityFingerprint);
        Assert.DoesNotContain("wia:1", first.Identity.StableId, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SimulatedPrinterJobs_HaveIdentities_AndWritesStayBlocked()
    {
        var provider = new SimulatedPrinterProvider(new FixedTimeProvider(TestSnapshots.MeasuredAt));
        var snapshot = await provider.ReadAsync(CancellationToken.None);
        var printer = snapshot.Printers[0];
        var job = printer.Jobs.First(candidate => candidate.IsOwnedByCurrentUser);

        Assert.All(snapshot.Printers, candidate => Assert.True(candidate.JobsComplete));
        Assert.All(printer.Jobs.Where(candidate => candidate.JobId > 0), candidate =>
            Assert.False(string.IsNullOrWhiteSpace(candidate.IdentityFingerprint)));

        var results = new[]
        {
            await provider.PauseJobAsync(printer.Identity.StableId, job.IdentityFingerprint, job.JobId, confirmed: true, CancellationToken.None),
            await provider.ResumeJobAsync(printer.Identity.StableId, job.IdentityFingerprint, job.JobId, confirmed: true, CancellationToken.None),
            await provider.CancelJobAsync(printer.Identity.StableId, job.IdentityFingerprint, job.JobId, confirmed: true, CancellationToken.None),
        };

        Assert.All(results, result =>
        {
            Assert.Equal(OperationOutcome.SimulationBlocked, result.Outcome);
            Assert.False(result.SystemMayHaveChanged);
        });
    }

    private static PrinterSnapshot PrintSnapshot(params PrinterRecord[] printers) =>
        TestSnapshots.Printers(printers: printers, scanners: []);
}
