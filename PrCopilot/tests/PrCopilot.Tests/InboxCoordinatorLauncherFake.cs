// Licensed under the MIT License.

using PrCopilot.Inbox;

namespace PrCopilot.Tests;

internal sealed class InboxCoordinatorLauncherFake : IInboxWorkerLauncher
{
    public List<InboxEngagement> Launches { get; } = [];
    public Exception? Failure { get; set; }

    public Task LaunchAsync(InboxEngagement engagement, CancellationToken cancellationToken)
    {
        Launches.Add(engagement);
        return Failure == null ? Task.CompletedTask : Task.FromException(Failure);
    }
}
