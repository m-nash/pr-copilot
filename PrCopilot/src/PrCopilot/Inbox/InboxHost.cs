// Licensed under the MIT License.

using System.IO.Pipes;
using System.Text;
using PrCopilot.Services;

namespace PrCopilot.Inbox;

internal sealed class InboxHost : IAsyncDisposable
{
    private readonly FileStream _lease;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _autoListen = new();
    private readonly CancellationTokenSource _autoCalls = new();
    private Task? _serverTask;
    private Task? _waitServerTask;
    private Task? _autoServerTask;
    private int _waiters;
    private volatile bool _closed;

    internal const int MaxWaiters = 8;
    internal static readonly TimeSpan AutoRequestTimeout = TimeSpan.FromMinutes(15);

    public InboxHost(InboxCoordinator coordinator)
    {
        Coordinator = coordinator;
        Directory.CreateDirectory(coordinator.ProfileDirectory);
        _lease = new FileStream(Path.Combine(coordinator.ProfileDirectory, "manager.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            var bytes = Encoding.UTF8.GetBytes(InboxJson.Serialize(new
            {
                ProcessId = Environment.ProcessId,
                coordinator.ManagerSessionFolder,
                StartedAt = DateTimeOffset.UtcNow
            }));
            _lease.SetLength(0);
            _lease.Write(bytes);
            _lease.Flush(true);
        }
        catch
        {
            _lease.Dispose();
            throw;
        }
    }

    public InboxCoordinator Coordinator { get; }
    public bool IsClosed => _closed;
    internal int ActiveWaiters => Volatile.Read(ref _waiters);

    public void Start()
    {
        if (_serverTask != null)
            throw new InvalidOperationException("The inbox host has already started.");
        _serverTask = ServeAsync();
        _waitServerTask = ServeWaitersAsync();
        _autoServerTask = ServeAutoAsync();
        Coordinator.Start();
    }

    public async Task<InboxRpcResponse> DispatchAsync(InboxRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.SchemaVersion != 1)
            throw new InvalidOperationException("Unsupported inbox command protocol.");
        switch (request.Operation)
        {
            case InboxRpcOperation.Snapshot:
                return new() { Success = true, Snapshot = Coordinator.Snapshot(request.Query) };
            case InboxRpcOperation.GetItem:
                return new() { Success = true, Item = Coordinator.GetItem(Required(request.ItemId, "item ID")) };
            case InboxRpcOperation.GetEngagement:
                return new() { Success = true, Engagement = Coordinator.GetEngagement(Required(request.EngagementId, "engagement ID")) };
            case InboxRpcOperation.History:
                return new() { Success = true, History = Coordinator.History(request.ItemId) };
            case InboxRpcOperation.Command:
                return new() { Success = true, Item = Coordinator.Command(request.Command ?? throw new ArgumentException("A queue command is required.")) };
            case InboxRpcOperation.Triage:
                return new()
                {
                    Success = true,
                    Item = Coordinator.Triage(Required(request.ItemId, "item ID"), request.ExpectedVersion,
                        request.Decision ?? throw new ArgumentException("A triage decision is required."))
                };
            case InboxRpcOperation.Engage:
                return new()
                {
                    Success = true,
                    Engagement = await Coordinator.EngageAsync(Required(request.ItemId, "item ID"), request.ExpectedVersion,
                        request.UserApproved, request.Instructions, cancellationToken)
                };
            case InboxRpcOperation.ResumeWorker:
                return new()
                {
                    Success = true,
                    Engagement = await Coordinator.ResumeWorkerAsync(Required(request.EngagementId, "engagement ID"),
                        request.UserApproved, cancellationToken)
                };
            case InboxRpcOperation.Report:
                return new() { Success = true, Engagement = Coordinator.Report(request.Report ?? throw new ArgumentException("A report is required.")) };
            case InboxRpcOperation.CancelEngagement:
                return new()
                {
                    Success = true,
                    Engagement = Coordinator.CancelEngagement(Required(request.EngagementId, "engagement ID"),
                        request.UserApproved, request.Instructions)
                };
            case InboxRpcOperation.Refresh:
                Coordinator.Refresh();
                return new() { Success = true, Snapshot = Coordinator.Snapshot() };
            case InboxRpcOperation.Stop:
                await Coordinator.StopAsync();
                return new() { Success = true, Snapshot = Coordinator.Snapshot() };
            case InboxRpcOperation.AutoRelease:
                return new()
                {
                    Success = true,
                    Item = Coordinator.ReleaseAutoClarify(Required(request.ItemId, "item ID"), request.ExpectedVersion, request.Instructions)
                };
            default:
                throw new ArgumentException("Unknown inbox operation.");
        }
    }

    private async Task ServeAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                using var pipe = new NamedPipeServerStream(InboxPaths.PipeName(Coordinator.ProfileDirectory),
                    PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(_stop.Token);
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                var shouldStop = false;
                try
                {
                    var request = await InboxPipeFrames.ReadAsync<InboxRpcRequest>(pipe, requestTimeout.Token);
                    var response = await DispatchAsync(request, requestTimeout.Token);
                    await InboxPipeFrames.WriteAsync(pipe, response, requestTimeout.Token);
                    shouldStop = request.Operation == InboxRpcOperation.Stop;
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    DebugLogger.Error("InboxCommand", ex);
                    try
                    {
                        await InboxPipeFrames.WriteAsync(pipe, new InboxRpcResponse { Error = ex.Message }, requestTimeout.Token);
                    }
                    catch (Exception sendError) when (sendError is IOException or OperationCanceledException)
                    {
                        DebugLogger.Error("InboxCommandResponse", sendError);
                    }
                }
                if (shouldStop)
                    break;
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DebugLogger.Error("InboxHost", ex);
            throw;
        }
        finally
        {
            try
            {
                // Another manager may start once the lease is released, so no auto review call may still be running here.
                await CloseAutoServerAsync();
                await Coordinator.StopAsync();
                _lease.Dispose();
            }
            finally
            {
                // Closed means ownership is released, which callers wait on before taking over the profile.
                _closed = true;
            }
        }
    }

    // Background waiters block until the manager has new work, so they get their own multi-instance pipe instead of
    // the one-at-a-time, 30-second command pipe.
    private async Task ServeWaitersAsync()
    {
        List<Task> waiters = [];
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var pipe = new NamedPipeServerStream(InboxPaths.WaitPipeName(Coordinator.ProfileDirectory), PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    await pipe.WaitForConnectionAsync(_stop.Token);
                }
                catch
                {
                    await pipe.DisposeAsync();
                    throw;
                }
                waiters.RemoveAll(task => task.IsCompleted);
                waiters.Add(ServeWaiterAsync(pipe));
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DebugLogger.Error("InboxWaitHost", ex);
        }
        finally
        {
            await Task.WhenAll(waiters);
        }
    }

    private async Task ServeWaiterAsync(NamedPipeServerStream pipe)
    {
        var connection = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var admitted = Interlocked.Increment(ref _waiters) <= MaxWaiters;
        Task<InboxWaitResult>? work = null;
        Task<int>? disconnected = null;
        try
        {
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(connection.Token))
            {
                handshake.CancelAfter(TimeSpan.FromSeconds(30));
                var request = await InboxPipeFrames.ReadAsync<InboxWaitRequest>(pipe, handshake.Token);
                if (request.SchemaVersion != 1)
                    throw new InvalidOperationException("Unsupported inbox wait protocol.");
            }
            var result = new InboxWaitResult
            {
                IsRunning = Coordinator.IsRunning,
                Error = $"{MaxWaiters} inbox waiters are already running; stop the extra waiter shells."
            };
            if (admitted)
            {
                // A waiter sends nothing after its request, so a completed read means it went away.
                disconnected = pipe.ReadAsync(new byte[1], connection.Token).AsTask();
                work = Coordinator.WaitForUndeliveredWorkAsync(connection.Token);
                if (await Task.WhenAny(work, disconnected) != work)
                    return;
                result = await work;
            }
            await InboxPipeFrames.WriteAsync(pipe, result, connection.Token);
        }
        catch (OperationCanceledException) when (connection.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DebugLogger.Error("InboxWaiter", ex);
        }
        finally
        {
            await connection.CancelAsync();
            await pipe.DisposeAsync();
            foreach (var pending in new Task?[] { work, disconnected })
            {
                try
                {
                    if (pending != null)
                        await pending;
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
            }
            connection.Dispose();
            Interlocked.Decrement(ref _waiters);
        }
    }

    // Auto review calls can take minutes of GitHub reads and a post, so they get their own multi-instance pipe instead of
    // the one-at-a-time, 30-second command pipe.
    private async Task ServeAutoAsync()
    {
        List<Task> calls = [];
        using var listen = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, _autoListen.Token);
        try
        {
            while (!listen.IsCancellationRequested)
            {
                var pipe = new NamedPipeServerStream(InboxPaths.AutoPipeName(Coordinator.ProfileDirectory), PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    await pipe.WaitForConnectionAsync(listen.Token);
                }
                catch
                {
                    await pipe.DisposeAsync();
                    throw;
                }
                calls.RemoveAll(task => task.IsCompleted);
                calls.Add(ServeAutoCallAsync(pipe));
            }
        }
        catch (OperationCanceledException) when (listen.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DebugLogger.Error("InboxAutoHost", ex);
        }
        finally
        {
            await Task.WhenAll(calls);
        }
    }

    private async Task CloseAutoServerAsync()
    {
        await _autoListen.CancelAsync();
        if (_autoServerTask == null)
            return;
        try
        {
            await _autoServerTask.WaitAsync(TimeSpan.FromMinutes(2));
        }
        catch (TimeoutException)
        {
            await _autoCalls.CancelAsync();
            await _autoServerTask;
        }
    }

    private async Task ServeAutoCallAsync(NamedPipeServerStream pipe)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, _autoCalls.Token);
        timeout.CancelAfter(AutoRequestTimeout);
        try
        {
            InboxAutoResponse response;
            try
            {
                var request = await InboxPipeFrames.ReadAsync<InboxAutoRequest>(pipe, timeout.Token);
                response = await Coordinator.AutoReviewAsync(request, timeout.Token);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or IOException))
            {
                DebugLogger.Error("InboxAutoCall", ex);
                response = new InboxAutoResponse { Error = ex.Message };
            }
            await InboxPipeFrames.WriteAsync(pipe, response, timeout.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            DebugLogger.Error("InboxAutoCall", ex);
        }
        finally
        {
            await pipe.DisposeAsync();
        }
    }

    private static string Required(string? value, string name) =>
        !string.IsNullOrWhiteSpace(value) ? value : throw new ArgumentException($"An {name} is required.");

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_serverTask != null)
            await _serverTask;
        if (_waitServerTask != null)
            await _waitServerTask;
        if (_autoServerTask != null)
            await _autoServerTask;
        await Coordinator.DisposeAsync();
        _lease.Dispose();
        _stop.Dispose();
        _autoListen.Dispose();
        _autoCalls.Dispose();
    }
}
