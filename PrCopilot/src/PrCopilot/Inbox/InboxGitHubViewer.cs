// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxGitHubViewer
{
    public long? Id { get; init; }
    public long? DatabaseId { get; init; }
    public string? Login { get; init; }
    public string? Type { get; init; }
}
