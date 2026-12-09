// Licensed under the MIT License.

using PrCopilot.Inbox;

namespace PrCopilot.Viewer;

internal sealed class InboxViewerRpc : IDisposable
{
    private readonly Func<InboxRpcRequest, CancellationToken, Task<InboxRpcResponse>> _send;
    private readonly Action<Action> _dispatch;
    private readonly TimeSpan _timeout;
    private readonly CancellationTokenSource _closing = new();
    private readonly object _gate = new();
    private Task _pending = Task.CompletedTask;
    private bool _disposed;
    private int _busy;

    public InboxViewerRpc(Func<InboxRpcRequest, CancellationToken, Task<InboxRpcResponse>> send,
        Action<Action> dispatch, TimeSpan? timeout = null)
    {
        _send = send;
        _dispatch = dispatch;
        _timeout = timeout ?? TimeSpan.FromSeconds(15);
    }

    public bool IsBusy => Volatile.Read(ref _busy) != 0;

    public Task Pending
    {
        get
        {
            lock (_gate)
                return _pending;
        }
    }

    public bool TrySend(InboxRpcRequest request, Action<InboxRpcResponse> completed, Action<string> failed)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
                return false;
            var operation = Task.Run(async () =>
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
                timeout.CancelAfter(_timeout);
                return await _send(request, timeout.Token).ConfigureAwait(false);
            }, _closing.Token);
            _pending = operation.ContinueWith(task =>
            {
                // Observe faults even when the viewer closed before the reply arrived.
                var error = task.IsFaulted ? task.Exception!.GetBaseException().Message :
                    task.IsCanceled ? $"The manager RPC timed out after {_timeout.TotalSeconds:g} seconds." : null;
                var response = task.IsCompletedSuccessfully ? task.Result : null;
                lock (_gate)
                {
                    if (_disposed)
                        return;
                    _dispatch(() =>
                    {
                        lock (_gate)
                        {
                            if (_disposed)
                                return;
                            Volatile.Write(ref _busy, 0);
                        }
                        if (error != null)
                            failed(error);
                        else
                            completed(response!);
                    });
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return true;
        }
    }

    public void Dispose()
    {
        Task pending;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            pending = _pending;
        }
        _closing.Cancel();
        pending.GetAwaiter().GetResult();
        _closing.Dispose();
    }
}
