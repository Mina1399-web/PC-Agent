namespace HostAgent.AutomationCenter;

public sealed class SyntheticSimulationAdapter : ISimulatedActionAdapter
{
    private readonly IClock _clock;
    private SyntheticActionScript _script;
    private int _executeCallCount;
    private int _readbackCallCount;

    public SyntheticSimulationAdapter(IClock clock, SyntheticActionScript script)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(script);
        if (!script.IsValid(out var errorKey))
        {
            throw new ArgumentException(errorKey, nameof(script));
        }

        _clock = clock;
        _script = script;
    }

    public SyntheticActionScript Script
    {
        get => Volatile.Read(ref _script);
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (!value.IsValid(out var errorKey))
            {
                throw new ArgumentException(errorKey, nameof(value));
            }

            Volatile.Write(ref _script, value);
        }
    }

    public int ExecuteCallCount => Volatile.Read(ref _executeCallCount);

    public int ReadbackCallCount => Volatile.Read(ref _readbackCallCount);

    public Task<SimulatedActionResult> ExecuteAsync(SimulatedActionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.IsValid(out var errorKey))
        {
            throw new ArgumentException(errorKey, nameof(request));
        }

        Interlocked.Increment(ref _executeCallCount);
        return ExecuteCoreAsync(request, cancellationToken);
    }

    public Task<SimulatedReadbackResult> ReadBackAsync(SimulatedActionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.IsValid(out var errorKey))
        {
            throw new ArgumentException(errorKey, nameof(request));
        }

        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _readbackCallCount);
        var script = Script;

        if (script.ActionOutcome != SimulationActionOutcome.Succeeded)
        {
            return Task.FromResult(new SimulatedReadbackResult(
                ReadbackOutcome.NotRequested,
                ReadbackResultCode.Unavailable,
                AutomationTextKeys.ReadbackNotRequested,
                _clock.UtcNow,
                IsSimulationOnly: true,
                ReversibleStateConfirmed: false,
                DiskSpaceFreedConfirmed: false));
        }

        var resultCode = script.ReadbackOutcome switch
        {
            ReadbackOutcome.Verified => ReadbackResultCode.Verified,
            ReadbackOutcome.Mismatch => ReadbackResultCode.Mismatch,
            ReadbackOutcome.Unavailable => ReadbackResultCode.Unavailable,
            ReadbackOutcome.Uncertain => ReadbackResultCode.Uncertain,
            _ => ReadbackResultCode.Unavailable
        };

        return Task.FromResult(new SimulatedReadbackResult(
            script.ReadbackOutcome,
            resultCode,
            script.ReadbackSummaryKey,
            _clock.UtcNow,
            IsSimulationOnly: true,
            script.ReversibleStateConfirmed,
            script.DiskSpaceFreedConfirmed));
    }

    private async Task<SimulatedActionResult> ExecuteCoreAsync(SimulatedActionRequest request, CancellationToken cancellationToken)
    {
        var script = Script;
        if (script.Delay > TimeSpan.Zero)
        {
            await Task.Delay(script.Delay, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var resultCode = script.ActionOutcome switch
        {
            SimulationActionOutcome.Succeeded => SimulationResultCode.Completed,
            SimulationActionOutcome.Failed => SimulationResultCode.Failed,
            SimulationActionOutcome.Cancelled => SimulationResultCode.Cancelled,
            SimulationActionOutcome.Uncertain => SimulationResultCode.Uncertain,
            _ => SimulationResultCode.Unavailable
        };

        return new SimulatedActionResult(
            script.ActionOutcome,
            resultCode,
            script.ActionSummaryKey,
            _clock.UtcNow,
            IsSimulationOnly: true,
            SupportsReversibleRecovery: request.Parameters.ReversibleRecoveryRequested);
    }
}
