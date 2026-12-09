// Licensed under the MIT License.

namespace PrCopilot.Inbox;

/// <summary>Manager-owned progress of one unattended auto review engagement.</summary>
internal sealed record InboxAutoReviewState
{
    public required string Rule { get; init; }
    public required bool Post { get; init; }
    public required bool Initial { get; init; }
    public required string HeadSha { get; init; }
    public string? BaseSha { get; init; }
    public required int Attempt { get; init; }
    public int MaxComments { get; init; } = 30;
    public int? ProcessId { get; init; }
    public DateTimeOffset? ProcessStartedAt { get; init; }
    public string? LogPath { get; init; }
    public string? SnapshotId { get; init; }
    public int Rechecks { get; init; }
    public int Rejections { get; init; }
    public InboxAutoPostState PostState { get; init; }
    public string? DraftPath { get; init; }
    public long? ReviewId { get; init; }
    public string? ReviewUrl { get; init; }
    public int CommentCount { get; init; }
    public InboxAutoOutcome? Outcome { get; init; }
    /// <summary>The manager stopped the worker while shutting down; the next manager resumes the same worker session.</summary>
    public bool Interrupted { get; init; }
    public int Resumes { get; init; }
    public DateTimeOffset? ResumedAt { get; init; }

    public static string Marker(string engagementId) => $"<!-- pr-copilot-auto-review:{engagementId} -->";
}

internal enum InboxAutoPostState
{
    None,
    Posting,
    Posted,
    NotPosted
}

internal enum InboxAutoOutcome
{
    Posted,
    NoFindings,
    Drafted,
    NotPosted,
    Failed,
    Cancelled,
    Released,
    Waiting
}
