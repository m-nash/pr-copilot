// Licensed under the MIT License.

using PrCopilot.Inbox;

namespace PrCopilot.Tests;

internal sealed class InboxAutoWorkerLauncherFake : IInboxAutoWorkerLauncher
{
    private int _next = 1000;
    public List<InboxEngagement> Starts { get; } = [];
    public List<InboxEngagement> Resumed { get; } = [];
    public HashSet<int> Running { get; } = [];
    public List<int> Stopped { get; } = [];

    public InboxAutoWorkerStart Start(InboxEngagement engagement, InboxAutoReviewOptions options)
    {
        Starts.Add(engagement);
        return Run(engagement);
    }

    public InboxAutoWorkerStart Resume(InboxEngagement engagement, InboxAutoReviewOptions options)
    {
        Resumed.Add(engagement);
        return Run(engagement);
    }

    private InboxAutoWorkerStart Run(InboxEngagement engagement)
    {
        var processId = _next++;
        Running.Add(processId);
        return new InboxAutoWorkerStart(processId, DateTimeOffset.Parse("2026-01-01T00:00:00Z"),
            Path.Combine(Path.GetDirectoryName(engagement.HandoffPath)!, "worker.log"));
    }

    public bool IsRunning(int processId, DateTimeOffset startedAt) => Running.Contains(processId);

    public void Stop(int processId, DateTimeOffset startedAt)
    {
        if (Running.Remove(processId))
            Stopped.Add(processId);
    }
}
