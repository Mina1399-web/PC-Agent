using HostAgent.PowerDiagnostics.Models;
using HostAgent.PowerDiagnostics.Providers;

namespace HostAgent.PowerDiagnostics;

public sealed class PowerDiagnosticsService
{
    private readonly IPowerDataProvider _provider;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly Guid _serviceId = Guid.NewGuid();

    public PowerDiagnosticsService(IPowerDataProvider provider, Func<DateTimeOffset>? utcNow = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _provider = provider;
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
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
        finally
        {
            _refreshGate.Release();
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
        {
            return (new PowerPlanCatalog(
                DataAvailability.Unavailable,
                [],
                null,
                "canceled",
                _provider.SourceDescription), null, _utcNow().ToUniversalTime());
        }

        try
        {
            await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (new PowerPlanCatalog(
                DataAvailability.Unavailable,
                [],
                null,
                "canceled",
                _provider.SourceDescription), null, _utcNow().ToUniversalTime());
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startedAt = _utcNow().ToUniversalTime();
            var catalog = await _provider.ReadPlanCatalogAsync(cancellationToken).ConfigureAwait(false);
            return (catalog, startedAt, _utcNow().ToUniversalTime());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (new PowerPlanCatalog(
                DataAvailability.Unavailable,
                [],
                null,
                "canceled",
                _provider.SourceDescription), null, _utcNow().ToUniversalTime());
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
        finally
        {
            _refreshGate.Release();
        }
    }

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
