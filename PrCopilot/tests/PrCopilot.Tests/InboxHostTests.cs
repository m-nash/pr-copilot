// Licensed under the MIT License.

using PrCopilot.Inbox;

namespace PrCopilot.Tests;

public class InboxHostTests
{
    [Fact]
    public async Task PipeCommandsStayResponsiveWhileManagerWaitsAndStopReleasesOwner()
    {
        using var workspace = new InboxTestWorkspace();
        var client = new InboxCoordinatorGitHubFake();
        var profile = Path.Combine(workspace.DirectoryPath, "profile");
        var session = Path.Combine(workspace.DirectoryPath, "sessions", Guid.NewGuid().ToString());
        var coordinator = new InboxCoordinator(new InboxStore(profile, client.Account), client,
            new InboxCoordinatorLauncherFake(), session);
        await using var host = new InboxHost(coordinator);
        host.Start();
        var initial = await coordinator.WaitForWorkAsync(null, CancellationToken.None);
        var waiting = coordinator.WaitForWorkAsync(initial.Revision, CancellationToken.None);
        var rpc = new InboxRpcClient(profile);
        var snapshot = await rpc.SendAsync(new InboxRpcRequest { Operation = InboxRpcOperation.Snapshot }, CancellationToken.None);
        Assert.True(snapshot.Success);
        Assert.True(snapshot.Snapshot!.IsRunning);
        var stopped = await rpc.SendAsync(new InboxRpcRequest { Operation = InboxRpcOperation.Stop }, CancellationToken.None);
        Assert.True(stopped.Success);
        Assert.False(stopped.Snapshot!.IsRunning);
        try { await waiting; }
        catch (OperationCanceledException) { }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!host.IsClosed)
            await Task.Delay(10, timeout.Token);
        using var lease = new FileStream(Path.Combine(profile, "manager.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        Assert.True(lease.CanWrite);
    }

    [Fact]
    public async Task OnlyOneHostCanOwnAProfile()
    {
        using var workspace = new InboxTestWorkspace();
        var client = new InboxCoordinatorGitHubFake();
        var profile = Path.Combine(workspace.DirectoryPath, "profile");
        var coordinator = new InboxCoordinator(new InboxStore(profile, client.Account), client,
            new InboxCoordinatorLauncherFake(), workspace.DirectoryPath);
        await using var owner = new InboxHost(coordinator);
        Assert.Throws<IOException>(() => new InboxHost(coordinator));
    }

    [Fact]
    public async Task BackgroundWaiterEndsForNewWorkAndWhenMonitoringStops()
    {
        using var workspace = new InboxTestWorkspace();
        var client = new InboxCoordinatorGitHubFake();
        var profile = Path.Combine(workspace.DirectoryPath, "profile");
        var store = new InboxStore(profile, client.Account);
        var coordinator = new InboxCoordinator(store, client, new InboxCoordinatorLauncherFake(),
            Path.Combine(workspace.DirectoryPath, "sessions", Guid.NewGuid().ToString()));
        await using var host = new InboxHost(coordinator);
        host.Start();
        await coordinator.WaitForWorkAsync(null, CancellationToken.None, waitForChange: false);

        var output = new StringWriter();
        var waiter = InboxWaiter.RunAsync(profile, output, CancellationToken.None);
        await WaitUntil(() => host.ActiveWaiters == 1);
        var rpc = new InboxRpcClient(profile);
        Assert.True((await rpc.SendAsync(new InboxRpcRequest { Operation = InboxRpcOperation.Snapshot }, CancellationToken.None)).Success);
        Assert.False(waiter.IsCompleted);

        var fresh = store.UpsertEvidence(InboxCoordinatorFixture.Evidence(3), DateTimeOffset.UtcNow)!;
        await coordinator.PollOnceAsync(CancellationToken.None);
        Assert.Equal(InboxWaiter.WorkReady, await waiter.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("1 to triage", output.ToString());

        coordinator.Command(new InboxQueueCommand
        {
            ItemId = fresh.Id,
            ExpectedVersion = store.GetItem(fresh.Id).Version,
            Operation = InboxQueueOperation.Dismiss,
            Note = "Handled elsewhere."
        });
        var stopped = new StringWriter();
        var next = InboxWaiter.RunAsync(profile, stopped, CancellationToken.None);
        await WaitUntil(() => host.ActiveWaiters == 1);
        Assert.False(next.IsCompleted);
        Assert.True((await rpc.SendAsync(new InboxRpcRequest { Operation = InboxRpcOperation.Stop }, CancellationToken.None)).Success);
        Assert.Equal(InboxWaiter.WorkReady, await next.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("monitoring stopped", stopped.ToString());
    }

    [Fact]
    public async Task BackgroundWaiterReportsAMissingOrVanishedManager()
    {
        using var workspace = new InboxTestWorkspace();
        var client = new InboxCoordinatorGitHubFake();
        var profile = Path.Combine(workspace.DirectoryPath, "profile");
        var missing = new StringWriter();
        Assert.Equal(InboxWaiter.NoManager,
            await InboxWaiter.RunAsync(profile, missing, CancellationToken.None, connectTimeoutMilliseconds: 200));
        Assert.Contains("gh_inbox_start", missing.ToString());

        var host = new InboxHost(new InboxCoordinator(new InboxStore(profile, client.Account), client,
            new InboxCoordinatorLauncherFake(), workspace.DirectoryPath));
        host.Start();
        await host.Coordinator.WaitForWorkAsync(null, CancellationToken.None, waitForChange: false);
        var lost = new StringWriter();
        var waiter = InboxWaiter.RunAsync(profile, lost, CancellationToken.None);
        await WaitUntil(() => host.ActiveWaiters == 1);
        await host.DisposeAsync();
        Assert.Equal(InboxWaiter.ConnectionLost, await waiter.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("gh_inbox_start", lost.ToString());
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }
}
