// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxGitHubNotificationSubject
{
    public string? Type { get; init; }
    public string? Url { get; init; }
}
