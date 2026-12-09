// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxGitHubCommit
{
    public string? Oid { get; init; }
}
