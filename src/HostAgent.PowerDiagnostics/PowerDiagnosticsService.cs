using HostAgent.PowerDiagnostics.Models;
using HostAgent.PowerDiagnostics.Providers;

namespace HostAgent.PowerDiagnostics;

public sealed class PowerDiagnosticsService
{
    private readonly IPowerDataProvider _provider;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<bool> _executionContextValid;
    internal Action? BeforeNativeMutationCheckForTesting { get; set; }
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly Guid _serviceId = Guid.NewGuid();

    public PowerDiagnosticsService(IPowerDataProvider provider, Func<DateTimeOffset>? utcNow = null,
        Func<bool>? executionContextValid = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _provider = provider;
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
        // Guarded mutations fail closed unless the owning application supplies its
        // current authoritative connection, freshness, and emergency-stop state.
        _executionContextValid = executionContextValid ?? (static () => false);
    }

    public string SourceDescription => _provider.SourceDescription;

    public bool IsSimulated => _provider.IsSimulated;

    public async Task<PowerDiagnosticsSnapshot> RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Canceled();

        try
        {
            await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Canceled();
        }

        try
        {
            return await RefreshLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>
    /// Performs one diagnostics read while the caller already holds <see cref="_refreshGate"/>.
    /// Shared by the public refresh path and the confirmed-execution path that must keep
    /// its own evidence reads and dispatch under a single gate without reentry.
    /// </summary>
    private async Task<PowerDiagnosticsSnapshot> RefreshLockedAsync(CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var readStartedAt = _utcNow().ToUniversalTime();
            var raw = await _provider.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (raw is null)
                return Bind(PowerDiagnosticsEvaluator.Failed(
                    _utcNow(),
                    DiagnosticsRunState.Error,
                    "empty_provider_result",
                    "empty_provider_result",
                    _provider.SourceDescription,
                    _provider.IsSimulated));
            return Bind(PowerDiagnosticsEvaluator.Evaluate(raw, _utcNow(), _provider.SourceDescription, _provider.IsSimulated), readStartedAt);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Canceled();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return Bind(PowerDiagnosticsEvaluator.Failed(
                _utcNow(),
                DiagnosticsRunState.Error,
                "provider_error",
                error.GetType().Name + ": " + error.Message,
                _provider.SourceDescription,
                _provider.IsSimulated));
        }
    }

    private PowerDiagnosticsSnapshot Canceled() =>
        Bind(PowerDiagnosticsEvaluator.Failed(
            _utcNow(),
            DiagnosticsRunState.Canceled,
            "canceled",
            "canceled",
            _provider.SourceDescription,
            _provider.IsSimulated));

    private PowerDiagnosticsSnapshot Bind(PowerDiagnosticsSnapshot snapshot, DateTimeOffset? readStartedAt = null) =>
        PowerEvidenceProvenance.Bind(snapshot, new PowerEvidenceProvenance(_serviceId, _provider.IsSimulated, readStartedAt));

    public async Task<PowerPlanCatalog> ReadPlanCatalogAsync(CancellationToken cancellationToken = default) =>
        (await ReadPlanCatalogCoreAsync(cancellationToken).ConfigureAwait(false)).Catalog;

    private async Task<(PowerPlanCatalog Catalog, DateTimeOffset? StartedAt, DateTimeOffset CompletedAt)> ReadPlanCatalogCoreAsync(
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return CanceledPlanCatalogRead();

        try
        {
            await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return CanceledPlanCatalogRead();
        }

        try
        {
            return await ReadPlanCatalogLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>
    /// Performs one catalog read while the caller already holds <see cref="_refreshGate"/>, keeping
    /// read timestamps and the provider call together for confirmed execution without reentry.
    /// </summary>
    private async Task<(PowerPlanCatalog Catalog, DateTimeOffset? StartedAt, DateTimeOffset CompletedAt)> ReadPlanCatalogLockedAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startedAt = _utcNow().ToUniversalTime();
            var catalog = await _provider.ReadPlanCatalogAsync(cancellationToken).ConfigureAwait(false);
            return (catalog, startedAt, _utcNow().ToUniversalTime());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return CanceledPlanCatalogRead();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return (new PowerPlanCatalog(
                DataAvailability.Unavailable,
                [],
                null,
                "provider_error: " + error.GetType().Name,
                _provider.SourceDescription), null, _utcNow().ToUniversalTime());
        }
    }

    private (PowerPlanCatalog Catalog, DateTimeOffset? StartedAt, DateTimeOffset CompletedAt) CanceledPlanCatalogRead() =>
        (new PowerPlanCatalog(
            DataAvailability.Unavailable,
            [],
            null,
            "canceled",
            _provider.SourceDescription), null, _utcNow().ToUniversalTime());

    /// <summary>
    /// Reads the plan catalog through the existing provider path and binds the returned catalog
    /// to the time at which that read completed. This is read-only evidence for preview flows;
    /// it does not make a later control operation safe without a fresh read and confirmation.
    /// </summary>
    public async Task<PowerPlanCatalogRead> ReadPlanCatalogSnapshotAsync(
        CancellationToken cancellationToken = default)
    {
        var read = await ReadPlanCatalogCoreAsync(cancellationToken).ConfigureAwait(false);
        return new PowerPlanCatalogRead(
            read.Catalog,
            read.CompletedAt,
            new PowerEvidenceProvenance(_serviceId, _provider.IsSimulated, read.StartedAt));
    }

    /// <summary>
    /// Confirmed one-use plan-change execution. The caller must supply the exact coordinator that
    /// issued <paramref name="preparation"/> and its grant plus the user's explicit cancellation token.
    /// Fresh diagnostics and the catalog are obtained through this service's own gate and then bound
    /// to that coordinator under a single gate hold, so no other service operation can interleave
    /// between evidence capture and the guarded provider dispatch. There is no free-form payload
    /// path and no apply method that skips fresh confirmation.
    /// </summary>
    public Task<PowerGuardedExecutionResult> ExecuteConfirmedPlanChangeAsync(
        PowerControlConfirmationCoordinator coordinator,
        PowerControlConfirmationPreparation<PowerPlanChangePreview> preparation,
        CancellationToken cancellationToken)
    {
        if (coordinator is null || preparation?.Preview is not { } preview || preparation.Grant is null)
            return Task.FromResult(PowerGuardedExecutionResult.Denied(PowerGuardedExecutionDenialReason.MalformedRequest));
        if (_provider is not IPowerGuardedControlProvider guarded)
            return Task.FromResult(PowerGuardedExecutionResult.Denied(PowerGuardedExecutionDenialReason.GuardedProviderUnavailable));

        return ExecuteUnderGateAsync(guarded, cancellationToken,
            (diagnostics, catalog) => coordinator.ConfirmPlanChange(preparation, diagnostics, catalog, preview.SelectedSchemeGuid),
            () => { if (IsOwnPreview(preview)) coordinator.Cancel(preparation); },
            guarded.ExecuteGuardedPlanChangeAsync);
    }

    /// <summary>
    /// Confirmed one-use timeout-change execution. The exact preview target, current value and
    /// requested value are re-derived by the coordinator; no free-form payload is accepted here.
    /// </summary>
    public Task<PowerGuardedExecutionResult> ExecuteConfirmedTimeoutChangeAsync(
        PowerControlConfirmationCoordinator coordinator,
        PowerControlConfirmationPreparation<PowerTimeoutChangePreview> preparation,
        CancellationToken cancellationToken)
    {
        if (coordinator is null || preparation?.Preview is not { } preview || preparation.Grant is null)
            return Task.FromResult(PowerGuardedExecutionResult.Denied(PowerGuardedExecutionDenialReason.MalformedRequest));
        if (_provider is not IPowerGuardedControlProvider guarded)
            return Task.FromResult(PowerGuardedExecutionResult.Denied(PowerGuardedExecutionDenialReason.GuardedProviderUnavailable));

        return ExecuteUnderGateAsync(guarded, cancellationToken,
            (diagnostics, catalog) => coordinator.ConfirmTimeoutChange(
                preparation, diagnostics, catalog, preview.Target, preview.CurrentTimeout, preview.RequestedTimeout),
            () => { if (IsOwnPreview(preview)) coordinator.Cancel(preparation); },
            guarded.ExecuteGuardedTimeoutChangeAsync);
    }

    private bool IsOwnPreview(PowerPlanChangePreview preview) =>
        PowerControlPreviewIssuance.GetOrigin(preview)?.Provenance.ServiceId == _serviceId;

    private bool IsOwnPreview(PowerTimeoutChangePreview preview) =>
        PowerControlPreviewIssuance.GetOrigin(preview)?.Provenance.ServiceId == _serviceId;

    private async Task<PowerGuardedExecutionResult> ExecuteUnderGateAsync(
        IPowerGuardedControlProvider provider,
        CancellationToken cancellationToken,
        Func<PowerDiagnosticsSnapshot, PowerPlanCatalogRead, PowerControlConfirmationResult> confirm,
        Action cancelOwnGrant,
        Func<PowerControlConfirmedPayload, PowerGuardedExecutionContext, CancellationToken, Task<PowerGuardedExecutionResult>> dispatch)
    {
        PowerGuardedExecutionResult CanceledBeforeDispatch()
        {
            cancelOwnGrant();
            return PowerGuardedExecutionResult.CanceledResult();
        }

        if (cancellationToken.IsCancellationRequested)
            return CanceledBeforeDispatch();

        try { await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { return CanceledBeforeDispatch(); }

        PowerGuardedExecutionContext? context = null;
        try
        {
            if (cancellationToken.IsCancellationRequested) return CanceledBeforeDispatch();
            var freshDiagnostics = await RefreshLockedAsync(cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested) return CanceledBeforeDispatch();
            var freshCatalog = await ReadPlanCatalogLockedAsync(cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested) return CanceledBeforeDispatch();

            var freshCatalogRead = new PowerPlanCatalogRead(
                freshCatalog.Catalog, freshCatalog.CompletedAt,
                new PowerEvidenceProvenance(_serviceId, _provider.IsSimulated, freshCatalog.StartedAt));

            var confirmation = confirm(freshDiagnostics, freshCatalogRead);
            if (!confirmation.IsConfirmed || confirmation.Payload is not { } payload)
                return PowerGuardedExecutionResult.DeniedReason(confirmation.DenialReason);

            // The coordinator validates the exact grant and same-service provenance.
            // Check the shared service clock again immediately before dispatch.
            var now = _utcNow().ToUniversalTime();
            if (now == default || now < payload.ConfirmedAtUtc || now < freshCatalog.CompletedAt)
                return PowerGuardedExecutionResult.Denied(PowerGuardedExecutionDenialReason.ClockInvalid);
            if (now >= payload.ExpiresAtUtc)
                return PowerGuardedExecutionResult.Denied(PowerGuardedExecutionDenialReason.Expired);
            if (cancellationToken.IsCancellationRequested)
                return CanceledBeforeDispatch();
            if (_provider.IsSimulated || freshDiagnostics.IsSimulated ||
                !string.Equals(_provider.SourceDescription, freshDiagnostics.DataSource, StringComparison.Ordinal))
                return PowerGuardedExecutionResult.Denied(PowerGuardedExecutionDenialReason.EvidenceChanged);

            context = new PowerGuardedExecutionContext(_serviceId, freshDiagnostics.DataSource,
                freshDiagnostics.IsSimulated, provider, payload, cancellationToken, _utcNow, _executionContextValid,
                BeforeNativeMutationCheckForTesting, now);
            var result = await dispatch(payload, context, cancellationToken).ConfigureAwait(false);
            // Do not accept an unchecked or inconsistent success.
            if (result is null || (result.Succeeded &&
                (!context.Claimed || !context.MutationStarted ||
                 (payload.Operation == PowerControlConfirmedOperation.PlanChange
                    ? result.ActualActiveSchemeGuid != payload.SelectedSchemeGuid || result.ReadBackTimeout is not null
                    : result.ActualActiveSchemeGuid != payload.TimeoutChange!.Evidence.ActiveSchemeGuid ||
                      result.ReadBackTimeout != payload.RequestedTimeout))))
                return Uncertain("control_provider_readback_invalid", context.CompletedAtUtc());
            if (context.MutationStarted && !result.ExecutionAttempted)
                return Uncertain("control_provider_outcome_invalid", context.CompletedAtUtc());
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && context is null)
        { return CanceledBeforeDispatch(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Once dispatch begins, even a cancellation exception cannot prove that
            // no mutation happened. Never return canceled/success without evidence.
            return context is null
                ? PowerGuardedExecutionResult.Denied(PowerGuardedExecutionDenialReason.EvidenceTimestampInvalid)
                : Uncertain("control_provider_exception", context.CompletedAtUtc());
        }
        finally
        {
            context?.Close();
            _refreshGate.Release();
        }
    }

    private static PowerGuardedExecutionResult Uncertain(string error, DateTimeOffset completedAt) =>
        PowerGuardedExecutionResult.FailedResult(
            PowerGuardedExecutionOutcome.Uncertain, "guarded", error, null, null, null, completedAt);

    public async Task<PowerPlanSwitchResult> SetActivePlanAsync(
        Guid schemeGuid,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return new PowerPlanSwitchResult(CanceledControl("set_active_plan"), null, null);

        try
        {
            await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new PowerPlanSwitchResult(CanceledControl("set_active_plan"), null, null);
        }

        try
        {
            return await _provider.SetActivePlanAsync(schemeGuid, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new PowerPlanSwitchResult(CanceledControl("set_active_plan"), null, null);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return new PowerPlanSwitchResult(
                new PowerControlResult(
                    PowerControlOutcome.Failed,
                    "set_active_plan",
                    "control_exception",
                    error.GetType().Name + ": " + error.Message,
                    _utcNow()),
                null,
                null);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public async Task<PowerTimeoutUpdateResult> SetTimeoutAsync(
        Guid expectedActiveSchemeGuid,
        PowerSettingTarget target,
        PowerTimeout timeout,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return new PowerTimeoutUpdateResult(CanceledControl("set_timeout"), target, timeout, null, expectedActiveSchemeGuid);

        try
        {
            await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new PowerTimeoutUpdateResult(CanceledControl("set_timeout"), target, timeout, null, expectedActiveSchemeGuid);
        }

        try
        {
            return await _provider.SetTimeoutAsync(expectedActiveSchemeGuid, target, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new PowerTimeoutUpdateResult(CanceledControl("set_timeout"), target, timeout, null, expectedActiveSchemeGuid);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return new PowerTimeoutUpdateResult(
                new PowerControlResult(
                    PowerControlOutcome.Failed,
                    "set_timeout",
                    "control_exception",
                    error.GetType().Name + ": " + error.Message,
                    _utcNow()),
                target,
                timeout,
                null,
                expectedActiveSchemeGuid);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private PowerControlResult CanceledControl(string operation) =>
        new(PowerControlOutcome.Canceled, operation, "canceled", null, _utcNow());
}
