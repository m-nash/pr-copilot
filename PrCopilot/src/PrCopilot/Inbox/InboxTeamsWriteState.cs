// Licensed under the MIT License.

namespace PrCopilot.Inbox;

/// <summary>What happened to one Teams call the inbox owes for a channel request.</summary>
internal sealed record InboxTeamsWriteState
{
    public required string ItemId { get; init; }
    public required string SignalId { get; init; }
    public required string Kind { get; init; }
    public string About { get; init; } = "";
    public DateTimeOffset? IssuedAt { get; init; }
    /// <summary>How many times the call was handed to the manager.</summary>
    public int Issues { get; init; }
    public DateTimeOffset? DoneAt { get; init; }
    public int Failures { get; init; }
    public string? Error { get; init; }
}
