// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxSnapshot
{
    public required InboxAccount Account { get; init; }
    public required string ProfileDirectory { get; init; }
    public required string ManagerSessionFolder { get; init; }
    public bool IsRunning { get; init; }
    public required InboxPollState Poll { get; init; }
    public required List<InboxQueueRow> Items { get; init; }
    public required List<InboxEngagement> Engagements { get; init; }
    public int TotalCount { get; init; }
    public int Offset { get; init; }
    public required DateTimeOffset GeneratedAt { get; init; }
}
