using System.Windows.Threading;
using HostAgent.DeviceControlCenter.Providers;

namespace DeviceControlCenter.Demo;

internal sealed class WpfUiDispatcher : IUiDispatcher
{
    private readonly Dispatcher dispatcher;

    public WpfUiDispatcher(Dispatcher dispatcher) => this.dispatcher = dispatcher;

    public Task<T> InvokeAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        cancellationToken.ThrowIfCancellationRequested();
        if (dispatcher.CheckAccess())
        {
            return operation();
        }

        return dispatcher
            .InvokeAsync(operation, DispatcherPriority.Normal, cancellationToken)
            .Task
            .Unwrap();
    }
}
