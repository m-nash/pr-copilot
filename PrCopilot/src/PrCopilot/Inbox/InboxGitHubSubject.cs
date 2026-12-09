// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace PrCopilot.Inbox;

internal sealed record InboxGitHubSubject
{
    [JsonPropertyName("__typename")]
    public string? TypeName { get; init; }
    public string? Id { get; init; }
    public int? Number { get; init; }
    public string? Title { get; init; }
    public string? Body { get; init; }
    public string? Url { get; init; }
    public string? State { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public DateTimeOffset? LastEditedAt { get; init; }
    public InboxGitHubActor? Author { get; init; }
    public InboxGitHubActor? Editor { get; init; }
    public string? HeadRefOid { get; init; }
    public bool? Merged { get; init; }
    public InboxGitHubConnection<InboxGitHubComment>? Comments { get; init; }
    public InboxGitHubConnection<InboxGitHubReview>? Reviews { get; init; }
    public InboxGitHubConnection<InboxGitHubReviewRequest>? ReviewRequests { get; init; }
    public InboxGitHubConnection<InboxGitHubTimelineEvent>? TimelineItems { get; init; }
}
