namespace HostAgent.DeviceControlCenter.Providers;

public interface IUiDispatcher
{
    Task<T> InvokeAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken);
}

public sealed class InlineUiDispatcher : IUiDispatcher
{
    public static InlineUiDispatcher Instance { get; } = new();

    private InlineUiDispatcher()
    {
    }

    public Task<T> InvokeAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        cancellationToken.ThrowIfCancellationRequested();
        return operation();
    }
}

public sealed class SynchronizationContextUiDispatcher : IUiDispatcher
{
    private readonly SynchronizationContext? synchronizationContext;

    public SynchronizationContextUiDispatcher(SynchronizationContext? synchronizationContext = null) =>
        this.synchronizationContext = synchronizationContext ?? SynchronizationContext.Current;

    public bool HasSynchronizationContext => synchronizationContext is not null;

    public Task<T> InvokeAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var target = synchronizationContext;
        if (target is null || ReferenceEquals(target, SynchronizationContext.Current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return operation();
        }

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        target.Post(
            async _ =>
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    completion.TrySetCanceled(cancellationToken);
                    return;
                }

                try
                {
                    var result = await operation().ConfigureAwait(false);
                    completion.TrySetResult(result);
                }
                catch (OperationCanceledException exception)
                {
                    completion.TrySetCanceled(exception.CancellationToken);
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
            },
            null);
        return completion.Task.WaitAsync(cancellationToken);
    }
}
