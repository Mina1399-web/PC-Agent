namespace HostAgent.DeviceControlCenter.Models;

public enum PrinterJobControlAction
{
    Pause,
    Resume,
}

public enum PrinterJobControlPreviewStatus
{
    Ready,
    NoChange,
    Denied,
}

public enum PrinterJobControlFreshness
{
    Fresh,
    Stale,
    Future,
    Missing,
}

public enum PrinterJobControlReasonCode
{
    ReadyForConfirmation,
    AlreadyPaused,
    InvalidInput,
    InvalidSnapshot,
    MissingIdentityEvidence,
    StaleSnapshot,
    FutureTimestamp,
    SpoolerNotRunning,
    SpoolerStateUnknown,
    EnumerationIncomplete,
    ListLimitExceeded,
    PrinterNotFound,
    AmbiguousPrinter,
    PrinterIdentityMismatch,
    JobNotFound,
    AmbiguousJob,
    JobIdentityMismatch,
    SubmittedAtMismatch,
    ConflictingEvidence,
    ForeignJob,
    JobCompleted,
    UnsupportedState,
    JobNotResumable,
}

public sealed record PrinterJobControlReason(
    PrinterJobControlReasonCode Code,
    string LocalizationKey);

public static class PrinterJobControlReasonCatalog
{
    public static string LocalizationKey(PrinterJobControlReasonCode code) => code switch
    {
        PrinterJobControlReasonCode.ReadyForConfirmation => "OpConfirmationRequired",
        PrinterJobControlReasonCode.AlreadyPaused => "OpNoOp",
        PrinterJobControlReasonCode.InvalidInput => "ErrInvalidValue",
        PrinterJobControlReasonCode.InvalidSnapshot => "ErrInvalidValue",
        PrinterJobControlReasonCode.MissingIdentityEvidence => "ErrIdentityIncomplete",
        PrinterJobControlReasonCode.StaleSnapshot => "ErrStaleData",
        PrinterJobControlReasonCode.FutureTimestamp => "ErrInvalidValue",
        PrinterJobControlReasonCode.SpoolerNotRunning => "IssuePrinterSpoolerStopped",
        PrinterJobControlReasonCode.SpoolerStateUnknown => "IssuePrinterSpoolerUnknown",
        PrinterJobControlReasonCode.EnumerationIncomplete => "ErrEnumerationIncomplete",
        PrinterJobControlReasonCode.ListLimitExceeded => "ErrEnumerationIncomplete",
        PrinterJobControlReasonCode.PrinterNotFound => "ErrIdentityMismatch",
        PrinterJobControlReasonCode.AmbiguousPrinter => "ErrAmbiguousIdentity",
        PrinterJobControlReasonCode.PrinterIdentityMismatch => "ErrIdentityMismatch",
        PrinterJobControlReasonCode.JobNotFound => "ErrIdentityMismatch",
        PrinterJobControlReasonCode.AmbiguousJob => "ErrAmbiguousIdentity",
        PrinterJobControlReasonCode.JobIdentityMismatch => "ErrIdentityMismatch",
        PrinterJobControlReasonCode.SubmittedAtMismatch => "ErrIdentityMismatch",
        PrinterJobControlReasonCode.ConflictingEvidence => "ErrIdentityMismatch",
        PrinterJobControlReasonCode.ForeignJob => "ErrAccessDenied",
        PrinterJobControlReasonCode.JobCompleted => "ErrJobAlreadyCompleted",
        PrinterJobControlReasonCode.UnsupportedState => "ErrUnsupportedAction",
        PrinterJobControlReasonCode.JobNotResumable => "ErrJobNotResumable",
        _ => "ErrInvalidValue",
    };

    public static PrinterJobControlReason Create(PrinterJobControlReasonCode code) =>
        new(code, LocalizationKey(code));
}

public sealed record PrinterJobControlTarget(
    string? PrinterStableId = null,
    string? PrinterFingerprint = null,
    int JobId = 0,
    string? JobFingerprint = null,
    DateTimeOffset? SubmittedAt = null);

public sealed record PrinterJobControlPreview
{
    public const int MaxPrinters = 256;
    public const int MaxJobsPerPrinter = 256;
    public const int MaxReasons = 8;
    public static readonly TimeSpan MaximumSnapshotAge = TimeSpan.FromMinutes(2);

    public required PrinterJobControlAction Action { get; init; }

    public required PrinterJobControlPreviewStatus Status { get; init; }

    public required string? PrinterStableId { get; init; }

    public required string? PrinterFingerprint { get; init; }

    public required int JobId { get; init; }

    public required string? JobFingerprint { get; init; }

    public required DateTimeOffset? SubmittedAt { get; init; }

    public required PrintJobState CurrentState { get; init; }

    public required DateTimeOffset EvaluatedAt { get; init; }

    public required DateTimeOffset SnapshotMeasuredAt { get; init; }

    public required TimeSpan MaxSnapshotAge { get; init; }

    public required TimeSpan? SnapshotAge { get; init; }

    public required PrinterJobControlFreshness Freshness { get; init; }

    public required bool IsOwnedByCurrentUser { get; init; }

    public required bool? SpoolerRunning { get; init; }

    public required bool JobsComplete { get; init; }

    public required IReadOnlyList<PrinterJobControlReason> Reasons { get; init; }

    public PrinterJobControlReason? PrimaryReason =>
        Reasons is { Count: > 0 } ? Reasons[0] : null;

    public PrinterJobControlReasonCode? ReasonCode => PrimaryReason?.Code;

    public string? ReasonKey => PrimaryReason?.LocalizationKey;

    public string ActionKey => Action switch
    {
        PrinterJobControlAction.Pause => "ActionPrinterJobPaused",
        PrinterJobControlAction.Resume => "ActionPrinterJobResumed",
        _ => "ErrUnsupportedAction",
    };

    public string ConfirmationPromptKey => Action switch
    {
        PrinterJobControlAction.Pause => "ConfirmPrinterPauseJob",
        PrinterJobControlAction.Resume => "ConfirmPrinterResumeJob",
        _ => "ErrUnsupportedAction",
    };

    public bool IsAdvisoryOnly => true;

    public bool RequiresFreshRevalidation => true;

    public bool RequiresExplicitConsent => Status == PrinterJobControlPreviewStatus.Ready;

    public static PrinterJobControlPreview Create(
        PrinterSnapshot? snapshot,
        PrinterJobControlTarget? target,
        PrinterJobControlAction action,
        DateTimeOffset evaluatedAt,
        TimeSpan maxSnapshotAge) =>
        CreateCore(snapshot,target,action,evaluatedAt,maxSnapshotAge,requireOwner:true);

    // Non-authoritative candidate only. Do not equate submitter string with
    // ownership or authorization. The separate current-user native job-handle
    // proof must pass before any permission-bound confirmation is issued.
    internal static PrinterJobControlPreview CreateForWindowsPermissionCandidate(
        PrinterSnapshot? snapshot,PrinterJobControlTarget? target,PrinterJobControlAction action,
        DateTimeOffset evaluatedAt,TimeSpan maxSnapshotAge) =>
        CreateCore(snapshot,target,action,evaluatedAt,maxSnapshotAge,requireOwner:false);

    private static PrinterJobControlPreview CreateCore(
        PrinterSnapshot? snapshot,PrinterJobControlTarget? target,PrinterJobControlAction action,
        DateTimeOffset evaluatedAt,TimeSpan maxSnapshotAge,bool requireOwner)
    {
        var reasons = new List<PrinterJobControlReasonCode>(MaxReasons);

        void AddReason(PrinterJobControlReasonCode code)
        {
            if (reasons.Count >= MaxReasons || reasons.Contains(code))
            {
                return;
            }

            reasons.Add(code);
        }

        var printerStableId = target?.PrinterStableId;
        var printerFingerprint = target?.PrinterFingerprint;
        var jobId = target?.JobId ?? 0;
        var jobFingerprint = target?.JobFingerprint;
        var submittedAt = target?.SubmittedAt;
        var currentState = PrintJobState.Unknown;
        var isOwnedByCurrentUser = false;
        var spoolerRunning = snapshot?.SpoolerRunning;
        var jobsComplete = false;
        var snapshotMeasuredAt = snapshot?.MeasuredAt ?? default;
        TimeSpan? snapshotAge = null;
        var freshness = PrinterJobControlFreshness.Missing;

        if (!Enum.IsDefined(action))
        {
            AddReason(PrinterJobControlReasonCode.InvalidInput);
        }

        if (target is null)
        {
            AddReason(PrinterJobControlReasonCode.InvalidInput);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(printerStableId))
            {
                AddReason(PrinterJobControlReasonCode.MissingIdentityEvidence);
            }

            if (string.IsNullOrWhiteSpace(printerFingerprint))
            {
                AddReason(PrinterJobControlReasonCode.MissingIdentityEvidence);
            }

            if (jobId <= 0)
            {
                AddReason(PrinterJobControlReasonCode.InvalidInput);
            }

            if (string.IsNullOrWhiteSpace(jobFingerprint))
            {
                AddReason(PrinterJobControlReasonCode.MissingIdentityEvidence);
            }

            if (submittedAt is null || submittedAt.Value == default)
            {
                AddReason(PrinterJobControlReasonCode.MissingIdentityEvidence);
            }
        }

        if (evaluatedAt == default)
        {
            AddReason(PrinterJobControlReasonCode.InvalidInput);
        }

        if (maxSnapshotAge <= TimeSpan.Zero || maxSnapshotAge > MaximumSnapshotAge)
        {
            AddReason(PrinterJobControlReasonCode.InvalidInput);
        }

        if (snapshot is null)
        {
            AddReason(PrinterJobControlReasonCode.InvalidSnapshot);
        }
        else
        {
            if (snapshotMeasuredAt == default)
            {
                AddReason(PrinterJobControlReasonCode.InvalidSnapshot);
            }
            else if (evaluatedAt != default)
            {
                snapshotAge = evaluatedAt - snapshotMeasuredAt;
                if (snapshotAge.Value < TimeSpan.Zero)
                {
                    freshness = PrinterJobControlFreshness.Future;
                    AddReason(PrinterJobControlReasonCode.FutureTimestamp);
                }
                else if (maxSnapshotAge > TimeSpan.Zero)
                {
                    if (snapshotAge.Value > maxSnapshotAge)
                    {
                        freshness = PrinterJobControlFreshness.Stale;
                        AddReason(PrinterJobControlReasonCode.StaleSnapshot);
                    }
                    else
                    {
                        freshness = PrinterJobControlFreshness.Fresh;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(snapshot.Source) || string.Equals(snapshot.Source, "simulated", StringComparison.OrdinalIgnoreCase))
                AddReason(PrinterJobControlReasonCode.InvalidSnapshot);
            if (snapshot.Issues is null || snapshot.Issues.Any(issue => issue is null || issue.IsBlocking || issue.Severity == IssueSeverity.Error))
                AddReason(PrinterJobControlReasonCode.EnumerationIncomplete);

            if (snapshot.SpoolerRunning is null)
            {
                AddReason(PrinterJobControlReasonCode.SpoolerStateUnknown);
            }
            else if (snapshot.SpoolerRunning == false)
            {
                AddReason(PrinterJobControlReasonCode.SpoolerNotRunning);
            }

            if (snapshot.Printers is null)
            {
                AddReason(PrinterJobControlReasonCode.InvalidSnapshot);
            }
            else if (snapshot.Printers.Count > MaxPrinters)
            {
                AddReason(PrinterJobControlReasonCode.ListLimitExceeded);
            }
            else
            {
                var selectedPrinter = FindPrinter(snapshot.Printers, printerStableId, AddReason);
                if (selectedPrinter is not null)
                {
                    jobsComplete = selectedPrinter.JobsComplete;
                    if (selectedPrinter.Identity.Kind != "printer" || string.IsNullOrWhiteSpace(selectedPrinter.Source) ||
                        string.Equals(selectedPrinter.Source, "simulated", StringComparison.OrdinalIgnoreCase) ||
                        selectedPrinter.Status is not (DeviceStatus.Available or DeviceStatus.Partial) ||
                        selectedPrinter.MeasuredAt != snapshotMeasuredAt ||
                        selectedPrinter.Issues is null || selectedPrinter.Issues.Any(issue => issue is null || issue.IsBlocking || issue.Severity == IssueSeverity.Error))
                        AddReason(PrinterJobControlReasonCode.ConflictingEvidence);

                    if (string.IsNullOrWhiteSpace(selectedPrinter.IdentityFingerprint))
                    {
                        AddReason(PrinterJobControlReasonCode.MissingIdentityEvidence);
                    }
                    else if (!string.IsNullOrWhiteSpace(printerFingerprint) &&
                             !string.Equals(selectedPrinter.IdentityFingerprint, printerFingerprint, StringComparison.Ordinal))
                    {
                        AddReason(PrinterJobControlReasonCode.PrinterIdentityMismatch);
                    }

                    if (!selectedPrinter.JobsComplete)
                    {
                        AddReason(PrinterJobControlReasonCode.EnumerationIncomplete);
                    }

                    if (selectedPrinter.Jobs is null)
                    {
                        AddReason(PrinterJobControlReasonCode.EnumerationIncomplete);
                    }
                    else if (selectedPrinter.Jobs.Count > MaxJobsPerPrinter)
                    {
                        AddReason(PrinterJobControlReasonCode.ListLimitExceeded);
                    }
                    else
                    {
                        if (selectedPrinter.JobCount is null ||
                            selectedPrinter.JobCount.Value < 0 ||
                            selectedPrinter.JobCount.Value != selectedPrinter.Jobs.Count)
                        {
                            AddReason(PrinterJobControlReasonCode.EnumerationIncomplete);
                        }

                        ValidateJobs(selectedPrinter.Jobs, snapshotMeasuredAt, AddReason);

                        if (jobId > 0)
                        {
                            var selectedJob = FindJob(selectedPrinter.Jobs, jobId, AddReason);
                            if (selectedJob is not null)
                            {
                                currentState = selectedJob.State;
                                isOwnedByCurrentUser = selectedJob.IsOwnedByCurrentUser;

                                if (string.IsNullOrWhiteSpace(selectedJob.IdentityFingerprint))
                                {
                                    AddReason(PrinterJobControlReasonCode.MissingIdentityEvidence);
                                }
                                else if (!string.IsNullOrWhiteSpace(jobFingerprint) &&
                                         !string.Equals(selectedJob.IdentityFingerprint, jobFingerprint, StringComparison.Ordinal))
                                {
                                    AddReason(PrinterJobControlReasonCode.JobIdentityMismatch);
                                }

                                if (selectedJob.SubmittedAt is null || selectedJob.SubmittedAt.Value == default)
                                {
                                    AddReason(PrinterJobControlReasonCode.MissingIdentityEvidence);
                                }
                                else if (submittedAt is not null &&
                                         submittedAt.Value != default &&
                                         !selectedJob.SubmittedAt.Value.Equals(submittedAt.Value))
                                {
                                    AddReason(PrinterJobControlReasonCode.SubmittedAtMismatch);
                                }

                                if (submittedAt is not null &&
                                    submittedAt.Value != default &&
                                    ((snapshotMeasuredAt != default && submittedAt.Value > snapshotMeasuredAt) ||
                                     (evaluatedAt != default && submittedAt.Value > evaluatedAt)))
                                {
                                    AddReason(PrinterJobControlReasonCode.FutureTimestamp);
                                }

                                if (!string.IsNullOrWhiteSpace(selectedJob.LimitationCode))
                                    AddReason(PrinterJobControlReasonCode.ConflictingEvidence);

                                if (requireOwner && !selectedJob.IsOwnedByCurrentUser)
                                {
                                    AddReason(PrinterJobControlReasonCode.ForeignJob);
                                }

                                EvaluateState(action, selectedJob.State, AddReason);
                            }
                        }
                    }
                }
            }
        }

        var hasBlockingReason = reasons.Any(reason => reason != PrinterJobControlReasonCode.AlreadyPaused);
        PrinterJobControlPreviewStatus status;
        if (hasBlockingReason)
        {
            status = PrinterJobControlPreviewStatus.Denied;
        }
        else if (reasons.Contains(PrinterJobControlReasonCode.AlreadyPaused))
        {
            status = PrinterJobControlPreviewStatus.NoChange;
        }
        else
        {
            AddReason(PrinterJobControlReasonCode.ReadyForConfirmation);
            status = PrinterJobControlPreviewStatus.Ready;
        }

        var structuredReasons = Array.AsReadOnly(
            reasons.Select(PrinterJobControlReasonCatalog.Create).ToArray());

        return new PrinterJobControlPreview
        {
            Action = action,
            Status = status,
            PrinterStableId = printerStableId,
            PrinterFingerprint = printerFingerprint,
            JobId = jobId,
            JobFingerprint = jobFingerprint,
            SubmittedAt = submittedAt,
            CurrentState = currentState,
            EvaluatedAt = evaluatedAt,
            SnapshotMeasuredAt = snapshotMeasuredAt,
            MaxSnapshotAge = maxSnapshotAge,
            SnapshotAge = snapshotAge,
            Freshness = freshness,
            IsOwnedByCurrentUser = isOwnedByCurrentUser,
            SpoolerRunning = spoolerRunning,
            JobsComplete = jobsComplete,
            Reasons = structuredReasons,
        };
    }

    public static PrinterJobControlPreview Create(
        PrinterSnapshot? snapshot,
        string? printerStableId,
        string? printerFingerprint,
        int jobId,
        string? jobFingerprint,
        DateTimeOffset? submittedAt,
        PrinterJobControlAction action,
        DateTimeOffset evaluatedAt,
        TimeSpan maxSnapshotAge) =>
        Create(
            snapshot,
            new PrinterJobControlTarget(printerStableId, printerFingerprint, jobId, jobFingerprint, submittedAt),
            action,
            evaluatedAt,
            maxSnapshotAge);

    private static PrinterRecord? FindPrinter(
        IReadOnlyList<PrinterRecord> printers,
        string? printerStableId,
        Action<PrinterJobControlReasonCode> addReason)
    {
        if (string.IsNullOrWhiteSpace(printerStableId))
        {
            return null;
        }

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matches = new List<PrinterRecord>(1);
        foreach (var printer in printers)
        {
            if (printer is null || printer.Identity is null)
            {
                addReason(PrinterJobControlReasonCode.ConflictingEvidence);
                continue;
            }

            var stableId = printer.Identity.StableId;
            if (string.IsNullOrWhiteSpace(stableId))
            {
                addReason(PrinterJobControlReasonCode.ConflictingEvidence);
                continue;
            }

            if (!seenIds.Add(stableId))
            {
                addReason(string.Equals(stableId, printerStableId, StringComparison.OrdinalIgnoreCase)
                    ? PrinterJobControlReasonCode.AmbiguousPrinter
                    : PrinterJobControlReasonCode.ConflictingEvidence);
            }

            if (string.Equals(stableId, printerStableId, StringComparison.Ordinal))
            {
                matches.Add(printer);
            }
        }

        if (matches.Count == 0)
        {
            addReason(PrinterJobControlReasonCode.PrinterNotFound);
            return null;
        }

        if (matches.Count > 1)
        {
            addReason(PrinterJobControlReasonCode.AmbiguousPrinter);
            return null;
        }

        return matches[0];
    }

    private static void ValidateJobs(
        IReadOnlyList<PrintJobRecord> jobs,
        DateTimeOffset snapshotMeasuredAt,
        Action<PrinterJobControlReasonCode> addReason)
    {
        var seenJobIds = new HashSet<int>();
        foreach (var job in jobs)
        {
            if (job is null)
            {
                addReason(PrinterJobControlReasonCode.ConflictingEvidence);
                continue;
            }

            if (job.JobId <= 0)
            {
                addReason(PrinterJobControlReasonCode.InvalidInput);
            }
            else if (!seenJobIds.Add(job.JobId))
            {
                addReason(PrinterJobControlReasonCode.AmbiguousJob);
            }

            if (string.IsNullOrWhiteSpace(job.IdentityFingerprint))
            {
                addReason(PrinterJobControlReasonCode.MissingIdentityEvidence);
            }

            if (job.SubmittedAt is null || job.SubmittedAt.Value == default)
            {
                addReason(PrinterJobControlReasonCode.MissingIdentityEvidence);
            }
            else if (snapshotMeasuredAt != default && job.SubmittedAt.Value > snapshotMeasuredAt)
            {
                addReason(PrinterJobControlReasonCode.FutureTimestamp);
            }
        }
    }

    private static PrintJobRecord? FindJob(
        IReadOnlyList<PrintJobRecord> jobs,
        int jobId,
        Action<PrinterJobControlReasonCode> addReason)
    {
        var matches = new List<PrintJobRecord>(1);
        foreach (var job in jobs)
        {
            if (job is not null && job.JobId == jobId)
            {
                matches.Add(job);
            }
        }

        if (matches.Count == 0)
        {
            addReason(PrinterJobControlReasonCode.JobNotFound);
            return null;
        }

        if (matches.Count > 1)
        {
            addReason(PrinterJobControlReasonCode.AmbiguousJob);
            return null;
        }

        return matches[0];
    }

    private static void EvaluateState(
        PrinterJobControlAction action,
        PrintJobState state,
        Action<PrinterJobControlReasonCode> addReason)
    {
        if (!Enum.IsDefined(state))
        {
            addReason(PrinterJobControlReasonCode.UnsupportedState);
            return;
        }

        if (state == PrintJobState.Completed)
        {
            addReason(PrinterJobControlReasonCode.JobCompleted);
            return;
        }

        switch (action)
        {
            case PrinterJobControlAction.Pause:
                if (state == PrintJobState.Paused)
                {
                    addReason(PrinterJobControlReasonCode.AlreadyPaused);
                }
                else if (state is not (PrintJobState.Normal or PrintJobState.Printing or PrintJobState.Spooling))
                {
                    addReason(PrinterJobControlReasonCode.UnsupportedState);
                }

                break;

            case PrinterJobControlAction.Resume:
                if (state != PrintJobState.Paused)
                {
                    addReason(PrinterJobControlReasonCode.JobNotResumable);
                }

                break;

            default:
                addReason(PrinterJobControlReasonCode.InvalidInput);
                break;
        }
    }
}
