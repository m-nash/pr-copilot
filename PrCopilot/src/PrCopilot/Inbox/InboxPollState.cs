// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxPollState
{
    public DateTimeOffset? Watermark { get; init; }
    public DateTimeOffset? LastAttemptAt { get; init; }
    public DateTimeOffset? LastSuccessAt { get; init; }
    public DateTimeOffset? EarliestImportedAt { get; init; }
    public DateTimeOffset? NextAttemptAt { get; init; }
    public bool IsCatchingUp { get; init; } = true;
    public int ImportedCount { get; init; }
    public int PollIntervalSeconds { get; init; } = 60;
    public string? LastModified { get; init; }
    public string? ConditionalUrl { get; init; }
    public string? Error { get; init; }
    public string Coverage { get; init; } = "Only notification history currently available from GitHub can be imported.";
}
