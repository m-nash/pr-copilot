// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxGitHubRestComment
{
    public string? NodeId { get; init; }
    public string? Body { get; init; }
    public string? HtmlUrl { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public InboxGitHubActor? User { get; init; }
}
