// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxGitHubConnection<T>
{
    public List<T?>? Nodes { get; init; }
    public InboxGitHubPageInfo? PageInfo { get; init; }
}
