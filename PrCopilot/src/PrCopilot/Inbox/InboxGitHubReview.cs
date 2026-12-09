// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxGitHubReview
{
    public string? Id { get; init; }
    public string? Body { get; init; }
    public string? Url { get; init; }
    public string? State { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public DateTimeOffset? LastEditedAt { get; init; }
    public DateTimeOffset? SubmittedAt { get; init; }
    public InboxGitHubActor? Author { get; init; }
    public InboxGitHubActor? Editor { get; init; }
    public InboxGitHubCommit? Commit { get; init; }
}
