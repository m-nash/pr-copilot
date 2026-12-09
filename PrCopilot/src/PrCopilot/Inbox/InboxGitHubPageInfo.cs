// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxGitHubPageInfo
{
    public bool? HasNextPage { get; init; }
    public string? EndCursor { get; init; }
}
