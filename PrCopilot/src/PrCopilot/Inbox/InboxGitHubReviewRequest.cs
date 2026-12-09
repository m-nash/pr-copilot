// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxGitHubReviewRequest
{
    public string? Id { get; init; }
    public bool? AsCodeOwner { get; init; }
    public InboxGitHubReviewer? RequestedReviewer { get; init; }
}
