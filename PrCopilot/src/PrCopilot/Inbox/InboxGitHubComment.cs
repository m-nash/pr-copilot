// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace PrCopilot.Inbox;

internal sealed record InboxGitHubComment
{
    public string? Id { get; init; }
    public string? Body { get; init; }
    public string? Url { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public DateTimeOffset? LastEditedAt { get; init; }
    public InboxGitHubActor? Author { get; init; }
    public InboxGitHubActor? Editor { get; init; }
    [JsonPropertyName("__typename")]
    public string? TypeName { get; init; }
}
