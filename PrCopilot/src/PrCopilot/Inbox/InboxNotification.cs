// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxNotification
{
    public required string ThreadId { get; init; }
    public required string Repository { get; init; }
    public required string SubjectApiUrl { get; init; }
    public required string SubjectType { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
    public required string Reason { get; init; }
    public bool Unread { get; init; }
}
