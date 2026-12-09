// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxReviewReference
{
    public required string Id { get; init; }
    public required string Author { get; init; }
    public required string Url { get; init; }
    public required DateTimeOffset SubmittedAt { get; init; }
    public string Body { get; init; } = "";
    public string State { get; init; } = "";
    public string? CommitSha { get; init; }
}
