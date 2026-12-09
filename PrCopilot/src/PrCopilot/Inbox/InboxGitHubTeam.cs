// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxGitHubTeam
{
    public string? Slug { get; init; }
    public InboxGitHubOrganization? Organization { get; init; }
    public InboxGitHubTeam? Parent { get; init; }
}
