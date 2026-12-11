// Licensed under the MIT License.

namespace PrCopilot.Inbox;

/// <summary>Why a background waiter ended: work the manager has not received yet, or monitoring stopped.</summary>
internal sealed record InboxWaitResult
{
    public bool IsRunning { get; init; }
    public int Triage { get; init; }
    public int NewAttention { get; init; }
    public int Engagements { get; init; }
    public bool PollFailing { get; init; }
    public int ChannelChecks { get; init; }
    public int TeamsWrites { get; init; }
    public string? Error { get; init; }
}
