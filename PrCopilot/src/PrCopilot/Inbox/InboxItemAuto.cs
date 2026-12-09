// Licensed under the MIT License.

namespace PrCopilot.Inbox;

/// <summary>Auto review bookkeeping for an item that matched an auto review rule.</summary>
internal sealed record InboxItemAuto
{
    public required string Rule { get; init; }
    /// <summary>When auto review last took the item over; attempts count from here, so an explicit retry starts fresh.</summary>
    public DateTimeOffset? ClaimedAt { get; init; }
    public bool InitialDone { get; init; }
    /// <summary>Why the item will never be auto reviewed, such as a human review before auto review was enabled.</summary>
    public string? Skipped { get; init; }
    /// <summary>Why the item was handed to the user instead; it stays there until new signals arrive.</summary>
    public string? Parked { get; init; }
    /// <summary>The generation the manager routed out of clarification; signals up to it no longer need clarifying.</summary>
    public long ReleasedGeneration { get; init; }
    /// <summary>People's replies since the user's last review, found before a re-review; the manager routes them first.</summary>
    public string? Replies { get; init; }
    public string? Instructions { get; init; }
    public InboxItemState? PriorState { get; init; }
}
