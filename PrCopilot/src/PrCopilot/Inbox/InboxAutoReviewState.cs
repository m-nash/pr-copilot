// Licensed under the MIT License.

using System.Text.Json.Serialization;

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
    /// <summary>Findings posted in the review body rather than as line comments.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int GeneralCount { get; init; }
    public InboxAutoOutcome? Outcome { get; init; }
    /// <summary>The manager stopped the worker while shutting down; the next manager resumes the same worker session.</summary>
    public bool Interrupted { get; init; }
    public int Resumes { get; init; }
    public DateTimeOffset? ResumedAt { get; init; }
    /// <summary>Where a person asked for this review, such as a watched Teams channel; null for author-rule reviews.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Request { get; init; }

    /// <summary>How summaries name the review: author rules run GA-readiness reviews, requests run ordinary ones.</summary>
    public string Kind() => Request == null ? "Auto GA review" : "Auto review";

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
