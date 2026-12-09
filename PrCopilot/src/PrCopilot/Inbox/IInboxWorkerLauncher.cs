// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal interface IInboxWorkerLauncher
{
    Task LaunchAsync(InboxEngagement engagement, CancellationToken cancellationToken);
}
