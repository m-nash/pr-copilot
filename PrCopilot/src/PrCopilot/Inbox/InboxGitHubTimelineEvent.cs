// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace PrCopilot.Inbox;

internal sealed record InboxGitHubTimelineEvent
{
    [JsonPropertyName("__typename")]
    public string? TypeName { get; init; }
    public string? Id { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public InboxGitHubActor? Actor { get; init; }
    public InboxGitHubReviewer? RequestedReviewer { get; init; }
}
