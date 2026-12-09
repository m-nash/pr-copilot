// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxWork
{
    public required string Revision { get; init; }
    public required bool IsRunning { get; init; }
    public bool Idle { get; init; }
    public required InboxWorkCounts Counts { get; init; }
    public DateTimeOffset? LastPollAt { get; init; }
    public string? PollError { get; init; }
    /// <summary>When polling was last healthy, if it has kept failing for a while.</summary>
    public DateTimeOffset? PollFailingSince { get; init; }
    /// <summary>Polling has kept failing for a while and the manager has not been told yet.</summary>
    public bool NewPollFailure { get; init; }
    public bool IsCatchingUp { get; init; }
    public List<InboxTriagePacket> Triage { get; init; } = [];
    public List<InboxAttention> NewAttention { get; init; } = [];
    public List<InboxEngagementUpdate> Engagements { get; init; } = [];
}
