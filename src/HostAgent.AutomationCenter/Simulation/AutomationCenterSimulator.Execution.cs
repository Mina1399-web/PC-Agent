namespace HostAgent.AutomationCenter;

public sealed partial class AutomationCenterSimulator
{
    public async Task<SimulationReceipt> ExecuteAsync(
        SimulationPreview preview,
        EvidenceSnapshot? currentSnapshot,
        RuleConfigurationSet? currentConfigurations,
        bool userConfirmed,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var nowUtc = _clock.UtcNow;
        DateTimeOffset? confirmedAtUtc = userConfirmed ? nowUtc : null;

        if (!preview.IsValid(out var previewError))
        {
            return Reject(preview, currentSnapshot, currentConfigurations, nowUtc, userConfirmed, confirmedAtUtc, SimulationReceiptOutcome.InvalidInput, previewError, AutomationTextKeys.NextStepRecreatePreview, requiresHumanEscalation: false);
        }

        if (currentSnapshot is null || currentConfigurations is null)
        {
            return Reject(preview, null, currentConfigurations, nowUtc, userConfirmed, confirmedAtUtc, SimulationReceiptOutcome.InvalidInput, AutomationTextKeys.ValidationInvalidInput, AutomationTextKeys.NextStepRecreatePreview, requiresHumanEscalation: false);
        }

        if (currentSnapshot.Target is null || !currentSnapshot.Target.IsValid(out _) ||
            currentSnapshot.Target != preview.Target)
        {
            return Reject(preview, currentSnapshot, currentConfigurations, nowUtc, userConfirmed, confirmedAtUtc, SimulationReceiptOutcome.PreviewMismatch, AutomationTextKeys.PreviewMismatchReason(PreviewMismatchReason.TargetMismatch), AutomationTextKeys.NextStepRecreatePreview, requiresHumanEscalation: false);
        }

        if (!userConfirmed)
        {
            return Reject(preview, currentSnapshot, currentConfigurations, nowUtc, userConfirmed: false, confirmedAtUtc: null, SimulationReceiptOutcome.NotConfirmed, AutomationTextKeys.BlockReason(BlockReason.NotConfirmed), AutomationTextKeys.NextStepConfirmExplicitly, requiresHumanEscalation: false);
        }

        if (nowUtc >= preview.ExpiresAtUtc)
        {
            return Reject(preview, currentSnapshot, currentConfigurations, nowUtc, userConfirmed: true, confirmedAtUtc, SimulationReceiptOutcome.PreviewExpired, AutomationTextKeys.BlockReason(BlockReason.PreviewExpired), AutomationTextKeys.NextStepRecreatePreview, requiresHumanEscalation: false);
        }

        if (KillSwitchActive)
        {
            return Reject(preview, currentSnapshot, currentConfigurations, nowUtc, userConfirmed: true, confirmedAtUtc, SimulationReceiptOutcome.KillSwitchActive, AutomationTextKeys.BlockReason(BlockReason.KillSwitchActive), AutomationTextKeys.NextStepDisableKillSwitch, requiresHumanEscalation: false);
        }

        var report = Evaluate(currentSnapshot, currentConfigurations);
        if (!report.InputValid)
        {
            return Reject(preview, currentSnapshot, currentConfigurations, nowUtc, userConfirmed: true, confirmedAtUtc, SimulationReceiptOutcome.InvalidInput, report.InputErrorKey ?? AutomationTextKeys.ValidationInvalidInput, AutomationTextKeys.NextStepFixEvidence, requiresHumanEscalation: false);
        }

        if (!RuleCatalog.TryGet(preview.RuleId, out var definition) || !definition.ExecutableSimulation)
        {
            return Reject(preview, currentSnapshot, currentConfigurations, nowUtc, userConfirmed: true, confirmedAtUtc, SimulationReceiptOutcome.PreviewMismatch, AutomationTextKeys.PreviewMismatchReason(PreviewMismatchReason.RuleChanged), AutomationTextKeys.NextStepRecreatePreview, requiresHumanEscalation: false);
        }

        var candidate = report.Find(preview.RuleId);
        if (candidate is null)
        {
            return Reject(preview, currentSnapshot, currentConfigurations, nowUtc, userConfirmed: true, confirmedAtUtc, SimulationReceiptOutcome.PreviewMismatch, AutomationTextKeys.PreviewMismatchReason(PreviewMismatchReason.RuleChanged), AutomationTextKeys.NextStepRecreatePreview, requiresHumanEscalation: false);
        }

        var bindingMismatch = ValidatePreviewBinding(
            preview,
            currentSnapshot,
            currentConfigurations,
            candidate,
            definition,
            nowUtc,
            out var authoritativeParameters);
        if (bindingMismatch is not null)
        {
            return Reject(preview, currentSnapshot, currentConfigurations, nowUtc, userConfirmed: true, confirmedAtUtc, SimulationReceiptOutcome.PreviewMismatch, AutomationTextKeys.PreviewMismatchReason(bindingMismatch.Value), AutomationTextKeys.NextStepRecreatePreview, requiresHumanEscalation: false);
        }

        if (authoritativeParameters is null)
        {
            return Reject(preview, currentSnapshot, currentConfigurations, nowUtc, userConfirmed: true, confirmedAtUtc, SimulationReceiptOutcome.InvalidInput, AutomationTextKeys.ValidationInvalidParameters, AutomationTextKeys.NextStepRecreatePreview, requiresHumanEscalation: false);
        }

        if (!_issuedPreviews.TryGet(preview.PreviewId, out var issuedPreview) || issuedPreview is null)
        {
            return Reject(preview, currentSnapshot, currentConfigurations, nowUtc, userConfirmed: true, confirmedAtUtc, SimulationReceiptOutcome.PreviewUnavailable, AutomationTextKeys.PreviewNotIssued, AutomationTextKeys.NextStepRecreatePreview, requiresHumanEscalation: false);
        }

        if (!issuedPreview.Equals(preview))
        {
            var issuedMismatch = DetermineIssuedPreviewMismatch(issuedPreview, preview);
            return Reject(preview, currentSnapshot, currentConfigurations, nowUtc, userConfirmed: true, confirmedAtUtc, SimulationReceiptOutcome.PreviewMismatch, AutomationTextKeys.PreviewMismatchReason(issuedMismatch), AutomationTextKeys.NextStepRecreatePreview, requiresHumanEscalation: false);
        }

        if (candidate.Status != CandidateStatus.Actionable || !candidate.CanExecuteSimulation)
        {
            var mapped = MapNonActionable(candidate);
            return Reject(preview, currentSnapshot, currentConfigurations, nowUtc, userConfirmed: true, confirmedAtUtc, mapped.Outcome, mapped.ReasonKey, mapped.NextStepKey, requiresHumanEscalation: mapped.Outcome == SimulationReceiptOutcome.HumanEscalationRequired);
        }

        var configuration = currentConfigurations.Get(preview.RuleId);
        var authoritativeDescriptor = definition.ToActionDescriptor();
        var operationStartUtc = _clock.UtcNow;
        SimulatedActionRequest? request = null;
        Task<SimulatedActionResult>? executionTask = null;
        var dispatched = false;
        lock (_executionGate)
        {
            operationStartUtc = _clock.UtcNow;
            if (operationStartUtc >= preview.ExpiresAtUtc)
            {
                return Reject(preview, currentSnapshot, currentConfigurations, operationStartUtc, userConfirmed: true, confirmedAtUtc, SimulationReceiptOutcome.PreviewExpired, AutomationTextKeys.BlockReason(BlockReason.PreviewExpired), AutomationTextKeys.NextStepRecreatePreview, requiresHumanEscalation: false);
            }

            if (KillSwitchActive)
            {
                return Reject(preview, currentSnapshot, currentConfigurations, operationStartUtc, userConfirmed: true, confirmedAtUtc, SimulationReceiptOutcome.KillSwitchActive, AutomationTextKeys.BlockReason(BlockReason.KillSwitchActive), AutomationTextKeys.NextStepDisableKillSwitch, requiresHumanEscalation: false);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return CreatePreDispatchCancelledReceipt(preview, currentSnapshot, currentConfigurations, nowUtc, confirmedAtUtc, operationStartUtc, operationStartUtc);
            }

            request = new SimulatedActionRequest(
                preview.PreviewId,
                preview.RuleId,
                preview.ActionId,
                currentSnapshot.Target,
                currentSnapshot.SnapshotId,
                operationStartUtc,
                authoritativeParameters,
                IsSimulationOnly: true,
                SimulationLabel: AutomationConstants.SimulationLabel);

            if (!request.IsValid(out var requestError))
            {
                return Reject(preview, currentSnapshot, currentConfigurations, operationStartUtc, userConfirmed: true, confirmedAtUtc, SimulationReceiptOutcome.InvalidInput, requestError, AutomationTextKeys.NextStepRecreatePreview, requiresHumanEscalation: false);
            }

            var reservation = _ledger.TryReserveExecution(preview.RuleId, currentSnapshot.Target.Id, preview.PreviewId, operationStartUtc, configuration);
            if (!reservation.Allowed)
            {
                return RejectReservation(preview, currentSnapshot, currentConfigurations, nowUtc, confirmedAtUtc, reservation);
            }

            dispatched = true;
            try
            {
                executionTask = _adapter.ExecuteAsync(request, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                executionTask = Task.FromResult(CreateUncertainAction(preview, AutomationTextKeys.ActionResultUncertain));
            }
            catch (Exception)
            {
                executionTask = Task.FromResult(CreateUncertainAction(preview, AutomationTextKeys.ActionResultUnexpectedError, SimulationResultCode.Unavailable));
            }
        }

        try
        {
            var actionRequest = request!;
            SimulatedActionResult? actionResult;
            try
            {
                actionResult = await (executionTask ?? Task.FromResult(CreateUncertainAction(preview, AutomationTextKeys.ActionResultInvalid, SimulationResultCode.Unavailable))).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                actionResult = CreateUncertainAction(preview, AutomationTextKeys.ActionResultUncertain);
            }
            catch (Exception)
            {
                actionResult = CreateUncertainAction(preview, AutomationTextKeys.ActionResultUnexpectedError, SimulationResultCode.Unavailable);
            }

            if (actionResult is null || !actionResult.IsValid(out _))
            {
                actionResult = CreateUncertainAction(preview, AutomationTextKeys.ActionResultInvalid, SimulationResultCode.Unavailable);
            }

            if (cancellationToken.IsCancellationRequested || actionResult.Outcome == SimulationActionOutcome.Cancelled)
            {
                actionResult = CreateUncertainAction(preview, AutomationTextKeys.ActionResultUncertain);
            }

            if (actionResult.Outcome is SimulationActionOutcome.Failed or SimulationActionOutcome.Uncertain or SimulationActionOutcome.NotInvoked)
            {
                var outcome = actionResult.Outcome == SimulationActionOutcome.Failed
                    ? SimulationReceiptOutcome.Failed
                    : SimulationReceiptOutcome.Uncertain;
                _ledger.MarkHumanEscalationRequired(preview.RuleId, currentSnapshot.Target.Id, actionResult.SummaryKey);
                return CreateReceipt(
                    preview,
                    currentSnapshot,
                    currentConfigurations,
                    nowUtc,
                    confirmedAtUtc,
                    operationStartUtc,
                    _clock.UtcNow,
                    userConfirmed: true,
                    outcome,
                    actionResult.SummaryKey,
                    actionResult,
                    readbackResult: null,
                    failureKey: actionResult.SummaryKey,
                    nextStepKey: AutomationTextKeys.NextStepHumanEscalation,
                    requiresHumanEscalation: true,
                    reversibleRecoveryVerified: false);
            }

            SimulatedReadbackResult? readback;
            try
            {
                readback = await _adapter.ReadBackAsync(actionRequest, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                readback = CreateUncertainReadback(ReadbackOutcome.Uncertain, AutomationTextKeys.ReadbackUncertain);
            }
            catch (Exception)
            {
                readback = CreateUncertainReadback(ReadbackOutcome.Unavailable, AutomationTextKeys.ReadbackUnavailable);
            }

            if (readback is null || !readback.IsValid(out _))
            {
                readback = CreateUncertainReadback(ReadbackOutcome.Uncertain, AutomationTextKeys.ActionResultInvalid);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                readback = CreateUncertainReadback(ReadbackOutcome.Uncertain, AutomationTextKeys.ReadbackUncertain);
            }

            var readbackOutcome = readback.Outcome switch
            {
                ReadbackOutcome.Verified => SimulationReceiptOutcome.Succeeded,
                ReadbackOutcome.Mismatch => SimulationReceiptOutcome.ReadbackMismatch,
                ReadbackOutcome.Unavailable => SimulationReceiptOutcome.ReadbackUnavailable,
                ReadbackOutcome.Uncertain => SimulationReceiptOutcome.ReadbackUncertain,
                _ => SimulationReceiptOutcome.ReadbackUnavailable
            };

            var requiresHumanEscalation = readbackOutcome != SimulationReceiptOutcome.Succeeded;
            var reversibleRecoveryVerified = false;
            var failureKey = readback.SummaryKey;
            var nextStepKey = readbackOutcome == SimulationReceiptOutcome.Succeeded
                ? AutomationTextKeys.NextStepNone
                : AutomationTextKeys.NextStepHumanEscalation;

            if (readbackOutcome == SimulationReceiptOutcome.Succeeded)
            {
                var supportsReversible = authoritativeDescriptor.SupportsReversibleRecovery;
                if (supportsReversible && !readback.ReversibleStateConfirmed)
                {
                    readbackOutcome = SimulationReceiptOutcome.ReadbackMismatch;
                    requiresHumanEscalation = true;
                    failureKey = AutomationTextKeys.ReadbackMismatch;
                    nextStepKey = AutomationTextKeys.NextStepHumanEscalation;
                    readback = CreateMismatchReadback(readback);
                }
                else if (!authoritativeDescriptor.FreesDiskSpace && readback.DiskSpaceFreedConfirmed)
                {
                    readbackOutcome = SimulationReceiptOutcome.ReadbackMismatch;
                    requiresHumanEscalation = true;
                    failureKey = AutomationTextKeys.ReadbackMismatch;
                    nextStepKey = AutomationTextKeys.NextStepHumanEscalation;
                    readback = CreateMismatchReadback(readback);
                }
                else
                {
                    reversibleRecoveryVerified = supportsReversible && readback.ReversibleStateConfirmed;
                }
            }

            if (requiresHumanEscalation)
            {
                _ledger.MarkHumanEscalationRequired(preview.RuleId, currentSnapshot.Target.Id, failureKey);
            }

            return CreateReceipt(
                preview,
                currentSnapshot,
                currentConfigurations,
                nowUtc,
                confirmedAtUtc,
                operationStartUtc,
                _clock.UtcNow,
                userConfirmed: true,
                readbackOutcome,
                readbackOutcome == SimulationReceiptOutcome.Succeeded ? AutomationTextKeys.ReasonActionable : failureKey,
                actionResult,
                readback,
                failureKey: readbackOutcome == SimulationReceiptOutcome.Succeeded ? AutomationTextKeys.None : failureKey,
                nextStepKey,
                requiresHumanEscalation,
                reversibleRecoveryVerified);
        }
        catch (OperationCanceledException)
        {
            if (dispatched)
            {
                var uncertainAction = CreateUncertainAction(preview, AutomationTextKeys.ActionResultUncertain);
                _ledger.MarkHumanEscalationRequired(preview.RuleId, currentSnapshot.Target.Id, uncertainAction.SummaryKey);
                return CreateReceipt(
                    preview,
                    currentSnapshot,
                    currentConfigurations,
                    nowUtc,
                    confirmedAtUtc,
                    operationStartUtc,
                    _clock.UtcNow,
                    userConfirmed: true,
                    SimulationReceiptOutcome.Uncertain,
                    uncertainAction.SummaryKey,
                    uncertainAction,
                    readbackResult: null,
                    failureKey: uncertainAction.SummaryKey,
                    nextStepKey: AutomationTextKeys.NextStepHumanEscalation,
                    requiresHumanEscalation: true,
                    reversibleRecoveryVerified: false);
            }

            return CreatePreDispatchCancelledReceipt(
                preview,
                currentSnapshot,
                currentConfigurations,
                nowUtc,
                confirmedAtUtc,
                operationStartUtc,
                _clock.UtcNow);
        }
        finally
        {
            _ledger.EndTargetOperation(currentSnapshot.Target.Id, preview.PreviewId);
        }
    }

    private static PreviewMismatchReason? ValidatePreviewBinding(
        SimulationPreview preview,
        EvidenceSnapshot snapshot,
        RuleConfigurationSet configurations,
        RuleCandidate candidate,
        RuleDefinition definition,
        DateTimeOffset nowUtc,
        out SimulatedActionParameters? authoritativeParameters)
    {
        authoritativeParameters = null;

        if (!string.Equals(preview.SnapshotId, snapshot.SnapshotId, StringComparison.Ordinal))
        {
            return PreviewMismatchReason.SnapshotMismatch;
        }

        if (!string.Equals(SimulationFingerprint.ForEvidence(snapshot), preview.EvidenceFingerprint, StringComparison.Ordinal))
        {
            return PreviewMismatchReason.EvidenceChanged;
        }

        var configuration = configurations.Get(preview.RuleId);
        if (!string.Equals(SimulationFingerprint.ForConfiguration(configuration), preview.ConfigurationFingerprint, StringComparison.Ordinal))
        {
            return PreviewMismatchReason.ConfigurationChanged;
        }

        var expectedDescriptor = definition.ToActionDescriptor();
        if (candidate.ActionId != preview.ActionId ||
            definition.ActionId != preview.ActionId ||
            !Equals(preview.ProposedAction, expectedDescriptor) ||
            (candidate.ProposedAction is not null && !Equals(candidate.ProposedAction, expectedDescriptor)))
        {
            return PreviewMismatchReason.ActionChanged;
        }

        var expectedParameters = BuildParameters(definition, snapshot);
        if (expectedParameters is null || !expectedParameters.IsValid(out _) || !Equals(preview.Parameters, expectedParameters))
        {
            return PreviewMismatchReason.ParametersChanged;
        }

        authoritativeParameters = expectedParameters;

        var expectedExpiry = preview.CreatedAtUtc + configuration.PreviewLifetime;
        if (preview.CreatedAtUtc < snapshot.CapturedAtUtc ||
            preview.CreatedAtUtc > nowUtc ||
            preview.ExpiresAtUtc != expectedExpiry)
        {
            return PreviewMismatchReason.ExpiryChanged;
        }

        return null;
    }

    private static PreviewMismatchReason DetermineIssuedPreviewMismatch(
        SimulationPreview issuedPreview,
        SimulationPreview suppliedPreview)
    {
        if (!Equals(issuedPreview.Target, suppliedPreview.Target))
        {
            return PreviewMismatchReason.TargetMismatch;
        }

        if (!string.Equals(issuedPreview.SnapshotId, suppliedPreview.SnapshotId, StringComparison.Ordinal))
        {
            return PreviewMismatchReason.SnapshotMismatch;
        }

        if (!string.Equals(issuedPreview.EvidenceFingerprint, suppliedPreview.EvidenceFingerprint, StringComparison.Ordinal))
        {
            return PreviewMismatchReason.EvidenceChanged;
        }

        if (!string.Equals(issuedPreview.ConfigurationFingerprint, suppliedPreview.ConfigurationFingerprint, StringComparison.Ordinal))
        {
            return PreviewMismatchReason.ConfigurationChanged;
        }

        if (issuedPreview.RuleId != suppliedPreview.RuleId)
        {
            return PreviewMismatchReason.RuleChanged;
        }

        if (issuedPreview.ActionId != suppliedPreview.ActionId ||
            !Equals(issuedPreview.ProposedAction, suppliedPreview.ProposedAction))
        {
            return PreviewMismatchReason.ActionChanged;
        }

        if (!Equals(issuedPreview.Parameters, suppliedPreview.Parameters))
        {
            return PreviewMismatchReason.ParametersChanged;
        }

        if (issuedPreview.CreatedAtUtc != suppliedPreview.CreatedAtUtc ||
            issuedPreview.ExpiresAtUtc != suppliedPreview.ExpiresAtUtc)
        {
            return PreviewMismatchReason.ExpiryChanged;
        }

        return PreviewMismatchReason.ActionChanged;
    }

    private SimulationReceipt RejectReservation(
        SimulationPreview preview,
        EvidenceSnapshot snapshot,
        RuleConfigurationSet configurations,
        DateTimeOffset nowUtc,
        DateTimeOffset? confirmedAtUtc,
        ExecutionLedgerDecision decision)
    {
        switch (decision.Status)
        {
            case LedgerEligibilityStatus.HumanEscalationRequired:
                return Reject(preview, snapshot, configurations, nowUtc, userConfirmed: true, confirmedAtUtc, SimulationReceiptOutcome.HumanEscalationRequired, AutomationTextKeys.BlockReason(BlockReason.HumanEscalationRequired), AutomationTextKeys.NextStepHumanEscalation, requiresHumanEscalation: true);
            case LedgerEligibilityStatus.TargetOverlap:
                return Reject(preview, snapshot, configurations, nowUtc, userConfirmed: true, confirmedAtUtc, SimulationReceiptOutcome.TargetOverlap, AutomationTextKeys.BlockReason(BlockReason.TargetOverlap), AutomationTextKeys.NextStepWaitForCooldown, requiresHumanEscalation: false);
            case LedgerEligibilityStatus.CooldownActive:
                return Reject(preview, snapshot, configurations, nowUtc, userConfirmed: true, confirmedAtUtc, SimulationReceiptOutcome.Cooldown, AutomationTextKeys.CooldownReason(CooldownReason.CooldownActive), AutomationTextKeys.NextStepWaitForCooldown, requiresHumanEscalation: false);
            case LedgerEligibilityStatus.AttemptLimitReached:
                return Reject(preview, snapshot, configurations, nowUtc, userConfirmed: true, confirmedAtUtc, SimulationReceiptOutcome.Cooldown, AutomationTextKeys.CooldownReason(CooldownReason.AttemptLimitReached), AutomationTextKeys.NextStepWaitForCooldown, requiresHumanEscalation: false);
            case LedgerEligibilityStatus.RateLimitReached:
                return Reject(preview, snapshot, configurations, nowUtc, userConfirmed: true, confirmedAtUtc, SimulationReceiptOutcome.Cooldown, AutomationTextKeys.CooldownReason(CooldownReason.RateLimitReached), AutomationTextKeys.NextStepWaitForCooldown, requiresHumanEscalation: false);
            case LedgerEligibilityStatus.CapacityExhausted:
                var capacityReason = AutomationTextKeys.BlockReason(BlockReason.LedgerCapacityExhausted);
                _ledger.MarkHumanEscalationRequired(preview.RuleId, snapshot.Target.Id, capacityReason);
                return Reject(preview, snapshot, configurations, nowUtc, userConfirmed: true, confirmedAtUtc, SimulationReceiptOutcome.HumanEscalationRequired, capacityReason, AutomationTextKeys.NextStepHumanEscalation, requiresHumanEscalation: true);
            default:
                return Reject(preview, snapshot, configurations, nowUtc, userConfirmed: true, confirmedAtUtc, SimulationReceiptOutcome.InvalidInput, AutomationTextKeys.ValidationInvalidInput, AutomationTextKeys.NextStepRecreatePreview, requiresHumanEscalation: false);
        }
    }

    private SimulationReceipt CreatePreDispatchCancelledReceipt(
        SimulationPreview preview,
        EvidenceSnapshot snapshot,
        RuleConfigurationSet configurations,
        DateTimeOffset nowUtc,
        DateTimeOffset? confirmedAtUtc,
        DateTimeOffset startedAtUtc,
        DateTimeOffset completedAtUtc) =>
        CreateReceipt(
            preview,
            snapshot,
            configurations,
            nowUtc,
            confirmedAtUtc,
            startedAtUtc,
            completedAtUtc,
            userConfirmed: true,
            SimulationReceiptOutcome.Cancelled,
            AutomationTextKeys.ActionResultCancelled,
            actionResult: null,
            readbackResult: null,
            failureKey: AutomationTextKeys.ActionResultCancelled,
            nextStepKey: AutomationTextKeys.NextStepRetryAfterCancellation,
            requiresHumanEscalation: false,
            reversibleRecoveryVerified: false);

    private SimulatedActionResult CreateUncertainAction(
        SimulationPreview preview,
        string summaryKey,
        SimulationResultCode resultCode = SimulationResultCode.Uncertain) => new(
        SimulationActionOutcome.Uncertain,
        resultCode,
        summaryKey,
        _clock.UtcNow,
        IsSimulationOnly: true,
        SupportsReversibleRecovery: preview.ProposedAction.SupportsReversibleRecovery);

    private SimulatedReadbackResult CreateUncertainReadback(ReadbackOutcome outcome, string summaryKey) => new(
        outcome,
        outcome == ReadbackOutcome.Unavailable ? ReadbackResultCode.Unavailable : ReadbackResultCode.Uncertain,
        summaryKey,
        _clock.UtcNow,
        IsSimulationOnly: true,
        ReversibleStateConfirmed: false,
        DiskSpaceFreedConfirmed: false);

    private static SimulatedReadbackResult CreateMismatchReadback(SimulatedReadbackResult readback) => new(
        ReadbackOutcome.Mismatch,
        ReadbackResultCode.Mismatch,
        AutomationTextKeys.ReadbackMismatch,
        readback.ReadAtUtc,
        IsSimulationOnly: true,
        readback.ReversibleStateConfirmed,
        readback.DiskSpaceFreedConfirmed);
}
