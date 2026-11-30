using BoltSharp.Sessions;

namespace BoltSharp.Transport;

/// <summary>
/// The transport's one outstanding session invocation. The connection retains this dispatch
/// across wire closure until it has observed the callback and the provider invocation complete.
/// </summary>
internal sealed class BoltProviderDispatch : IDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    private Task? _cancellationWork;

    internal BoltProviderDispatch(BoltConnectionSession session, byte[] message)
    {
        Work = OnWorker(() => session.ReceiveBytes(message, _cancellation.Token));
    }

    internal Task<BoltSessionResult> Work { get; }
    internal void RequestCancellation()
    {
        if (!Work.IsCompleted && _cancellationWork is null)
        {
            // Both the provider call and a provider-owned callback may block. Keep either off the
            // pool used by socket continuations, with at most one of each per admitted connection.
            _cancellationWork = OnWorker(() => _cancellation.Cancel());
        }
    }

    internal async Task<bool> ObserveCancellationAsync(CancellationToken waitToken)
    {
        try
        {
            if (_cancellationWork is not null)
            {
                await _cancellationWork.WaitAsync(waitToken).ConfigureAwait(false);
            }
            return true;
        }
        catch (AggregateException)
        {
            // CancellationTokenSource.Cancel aggregates callback exceptions. The caller records
            // a sanitized lifecycle failure, retains ownership, and fails the connection closed.
            return false;
        }
    }

    public void Dispose() => _cancellation.Dispose();

    internal static Task OnWorker(Action action) =>
        Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static Task<T> OnWorker<T>(Func<T> action) =>
        Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}
