// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxGitHubRepository
{
    public string? FullName { get; init; }
    public string? NameWithOwner { get; init; }
    public InboxGitHubSubject? Subject { get; init; }
}
