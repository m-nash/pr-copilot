// Licensed under the MIT License.

using System.Collections.Concurrent;
using PrCopilot.Inbox;
using PrCopilot.Viewer;

namespace PrCopilot.Tests;

public class InboxViewerRpcTests
{
    [Fact]
    public async Task ViewingSelectingRefreshingAndPinningNeverAutomaticallyEngages()
    {
        var requests = new ConcurrentQueue<InboxRpcRequest>();
        var dispatches = new ConcurrentQueue<Action>();
        using var rpc = new InboxViewerRpc((request, _) =>
        {
            requests.Enqueue(request);
            return Task.FromResult(InboxViewerModelTests.Response(InboxViewerModelTests.Row("top"), InboxViewerModelTests.Row("chosen")));
        }, dispatches.Enqueue);
        var model = new InboxViewerModel();
        Assert.Empty(requests);

        Assert.True(rpc.TrySend(model.SnapshotRequest(), response => model.ApplySnapshot(response, model.QueryRevision), _ => Assert.Fail("Unexpected failure")));
        await rpc.Pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(model.Snapshot);
        Assert.True(dispatches.TryDequeue(out var snapshotUpdate));
        snapshotUpdate();
        model.SelectIndex(1);
        var captured = model.CaptureSelection()!;
        Assert.Single(requests);
        var pin = InboxViewerModel.QueueRequest(captured, InboxQueueOperation.Pin, pinOrder: 2);
        Assert.True(rpc.TrySend(pin, response => model.RecordActionResponse(pin, response), _ => Assert.Fail("Unexpected failure")));
        await rpc.Pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(dispatches.TryDequeue(out var actionUpdate));
        actionUpdate();

        Assert.Equal([InboxRpcOperation.Snapshot, InboxRpcOperation.Command], requests.Select(request => request.Operation));
        Assert.All(requests, request => Assert.False(request.UserApproved));
        Assert.Equal("chosen", requests.Last().Command!.ItemId);
        Assert.DoesNotContain(requests, request => request.Operation is InboxRpcOperation.Engage or InboxRpcOperation.ResumeWorker);
    }

    [Fact]
    public async Task RpcIsOffThreadAndASecondOperationIsNotQueuedOrRetried()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatches = new ConcurrentQueue<Action>();
        var calls = 0;
        using var rpc = new InboxViewerRpc((_, cancellation) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5), cancellation))
                throw new TimeoutException("Test did not release the request.");
            return Task.FromResult(new InboxRpcResponse { Success = true });
        }, dispatches.Enqueue);
        var completed = false;

        Assert.True(rpc.TrySend(new InboxRpcRequest { Operation = InboxRpcOperation.Snapshot }, _ => completed = true, _ => Assert.Fail("Unexpected failure")));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(rpc.IsBusy);
        Assert.False(completed);
        Assert.False(rpc.TrySend(new InboxRpcRequest { Operation = InboxRpcOperation.Engage }, _ => Assert.Fail("Must not be sent"), _ => Assert.Fail("Must not be sent")));
        release.Set();
        await rpc.Pending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, calls);
        Assert.False(completed);
        Assert.True(rpc.IsBusy);
        Assert.True(dispatches.TryDequeue(out var update));
        update();
        Assert.True(completed);
        Assert.False(rpc.IsBusy);
    }

    [Fact]
    public async Task RemoteStaleVersionErrorIsSurfacedWithoutRetryingTheCommand()
    {
        var calls = new ConcurrentQueue<InboxRpcRequest>();
        var dispatches = new ConcurrentQueue<Action>();
        var model = InboxViewerModelTests.Loaded(InboxViewerModelTests.Row("chosen", version: 7));
        model.SelectIndex(0);
        var captured = model.CaptureSelection()!;
        var command = InboxViewerModel.QueueRequest(captured, InboxQueueOperation.Unpin);
        using var rpc = new InboxViewerRpc((request, _) =>
        {
            calls.Enqueue(request);
            return Task.FromResult(request.Operation == InboxRpcOperation.Snapshot
                ? InboxViewerModelTests.Response(InboxViewerModelTests.Row("chosen", version: 8))
                : new InboxRpcResponse { Error = "Stale version; refresh before acting." });
        }, dispatches.Enqueue);

        Assert.True(rpc.TrySend(command, response => model.RecordActionResponse(command, response), _ => Assert.Fail("Unexpected transport failure")));
        await rpc.Pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(dispatches.TryDequeue(out var failed));
        failed();
        Assert.Contains("Stale version", model.Notice);
        Assert.True(rpc.TrySend(model.SnapshotRequest(), response => model.ApplySnapshot(response, model.QueryRevision), _ => Assert.Fail("Unexpected failure")));
        await rpc.Pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(dispatches.TryDequeue(out var refreshed));
        refreshed();

        Assert.Equal([InboxRpcOperation.Command, InboxRpcOperation.Snapshot], calls.Select(request => request.Operation));
        Assert.Equal(7, calls.First().Command!.ExpectedVersion);
        Assert.Equal(8, model.CaptureSelection()!.Version);
        Assert.Contains("not retried", model.Notice);
    }

    [Fact]
    public async Task TransportFailureIsDispatchedAndLastSnapshotIsRetained()
    {
        var dispatches = new ConcurrentQueue<Action>();
        var model = InboxViewerModelTests.Loaded(InboxViewerModelTests.Row("retained"));
        using var rpc = new InboxViewerRpc((_, _) => throw new IOException("Manager pipe is offline"), dispatches.Enqueue);
        Assert.True(rpc.TrySend(model.SnapshotRequest(), _ => Assert.Fail("No success expected"), model.MarkDisconnected));
        await rpc.Pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(dispatches.TryDequeue(out var update));
        update();

        Assert.False(model.IsConnected);
        Assert.True(model.IsStale);
        Assert.Equal("Manager pipe is offline", model.SnapshotError);
        Assert.Equal("retained", Assert.Single(model.Rows).Id);
        Assert.False(rpc.IsBusy);
    }

    [Fact]
    public async Task TimeoutCancelsUnresponsiveRpcAndReportsAnError()
    {
        var dispatches = new ConcurrentQueue<Action>();
        using var rpc = new InboxViewerRpc(async (_, cancellation) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
            return new InboxRpcResponse { Success = true };
        }, dispatches.Enqueue, TimeSpan.FromMilliseconds(50));
        string? error = null;
        Assert.True(rpc.TrySend(new InboxRpcRequest { Operation = InboxRpcOperation.Snapshot }, _ => Assert.Fail("No success expected"), value => error = value));
        await rpc.Pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(dispatches.TryDequeue(out var update));
        update();
        Assert.Contains("timed out", error);
        Assert.False(rpc.IsBusy);
    }

    [Fact]
    public async Task ClosingCancelsPendingRpcWithoutApplyingOrLaunchingAnything()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatches = new ConcurrentQueue<Action>();
        var rpc = new InboxViewerRpc(async (_, cancellation) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
            return new InboxRpcResponse { Success = true };
        }, dispatches.Enqueue);
        Assert.True(rpc.TrySend(new InboxRpcRequest { Operation = InboxRpcOperation.Snapshot }, _ => Assert.Fail("Viewer is closed"), _ => Assert.Fail("Viewer is closed")));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        rpc.Dispose();

        Assert.Empty(dispatches);
        Assert.True(rpc.Pending.IsCompletedSuccessfully);
        Assert.Throws<ObjectDisposedException>(() => rpc.TrySend(new InboxRpcRequest { Operation = InboxRpcOperation.Stop }, _ => { }, _ => { }));
        rpc.Dispose();
    }

    [Fact]
    public async Task AlreadyQueuedUiCallbackIsIgnoredAfterDisposal()
    {
        var dispatches = new ConcurrentQueue<Action>();
        var rpc = new InboxViewerRpc((_, _) => Task.FromResult(new InboxRpcResponse { Success = true }), dispatches.Enqueue);
        Assert.True(rpc.TrySend(new InboxRpcRequest { Operation = InboxRpcOperation.Snapshot }, _ => Assert.Fail("Viewer is closed"), _ => Assert.Fail("Viewer is closed")));
        await rpc.Pending.WaitAsync(TimeSpan.FromSeconds(5));
        rpc.Dispose();

        Assert.True(dispatches.TryDequeue(out var update));
        update();
    }

    [Fact]
    public async Task FaultDuringShutdownIsObservedWithoutAUiCallback()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatches = new ConcurrentQueue<Action>();
        var rpc = new InboxViewerRpc(async (_, cancellation) =>
        {
            var response = new TaskCompletionSource<InboxRpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = cancellation.Register(() => response.TrySetException(new IOException("Closed pipe")));
            entered.TrySetResult();
            return await response.Task;
        }, dispatches.Enqueue);
        Assert.True(rpc.TrySend(new InboxRpcRequest { Operation = InboxRpcOperation.Snapshot }, _ => Assert.Fail("Viewer is closed"), _ => Assert.Fail("Viewer is closed")));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        rpc.Dispose();

        Assert.True(rpc.Pending.IsCompletedSuccessfully);
        Assert.Empty(dispatches);
    }
}
