// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxQueueCommand
{
    public required string ItemId { get; init; }
    public required long ExpectedVersion { get; init; }
    public required InboxQueueOperation Operation { get; init; }
    public string? Note { get; init; }
    public int? PinOrder { get; init; }
    public DateTimeOffset? SnoozedUntil { get; init; }
}
