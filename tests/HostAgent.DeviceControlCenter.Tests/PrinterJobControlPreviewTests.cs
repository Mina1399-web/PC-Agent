using HostAgent.DeviceControlCenter.Localization;
using HostAgent.DeviceControlCenter.Models;
using Xunit;

namespace HostAgent.DeviceControlCenter.Tests;

public sealed class PrinterJobControlPreviewTests
{
    private const string PrinterId = "Printer A";
    private const int JobId = 42;
    private const string DefaultPrinterFingerprint = "Printer A|fingerprint";

    private static readonly DateTimeOffset MeasuredAt = TestSnapshots.MeasuredAt;
    private static readonly DateTimeOffset EvaluatedAt = MeasuredAt.AddSeconds(30);
    private static readonly TimeSpan MaxSnapshotAge = TimeSpan.FromMinutes(2);
    private static readonly DateTimeOffset SubmittedAt = MeasuredAt.AddMinutes(-5);

    private static PrintJobRecord Job(
        int jobId = JobId,
        bool owned = true,
        PrintJobState state = PrintJobState.Normal,
        DateTimeOffset? submittedAt = null,
        string? fingerprint = null,
        string printer = PrinterId,
        string submitter = "user-a")
    {
        var submitted = submittedAt ?? SubmittedAt;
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
        string id = PrinterId,
        IReadOnlyList<PrintJobRecord>? jobs = null,
        bool jobsComplete = true,
        int? jobCount = null,
        string? fingerprint = null)
    {
        IReadOnlyList<PrintJobRecord> actualJobs = jobs ?? [];
        return TestSnapshots.Printer(
            id,
            jobCount: jobCount ?? actualJobs.Count,
            jobs: actualJobs) with
        {
            JobsComplete = jobsComplete,
            IdentityFingerprint = fingerprint ?? $"{id}|fingerprint",
        };
    }

    private static PrinterSnapshot Snapshot(params PrinterRecord[] printers) =>
        TestSnapshots.Printers(printers: printers, scanners: []);

    private static PrinterJobControlTarget Target(PrintJobRecord job, string printerId = PrinterId) =>
        new(printerId, $"{printerId}|fingerprint", job.JobId, job.IdentityFingerprint, job.SubmittedAt);

    private static PrinterJobControlPreview Preview(
        PrinterSnapshot? snapshot,
        PrinterJobControlTarget? target,
        PrinterJobControlAction action = PrinterJobControlAction.Pause) =>
        PrinterJobControlPreview.Create(snapshot, target, action, EvaluatedAt, MaxSnapshotAge);

    private static void AssertDenied(
        PrinterJobControlPreview preview,
        PrinterJobControlReasonCode expectedReason)
    {
        Assert.Equal(PrinterJobControlPreviewStatus.Denied, preview.Status);
        Assert.Equal(expectedReason, preview.ReasonCode);
        Assert.True(preview.IsAdvisoryOnly);
        Assert.True(preview.RequiresFreshRevalidation);
        Assert.False(preview.RequiresExplicitConsent);
    }

    [Fact]
    public void Ambiguous_case_variant_printer_and_partial_global_enumeration_are_denied()
    {
        var job = Job();
        var printer = Printer(jobs: [job]);
        var variant = Printer(id: PrinterId.ToUpperInvariant(), jobs: []);
        AssertDenied(Preview(Snapshot(printer, variant), Target(job)), PrinterJobControlReasonCode.AmbiguousPrinter);
        var partial = Snapshot(printer) with { Issues = [new DeviceIssue("IssueProviderFailed", IssueSeverity.Error, null, true)] };
        AssertDenied(Preview(partial, Target(job)), PrinterJobControlReasonCode.EnumerationIncomplete);
    }

    [Fact]
    public void Simulated_or_mismatched_printer_evidence_and_unbounded_age_are_denied()
    {
        var job = Job();
        var printer = Printer(jobs: [job]);
        AssertDenied(Preview(Snapshot(printer) with { Source = "simulated" }, Target(job)), PrinterJobControlReasonCode.InvalidSnapshot);
        AssertDenied(Preview(Snapshot(printer with { MeasuredAt = MeasuredAt.AddSeconds(-1) }), Target(job)), PrinterJobControlReasonCode.ConflictingEvidence);
        AssertDenied(Preview(Snapshot(printer with { Status = DeviceStatus.Stale }), Target(job)), PrinterJobControlReasonCode.ConflictingEvidence);
        AssertDenied(PrinterJobControlPreview.Create(Snapshot(printer), Target(job), PrinterJobControlAction.Pause, EvaluatedAt, TimeSpan.FromHours(1)), PrinterJobControlReasonCode.InvalidInput);
        var limitedJob = job with { LimitationCode = "incomplete" };
        AssertDenied(Preview(Snapshot(Printer(jobs: [limitedJob])), Target(limitedJob)), PrinterJobControlReasonCode.ConflictingEvidence);
    }

    [Fact]
    public void ReadyPreview_ReturnsExactAdvisoryEvidence()
    {
        var selected = Job();
        var decoy = Job(printer: "Printer AB", state: PrintJobState.Completed);
        var snapshot = Snapshot(
            Printer("Printer AB", jobs: [decoy]),
            Printer(PrinterId, jobs: [Job(jobId: 7, state: PrintJobState.Error), selected]));

        var preview = Preview(snapshot, Target(selected));

        Assert.Equal(PrinterJobControlAction.Pause, preview.Action);
        Assert.Equal(PrinterJobControlPreviewStatus.Ready, preview.Status);
        Assert.Equal(PrinterId, preview.PrinterStableId);
        Assert.Equal(DefaultPrinterFingerprint, preview.PrinterFingerprint);
        Assert.Equal(JobId, preview.JobId);
        Assert.Equal(selected.IdentityFingerprint, preview.JobFingerprint);
        Assert.Equal(SubmittedAt, preview.SubmittedAt);
        Assert.Equal(PrintJobState.Normal, preview.CurrentState);
        Assert.Equal(EvaluatedAt, preview.EvaluatedAt);
        Assert.Equal(MeasuredAt, preview.SnapshotMeasuredAt);
        Assert.Equal(MaxSnapshotAge, preview.MaxSnapshotAge);
        Assert.Equal(TimeSpan.FromSeconds(30), preview.SnapshotAge!.Value);
        Assert.Equal(PrinterJobControlFreshness.Fresh, preview.Freshness);
        Assert.True(preview.IsOwnedByCurrentUser);
        Assert.True(preview.SpoolerRunning ?? false);
        Assert.True(preview.JobsComplete);
        Assert.Equal(PrinterJobControlReasonCode.ReadyForConfirmation, preview.ReasonCode);
        Assert.Equal("OpConfirmationRequired", preview.ReasonKey);
        Assert.Equal("ActionPrinterJobPaused", preview.ActionKey);
        Assert.Equal("ConfirmPrinterPauseJob", preview.ConfirmationPromptKey);
        Assert.True(preview.IsAdvisoryOnly);
        Assert.True(preview.RequiresFreshRevalidation);
        Assert.True(preview.RequiresExplicitConsent);
        Assert.Single(preview.Reasons);
        Assert.Equal(
            PrinterJobControlReasonCatalog.Create(PrinterJobControlReasonCode.ReadyForConfirmation),
            preview.PrimaryReason);
    }

    [Fact]
    public void ResumeReady_RequiresPausedAndUsesResumeKeys()
    {
        var job = Job(state: PrintJobState.Paused);
        var preview = Preview(Snapshot(Printer(jobs: [job])), Target(job), PrinterJobControlAction.Resume);

        Assert.Equal(PrinterJobControlAction.Resume, preview.Action);
        Assert.Equal(PrinterJobControlPreviewStatus.Ready, preview.Status);
        Assert.Equal(PrintJobState.Paused, preview.CurrentState);
        Assert.Equal(PrinterJobControlReasonCode.ReadyForConfirmation, preview.ReasonCode);
        Assert.Equal("ActionPrinterJobResumed", preview.ActionKey);
        Assert.Equal("ConfirmPrinterResumeJob", preview.ConfirmationPromptKey);
        Assert.True(preview.RequiresExplicitConsent);
    }

    [Theory]
    [InlineData(PrintJobState.Normal, PrinterJobControlPreviewStatus.Ready, PrinterJobControlReasonCode.ReadyForConfirmation)]
    [InlineData(PrintJobState.Printing, PrinterJobControlPreviewStatus.Ready, PrinterJobControlReasonCode.ReadyForConfirmation)]
    [InlineData(PrintJobState.Spooling, PrinterJobControlPreviewStatus.Ready, PrinterJobControlReasonCode.ReadyForConfirmation)]
    [InlineData(PrintJobState.Paused, PrinterJobControlPreviewStatus.NoChange, PrinterJobControlReasonCode.AlreadyPaused)]
    [InlineData(PrintJobState.Error, PrinterJobControlPreviewStatus.Denied, PrinterJobControlReasonCode.UnsupportedState)]
    [InlineData(PrintJobState.Deleting, PrinterJobControlPreviewStatus.Denied, PrinterJobControlReasonCode.UnsupportedState)]
    [InlineData(PrintJobState.Unknown, PrinterJobControlPreviewStatus.Denied, PrinterJobControlReasonCode.UnsupportedState)]
    [InlineData(PrintJobState.Completed, PrinterJobControlPreviewStatus.Denied, PrinterJobControlReasonCode.JobCompleted)]
    public void PauseStateTransitions_AllowOnlySafeActiveStates(
        PrintJobState state,
        PrinterJobControlPreviewStatus expectedStatus,
        PrinterJobControlReasonCode expectedReason)
    {
        var job = Job(state: state);
        var preview = Preview(Snapshot(Printer(jobs: [job])), Target(job));

        Assert.Equal(expectedStatus, preview.Status);
        Assert.Equal(expectedReason, preview.ReasonCode);
        Assert.Equal(state, preview.CurrentState);
    }

    [Theory]
    [InlineData(PrintJobState.Paused, PrinterJobControlPreviewStatus.Ready, PrinterJobControlReasonCode.ReadyForConfirmation)]
    [InlineData(PrintJobState.Normal, PrinterJobControlPreviewStatus.Denied, PrinterJobControlReasonCode.JobNotResumable)]
    [InlineData(PrintJobState.Printing, PrinterJobControlPreviewStatus.Denied, PrinterJobControlReasonCode.JobNotResumable)]
    [InlineData(PrintJobState.Spooling, PrinterJobControlPreviewStatus.Denied, PrinterJobControlReasonCode.JobNotResumable)]
    [InlineData(PrintJobState.Error, PrinterJobControlPreviewStatus.Denied, PrinterJobControlReasonCode.JobNotResumable)]
    [InlineData(PrintJobState.Deleting, PrinterJobControlPreviewStatus.Denied, PrinterJobControlReasonCode.JobNotResumable)]
    [InlineData(PrintJobState.Unknown, PrinterJobControlPreviewStatus.Denied, PrinterJobControlReasonCode.JobNotResumable)]
    [InlineData(PrintJobState.Completed, PrinterJobControlPreviewStatus.Denied, PrinterJobControlReasonCode.JobCompleted)]
    public void ResumeStateTransitions_AllowOnlyPausedJobs(
        PrintJobState state,
        PrinterJobControlPreviewStatus expectedStatus,
        PrinterJobControlReasonCode expectedReason)
    {
        var job = Job(state: state);
        var preview = Preview(
            Snapshot(Printer(jobs: [job])),
            Target(job),
            PrinterJobControlAction.Resume);

        Assert.Equal(expectedStatus, preview.Status);
        Assert.Equal(expectedReason, preview.ReasonCode);
        Assert.Equal(state, preview.CurrentState);
    }

    [Theory]
    [InlineData(PrinterJobControlAction.Pause)]
    [InlineData(PrinterJobControlAction.Resume)]
    public void UndefinedJobState_IsDenied(PrinterJobControlAction action)
    {
        var job = Job(state: (PrintJobState)99);
        var preview = Preview(Snapshot(Printer(jobs: [job])), Target(job), action);

        AssertDenied(preview, PrinterJobControlReasonCode.UnsupportedState);
        Assert.Equal((PrintJobState)99, preview.CurrentState);
    }

    [Fact]
    public void AlreadyPaused_PauseIsDistinctNoChangeWithoutConsent()
    {
        var job = Job(state: PrintJobState.Paused);
        var preview = Preview(Snapshot(Printer(jobs: [job])), Target(job));

        Assert.Equal(PrinterJobControlPreviewStatus.NoChange, preview.Status);
        Assert.Equal(PrinterJobControlReasonCode.AlreadyPaused, preview.ReasonCode);
        Assert.Equal("OpNoOp", preview.ReasonKey);
        Assert.True(preview.IsAdvisoryOnly);
        Assert.True(preview.RequiresFreshRevalidation);
        Assert.False(preview.RequiresExplicitConsent);
    }

    [Fact]
    public void ExactSnapshotSelection_RejectsPrinterJobAndEvidenceMismatches()
    {
        var job = Job();
        var snapshot = Snapshot(Printer(jobs: [job]));
        var valid = Target(job);

        AssertDenied(
            Preview(snapshot, valid with { PrinterStableId = "Printer" }),
            PrinterJobControlReasonCode.PrinterNotFound);
        AssertDenied(
            Preview(snapshot, valid with { PrinterFingerprint = "other-printer" }),
            PrinterJobControlReasonCode.PrinterIdentityMismatch);
        AssertDenied(
            Preview(snapshot, valid with { JobId = 43 }),
            PrinterJobControlReasonCode.JobNotFound);
        AssertDenied(
            Preview(snapshot, valid with { JobFingerprint = "other-job" }),
            PrinterJobControlReasonCode.JobIdentityMismatch);
        AssertDenied(
            Preview(snapshot, valid with { SubmittedAt = SubmittedAt.AddSeconds(1) }),
            PrinterJobControlReasonCode.SubmittedAtMismatch);
    }

    [Fact]
    public void ForeignJob_IsDeniedWithoutClaimingOwnership()
    {
        var job = Job(owned: false);
        var preview = Preview(Snapshot(Printer(jobs: [job])), Target(job));

        AssertDenied(preview, PrinterJobControlReasonCode.ForeignJob);
        Assert.Equal("ErrAccessDenied", preview.ReasonKey);
        Assert.False(preview.IsOwnedByCurrentUser);
        Assert.Equal(PrintJobState.Normal, preview.CurrentState);
    }

    [Fact]
    public void SpoolerMustBeKnownRunning()
    {
        var job = Job();
        var target = Target(job);

        var stopped = Preview(
            Snapshot(Printer(jobs: [job])) with { SpoolerRunning = false },
            target);
        var unknown = Preview(
            Snapshot(Printer(jobs: [job])) with { SpoolerRunning = null },
            target);

        AssertDenied(stopped, PrinterJobControlReasonCode.SpoolerNotRunning);
        Assert.Equal("IssuePrinterSpoolerStopped", stopped.ReasonKey);
        Assert.False(stopped.SpoolerRunning ?? true);
        AssertDenied(unknown, PrinterJobControlReasonCode.SpoolerStateUnknown);
        Assert.Equal("IssuePrinterSpoolerUnknown", unknown.ReasonKey);
        Assert.Null(unknown.SpoolerRunning);
    }

    [Fact]
    public void SnapshotAgeBoundary_IsFreshOnlyUpToConfiguredMaximum()
    {
        var job = Job();
        var snapshot = Snapshot(Printer(jobs: [job]));
        var target = Target(job);
        var atLimit = MeasuredAt.Add(MaxSnapshotAge);

        var fresh = PrinterJobControlPreview.Create(
            snapshot,
            target,
            PrinterJobControlAction.Pause,
            atLimit,
            MaxSnapshotAge);
        var stale = PrinterJobControlPreview.Create(
            snapshot,
            target,
            PrinterJobControlAction.Pause,
            atLimit.AddTicks(1),
            MaxSnapshotAge);

        Assert.Equal(PrinterJobControlPreviewStatus.Ready, fresh.Status);
        Assert.Equal(PrinterJobControlFreshness.Fresh, fresh.Freshness);
        Assert.Equal(MaxSnapshotAge, fresh.SnapshotAge!.Value);

        AssertDenied(stale, PrinterJobControlReasonCode.StaleSnapshot);
        Assert.Equal(PrinterJobControlFreshness.Stale, stale.Freshness);
        Assert.Equal("ErrStaleData", stale.ReasonKey);
        Assert.Equal(MaxSnapshotAge.Add(TimeSpan.FromTicks(1)), stale.SnapshotAge!.Value);
    }

    [Fact]
    public void FutureOrMissingSnapshotTime_FailsClosed()
    {
        var job = Job();
        var snapshot = Snapshot(Printer(jobs: [job]));
        var target = Target(job);

        var future = PrinterJobControlPreview.Create(
            snapshot,
            target,
            PrinterJobControlAction.Pause,
            MeasuredAt.AddTicks(-1),
            MaxSnapshotAge);
        var missing = PrinterJobControlPreview.Create(
            snapshot with { MeasuredAt = default },
            target,
            PrinterJobControlAction.Pause,
            EvaluatedAt,
            MaxSnapshotAge);

        AssertDenied(future, PrinterJobControlReasonCode.FutureTimestamp);
        Assert.Equal(PrinterJobControlFreshness.Future, future.Freshness);
        Assert.Equal(TimeSpan.FromTicks(-1), future.SnapshotAge!.Value);

        AssertDenied(missing, PrinterJobControlReasonCode.InvalidSnapshot);
        Assert.Equal(PrinterJobControlFreshness.Missing, missing.Freshness);
        Assert.Null(missing.SnapshotAge);
    }

    [Fact]
    public void IncompleteJobEnumeration_IsDenied()
    {
        var job = Job();
        var target = Target(job);
        var basePrinter = Printer(jobs: [job]);

        AssertDenied(
            Preview(Snapshot(Printer(jobs: [job], jobsComplete: false)), target),
            PrinterJobControlReasonCode.EnumerationIncomplete);
        AssertDenied(
            Preview(Snapshot(basePrinter with { JobCount = null }), target),
            PrinterJobControlReasonCode.EnumerationIncomplete);
        AssertDenied(
            Preview(Snapshot(basePrinter with { JobCount = 2 }), target),
            PrinterJobControlReasonCode.EnumerationIncomplete);
        AssertDenied(
            Preview(Snapshot(basePrinter with { JobCount = -1 }), target),
            PrinterJobControlReasonCode.EnumerationIncomplete);
        AssertDenied(
            Preview(Snapshot(basePrinter with { Jobs = null! }), target),
            PrinterJobControlReasonCode.EnumerationIncomplete);
    }

    [Fact]
    public void FutureSubmittedTimestamp_FailsClosed()
    {
        var job = Job(submittedAt: MeasuredAt.AddMinutes(1));
        var preview = Preview(Snapshot(Printer(jobs: [job])), Target(job));

        AssertDenied(preview, PrinterJobControlReasonCode.FutureTimestamp);
        Assert.Equal("ErrInvalidValue", preview.ReasonKey);
    }

    [Fact]
    public void DuplicateAndMalformedSnapshotEntries_FailClosed()
    {
        var job = Job();
        var target = Target(job);
        var basePrinter = Printer(jobs: [job]);

        AssertDenied(
            Preview(Snapshot(basePrinter, basePrinter), target),
            PrinterJobControlReasonCode.AmbiguousPrinter);
        AssertDenied(
            Preview(Snapshot(Printer("Printer B"), Printer("Printer B"), basePrinter), target),
            PrinterJobControlReasonCode.ConflictingEvidence);
        AssertDenied(
            Preview(Snapshot(Printer(" "), basePrinter), target),
            PrinterJobControlReasonCode.ConflictingEvidence);
        AssertDenied(
            Preview(Snapshot(basePrinter with { Identity = null! }, basePrinter), target),
            PrinterJobControlReasonCode.ConflictingEvidence);
        AssertDenied(
            Preview(Snapshot(null!, basePrinter), target),
            PrinterJobControlReasonCode.ConflictingEvidence);
        AssertDenied(
            Preview(Snapshot(basePrinter with { IdentityFingerprint = null }), target),
            PrinterJobControlReasonCode.MissingIdentityEvidence);
        AssertDenied(
            Preview(Snapshot(Printer(jobs: [job, job with { PageCount = 3 }])), target),
            PrinterJobControlReasonCode.AmbiguousJob);
        AssertDenied(
            Preview(Snapshot(Printer(jobs: [job, Job(jobId: 77), Job(jobId: 77)])), target),
            PrinterJobControlReasonCode.AmbiguousJob);
        AssertDenied(
            Preview(Snapshot(Printer(jobs: [job, Job(jobId: 0)])), target),
            PrinterJobControlReasonCode.InvalidInput);
        AssertDenied(
            Preview(Snapshot(Printer(jobs: [job, Job(jobId: 77) with { IdentityFingerprint = null }])), target),
            PrinterJobControlReasonCode.MissingIdentityEvidence);
        AssertDenied(
            Preview(Snapshot(Printer(jobs: [job, Job(jobId: 78) with { SubmittedAt = null }])), target),
            PrinterJobControlReasonCode.MissingIdentityEvidence);
        AssertDenied(
            Preview(Snapshot(Printer(jobs: [job, null!])), target),
            PrinterJobControlReasonCode.ConflictingEvidence);
    }

    [Fact]
    public void BoundedLists_OverLimitAreDenied()
    {
        var printerZeroJob = Job(printer: "Printer 0");
        var tooManyPrinters = Enumerable.Range(0, PrinterJobControlPreview.MaxPrinters + 1)
            .Select(index => Printer(
                $"Printer {index}",
                jobs: index == 0 ? new[] { printerZeroJob } : null))
            .ToArray();
        var tooManyJobs = Enumerable.Range(1, PrinterJobControlPreview.MaxJobsPerPrinter + 1)
            .Select(jobId => Job(jobId: jobId))
            .ToArray();

        AssertDenied(
            Preview(Snapshot(tooManyPrinters), Target(printerZeroJob, "Printer 0")),
            PrinterJobControlReasonCode.ListLimitExceeded);
        AssertDenied(
            Preview(Snapshot(Printer(jobs: tooManyJobs)), Target(tooManyJobs[0])),
            PrinterJobControlReasonCode.ListLimitExceeded);
    }

    [Fact]
    public void MissingTargetIdentityEvidence_FailsClosed()
    {
        var job = Job();
        var snapshot = Snapshot(Printer(jobs: [job]));
        var valid = Target(job);

        AssertDenied(
            Preview(snapshot, valid with { PrinterStableId = null }),
            PrinterJobControlReasonCode.MissingIdentityEvidence);
        AssertDenied(
            Preview(snapshot, valid with { PrinterStableId = " " }),
            PrinterJobControlReasonCode.MissingIdentityEvidence);
        AssertDenied(
            Preview(snapshot, valid with { PrinterFingerprint = null }),
            PrinterJobControlReasonCode.MissingIdentityEvidence);
        AssertDenied(
            Preview(snapshot, valid with { JobFingerprint = " " }),
            PrinterJobControlReasonCode.MissingIdentityEvidence);
        AssertDenied(
            Preview(snapshot, valid with { SubmittedAt = null }),
            PrinterJobControlReasonCode.MissingIdentityEvidence);
        AssertDenied(
            Preview(snapshot, valid with { SubmittedAt = default(DateTimeOffset) }),
            PrinterJobControlReasonCode.MissingIdentityEvidence);
        AssertDenied(
            Preview(snapshot, valid with { JobId = 0 }),
            PrinterJobControlReasonCode.InvalidInput);
        AssertDenied(
            Preview(snapshot, valid with { JobId = -1 }),
            PrinterJobControlReasonCode.InvalidInput);
        AssertDenied(
            Preview(Snapshot(Printer(jobs: [job with { IdentityFingerprint = null }])), valid),
            PrinterJobControlReasonCode.MissingIdentityEvidence);
        AssertDenied(
            Preview(Snapshot(Printer(jobs: [job with { SubmittedAt = null }])), valid),
            PrinterJobControlReasonCode.MissingIdentityEvidence);
    }

    [Fact]
    public void MalformedInput_IsDeniedWithStructuredReasons()
    {
        var job = Job();
        var snapshot = Snapshot(Printer(jobs: [job]));
        var target = Target(job);

        AssertDenied(Preview(null, target), PrinterJobControlReasonCode.InvalidSnapshot);
        AssertDenied(Preview(snapshot, null), PrinterJobControlReasonCode.InvalidInput);
        AssertDenied(
            Preview(snapshot with { Printers = null! }, target),
            PrinterJobControlReasonCode.InvalidSnapshot);

        var invalidAction = Preview(
            snapshot,
            target,
            (PrinterJobControlAction)99);
        AssertDenied(invalidAction, PrinterJobControlReasonCode.InvalidInput);
        Assert.Equal("ErrUnsupportedAction", invalidAction.ActionKey);
        Assert.Equal("ErrUnsupportedAction", invalidAction.ConfirmationPromptKey);

        var defaultEvaluatedAt = PrinterJobControlPreview.Create(
            snapshot,
            target,
            PrinterJobControlAction.Pause,
            default,
            MaxSnapshotAge);
        AssertDenied(defaultEvaluatedAt, PrinterJobControlReasonCode.InvalidInput);
        Assert.Equal(PrinterJobControlFreshness.Missing, defaultEvaluatedAt.Freshness);

        var zeroAge = PrinterJobControlPreview.Create(
            snapshot,
            target,
            PrinterJobControlAction.Pause,
            EvaluatedAt,
            TimeSpan.Zero);
        AssertDenied(zeroAge, PrinterJobControlReasonCode.InvalidInput);
        Assert.Equal(PrinterJobControlFreshness.Missing, zeroAge.Freshness);

        var negativeAge = PrinterJobControlPreview.Create(
            snapshot,
            target,
            PrinterJobControlAction.Pause,
            EvaluatedAt,
            TimeSpan.FromSeconds(-1));
        AssertDenied(negativeAge, PrinterJobControlReasonCode.InvalidInput);
        Assert.Equal(PrinterJobControlFreshness.Missing, negativeAge.Freshness);
    }

    [Fact]
    public void ReasonAndActionCatalogs_UseExistingLocalizedKeys()
    {
        foreach (var code in Enum.GetValues<PrinterJobControlReasonCode>())
        {
            var key = PrinterJobControlReasonCatalog.LocalizationKey(code);
            Assert.False(string.IsNullOrWhiteSpace(key));
            Assert.True(DeviceCenterLocalization.HasKey(key), $"{code} => {key}");
            Assert.Equal(key, PrinterJobControlReasonCatalog.Create(code).LocalizationKey);
        }

        Assert.Equal(
            "ErrInvalidValue",
            PrinterJobControlReasonCatalog.LocalizationKey((PrinterJobControlReasonCode)999));

        foreach (var key in new[]
        {
            "ActionPrinterJobPaused",
            "ActionPrinterJobResumed",
            "ConfirmPrinterPauseJob",
            "ConfirmPrinterResumeJob",
        })
        {
            Assert.True(DeviceCenterLocalization.HasKey(key), key);
        }
    }

    [Fact]
    public void Reasons_AreReadOnlyAndBounded()
    {
        var job = Job();
        var preview = Preview(Snapshot(Printer(jobs: [job])), Target(job));
        var reasons = Assert.IsAssignableFrom<IList<PrinterJobControlReason>>(preview.Reasons);

        Assert.True(reasons.IsReadOnly);
        Assert.InRange(
            preview.Reasons.Count,
            1,
            PrinterJobControlPreview.MaxReasons);
        Assert.Throws<NotSupportedException>(() =>
            reasons.Add(PrinterJobControlReasonCatalog.Create(PrinterJobControlReasonCode.InvalidInput)));
    }

    [Fact]
    public void PreviewSurface_DoesNotExposeSubmitterOrDocumentData()
    {
        var propertyNames = new[]
            {
                typeof(PrinterJobControlTarget),
                typeof(PrinterJobControlPreview),
                typeof(PrinterJobControlReason),
            }
            .SelectMany(type => type.GetProperties())
            .Select(property => property.Name)
            .ToArray();

        Assert.All(propertyNames, name =>
        {
            Assert.DoesNotContain("Submitter", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Document", name, StringComparison.OrdinalIgnoreCase);
        });
    }
}
