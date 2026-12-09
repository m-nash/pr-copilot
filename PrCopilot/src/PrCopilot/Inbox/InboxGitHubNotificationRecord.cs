// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxGitHubNotificationRecord
{
    public string? Id { get; init; }
    public string? Reason { get; init; }
    public bool? Unread { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public InboxGitHubRepository? Repository { get; init; }
    public InboxGitHubNotificationSubject? Subject { get; init; }
}
